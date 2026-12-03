# Repository Guidelines

## Project Overview

`entra-appreg` is a dependency-free C# command-line tool for managing Microsoft Entra ID app registrations. It runs as a .NET file-based app, uses the signed-in Azure CLI session for Graph/Key Vault tokens, and can publish as a native AOT executable or .NET tool.

## Architecture & Data Flow

`entra-appreg.cs` is the executable entry point: `Cli.Parse` validates arguments into `Options`, then `EntraAppReg.MainAsync` obtains an Azure CLI token, creates a `GraphClient`, and dispatches to `Workflows`. Workflows coordinate Graph operations, optional Key Vault storage, and report/export output. `Cli`, `Workflows`, `GraphClient`, and other source types are internal and share one source implementation with tests.

Keep boundaries clear: `Cli.cs` owns parsing/validation/help; `Workflows.cs` owns command orchestration; `GraphClient.cs` owns HTTP and paging; `AzureCli.cs` and `KeyVault.cs` own token acquisition and vault calls; `Redaction.cs` and `MarkdownExport.cs` own export sanitization/rendering; `Reports.cs` owns report-file creation. Use async `Task` APIs for I/O, and pass `GraphClient`, writers, input, and directories into workflow methods rather than reaching for process globals. Runtime/usage failures use `AppException`/`UsageException` and explicit exit codes.

Preserve security invariants when changing I/O: Graph/Key Vault requests do not follow redirects or retry; Graph paging stays on the trusted Graph v1.0 endpoint; errors omit response bodies and secrets; exports scrub credentials/key material recursively and escape Graph text; report files are exclusive and owner-only on Unix. Required Graph data must be read before writing exports.

## Key Directories

- `src/`: shared implementation. `EntraAppReg.Core.cs` explicitly includes the same source files as the executable and exposes internals only to tests.
- `tests/`: self-hosted test app, test suites, and local HTTP/temp-file helpers.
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

- `entra-appreg.cs`: file-based app build properties, explicit source includes, and `MainAsync` dispatch.
- `src/Cli.cs`, `src/Workflows.cs`: command contract and workflows.
- `src/GraphClient.cs`, `src/JsonModels.cs`: Graph transport/paging and payload models.
- `src/AzureCli.cs`, `src/KeyVault.cs`: Azure CLI authentication and Key Vault.
- `src/Redaction.cs`, `src/MarkdownExport.cs`, `src/Reports.cs`: export safety and report files.
- `src/EntraAppReg.Core.cs`: shared-source library build consumed by tests.
- `tests/entra-appreg.tests.cs`, `tests/TestKit.cs`: reflection-based test runner and local mock infrastructure.
- `README.md`: CLI behavior, options, security behavior, and development workflow.

## Runtime/Tooling Preferences

Use the .NET SDK/file-based app model; there is no project file or NuGet dependency set to manage. No separate package manager, linter, or script runner is configured. `dotnet format` is the formatter. Preserve UTF-8 without BOM and LF on both `#!` entry files. The SDK discovers parent `Directory.Build.*`, `Directory.Packages.props`, `nuget.config`, and `global.json`; avoid placing this repository under a `.csproj` project tree or unintended parent build configuration.

## Testing & QA

The tests use a small in-repo reflection runner, not a third-party test framework: every public static method on a listed suite is treated as a test; methods may return `void` or `Task`. Filter by a case-insensitive substring of the suite/test name, e.g. `dotnet tests/entra-appreg.tests.cs -- Graph`; confirm the filter matched tests, since zero matches still exits successfully. Add tests to an existing suite; for a new suite, register it in `tests/entra-appreg.tests.cs` and add its source to the `#:include` list. HTTP tests use `MockServer` and temporary local resources, not a live tenant. Cover request behavior, paging trust boundaries, secret/body redaction, and observable CLI/workflow behavior; run the relevant filtered tests during iteration, then the full runner and publish for final validation.
