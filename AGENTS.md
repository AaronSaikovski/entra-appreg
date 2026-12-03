# Repository Guidelines

## Project Overview

`entra-appreg` is a C# command-line tool for managing Microsoft Entra ID app registrations. It runs as a .NET file-based app, uses the signed-in Azure CLI session (via Azure.Identity's `AzureCliCredential`) for Graph and Key Vault tokens, and can publish as a native AOT executable or .NET tool. Its only NuGet dependencies are `Azure.Identity` and `Azure.Security.KeyVault.Secrets`; Graph calls are hand-written.

## Architecture & Data Flow

`entra-appreg.cs` holds build directives and one line, `return await EntraAppReg.MainAsync(args);`. `src/Program.cs` (`EntraAppReg.MainAsync`) parses arguments with `Cli.Parse`, creates the `AzureCliCredential`, gets a Graph token, creates a `GraphClient`, and dispatches to `Workflows`; it passes the same credential to `create` as `KeyVaultAccess` for Key Vault. Workflows coordinate Graph operations, optional Key Vault storage, and report/export output. `Cli`, `Workflows`, `GraphClient`, and other source types are internal and share one source implementation with tests.

Keep boundaries clear: `Cli.cs` owns parsing/validation/help; `Workflows.cs` owns command orchestration; `GraphClient.cs` owns HTTP and paging; `AzureCli.cs` and `KeyVault.cs` own token acquisition and vault calls; `Redaction.cs` and `MarkdownExport.cs` own export sanitization/rendering; `Reports.cs` owns report-file creation. Use async `Task` APIs for I/O, and pass `GraphClient`, writers, input, and directories into workflow methods rather than reaching for process globals. Runtime/usage failures use `AppException`/`UsageException` and explicit exit codes.

Preserve security invariants when changing I/O: Graph/Key Vault requests do not follow redirects or retry (Key Vault's `SecretClientOptions` sets `Retry.MaxRetries = 0`, a 10-second network timeout, and logging/telemetry off; keep them); Graph paging stays on the trusted Graph v1.0 endpoint; errors omit response bodies and secrets (catch `RequestFailedException` and report only `Status`, since its `Message` can contain the body); exports scrub credentials/key material recursively and escape Graph text; report and staging files are created exclusively and privately (Unix 0600; Windows protected ACL for the current user and SYSTEM) via `Reports`. Required Graph data must be read before writing exports. In `create`, the Key Vault token is fetched before any Graph change so a sign-in failure changes nothing.

Dependencies: `#:package` lines appear in both `entra-appreg.cs` and `src/EntraAppReg.Core.cs` with identical versions; update both together and re-run `dotnet publish entra-appreg.cs` to confirm native AOT still has no trimming warnings. Don't add packages for Graph; it stays hand-written for its paging and redirect rules.

Performance patterns to keep: build requests with `Http.Request` (HTTP/2 preferred, compressed responses) and send Graph calls through `GraphClient.SendAsync`, which parses from the response stream under one deadline covering headers and body; detach `JsonArray` items (`ToArray()` then `Clear()`) instead of `DeepClone`; render exports by skipping empties (`MarkdownExport.IsEmpty`) rather than copying trees; keep hot-path helpers (`AppendEscaped`, `Redaction.IsSensitive`, `TextUtil.AsciiFoldCompare`) allocation-free.

## Key Directories

- `src/`: shared implementation. `EntraAppReg.Core.cs` explicitly includes the same source files as the executable and exposes internals only to tests.
- `tests/`: self-hosted test app and suites, with `TestKit.cs` helpers: `MockServer` (local Graph HTTP server, including slow-body routes), `FakeVault` (an in-process Key Vault transport for the SDK that answers the sign-in challenge), `FakeCredential`/`FailingCredential`, `EnvironmentOverride`, `ConsoleCapture`, and `TempDirectory`.
- `examples/`: JSON params-file examples (also used by tests).
Review `examples/api.params.json` before any live use: it enables secret creation, and without Key Vault the generated report contains the plaintext secret.

Keep `entra-appreg.cs` at the root: its `#:include` paths are relative. Keep test entry file paths and example/source references valid. When adding a source file, add it to both literal `#:include` lists (`entra-appreg.cs` and `src/EntraAppReg.Core.cs`); literal lists preserve build caching. Source files declare types, not top-level statements.

## Development Commands

The app is a .NET 11 utility: it targets `net11.0` and root `global.json` pins the .NET 11 SDK (`11.0.100`, rolling forward within 11.0.x feature bands, no prereleases). Keep it on .NET 11 APIs and file-based-app directives. Azure CLI is needed for live commands; tests and `--help`/`--version` do not require Azure sign-in.

```bash
dotnet entra-appreg.cs -- --help
dotnet entra-appreg.cs -- list
dotnet build entra-appreg.cs
dotnet run entra-appreg.cs --no-build -- list
dotnet publish entra-appreg.cs
dotnet tests/entra-appreg.tests.cs
dotnet tests/entra-appreg.tests.cs -- Graph
dotnet format entra-appreg.cs --verify-no-changes
dotnet format tests/entra-appreg.tests.cs --verify-no-changes
```

For CI/release-quality validation, run both format checks, build, tests, and publish: publish catches native AOT issues missed by build. Run the executable directly on macOS/Linux with `./entra-appreg.cs <args>` after making it executable; source invocation is `dotnet entra-appreg.cs -- <args>`.

## Code Conventions & Common Patterns

Follow `.editorconfig`: four-space C# indentation, LF, UTF-8 without BOM, braces on new lines, and sorted `System` directives. Prefer explicit types where the type is not apparent; use `var` when it is apparent. Use records for immutable data shapes and typed source-generated JSON metadata for Graph payloads where available. Keep option validation before side effects; use `UsageException` for usage errors and `AppException` for operational failures. Preserve existing CLI messages/exit codes and test-visible behavior. Add an Unreleased `CHANGELOG.md` entry for every bug fix, feature, or security/performance change; update README when user-facing behavior changes.

## Important Files

- `entra-appreg.cs`: file-based app build properties, `#:package` and literal `#:include` lists, and the one-line entry point.
- `src/Program.cs`: `EntraAppReg.MainAsync`, the dispatch and exit-code mapping (testable).
- `src/Cli.cs`, `src/Workflows.cs`: command contract and workflows.
- `src/GraphClient.cs`, `src/JsonModels.cs`: Graph transport/paging and payload models.
- `src/AzureCli.cs`, `src/KeyVault.cs`: `AzureCliCredential` token acquisition, `StaticTokenCredential` (a prefetched token), and Key Vault via `SecretClient`.
- `src/Redaction.cs`, `src/MarkdownExport.cs`, `src/Reports.cs`: export safety and report files.
- `src/EntraAppReg.Core.cs`: shared-source library build consumed by tests.
- `tests/entra-appreg.tests.cs`, `tests/TestKit.cs`: reflection-based test runner and local mock infrastructure.
- `README.md`: CLI behavior, options, security behavior, and development workflow.

## Runtime/Tooling Preferences

Use the .NET SDK/file-based app model; there is no project file. NuGet packages are declared only with `#:package` (see Dependencies above). No separate package manager, linter, or script runner is configured. `dotnet format` is the formatter. Preserve UTF-8 without BOM and LF on both `#!` entry files. The SDK discovers parent `Directory.Build.*`, `Directory.Packages.props`, `nuget.config`, and `global.json`; avoid placing this repository under a `.csproj` project tree or unintended parent build configuration.

## Testing & QA

The tests use a small in-repo reflection runner, not a third-party test framework: every public static method on a listed suite is treated as a test; methods may return `void` or `Task`. Filter by a case-insensitive substring of the suite/test name, e.g. `dotnet tests/entra-appreg.tests.cs -- Graph`; confirm the filter matched tests, since zero matches still exits successfully. Add tests to an existing suite; for a new suite, register it in `tests/entra-appreg.tests.cs` and add its source to the `#:include` list. Tests never touch a live tenant or the network: Graph uses `MockServer`; Key Vault runs through the real SDK with `FakeVault.Transport()` passed via `KeyVaultAccess` (assert on `AuthorizedRequests`, since the challenge probe is unauthenticated); sign-in tests put a fake `az` on `PATH` with `EnvironmentOverride` (Unix only); entry-point tests call `EntraAppReg.MainAsync` under `ConsoleCapture`. Cover request behavior, paging trust boundaries, secret/body redaction, and observable CLI/workflow behavior; every new behavior or fix gets a test that would fail without it. Run the relevant filtered tests during iteration, then the full runner and publish for final validation.
