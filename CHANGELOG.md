# Changelog

All notable changes to entra-appreg are recorded here. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and versions follow [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

The version a build reports comes from `ENTRA_APPREG_VERSION` at build time (default `0.2.0`); see [Setting the version](README.md#setting-the-version). When you release, rename the Unreleased heading to the version and date (for example `## [0.2.0] - 2026-12-15`), and add a new empty Unreleased section above it. Once the project has a public repository, link each version heading to its release or tag.

## Unreleased

The first .NET release: a port of the Rust entra-appreg tool to a C# file-based app on .NET 11. Command names, options, messages and exit codes match the Rust version unless listed under "Changed from the Rust version".

### Added

- **Commands.** `create` (the default), `expose-api`, `list`, `delete`, `export` and `help`, with `--help` and `--version`.
- **create.** Creates a SPA app registration with Microsoft Graph `User.Read`, its service principal, an optional API scope and an optional client secret, then writes a details report. All validation and the duplicate-name check run before anything is created.
- **Client secrets.** Preset lifetimes of 90, 180 (default), 365, 545 or 730 days, or custom `DD/MM/YYYY` start and end dates. Secrets can be stored in Key Vault with `--keyvault-uri` and `--keyvault-secret-name`; if storing fails, the secret is kept in the report so it is not lost.
- **expose-api.** Adds a scope while keeping existing API settings and optional claims, switches to v2 access tokens, adds the `auth_time` claim, and sets `api://<client id>` when the app has no Application ID URI.
- **list.** Name-prefix filter, `--top <n|all>` and `--json` output.
- **delete.** Requires an interactive terminal and an exact `yes`.
- **export.** Markdown snapshot of one or all registrations, with credentials, key material and tokens removed recursively.
- **Params files.** `--params-file` reads options from a JSON object; command-line values take precedence.
- **Security behaviour.** Graph and Key Vault requests never follow redirects and are never retried; next-page links must stay on Graph's `/v1.0/` endpoint; error messages never include response bodies or secrets; report files are never overwritten and are owner-only on macOS and Linux.
- **Native AOT.** Source-generated JSON and AOT-compatible Azure SDK packages, so `dotnet publish entra-appreg.cs` produces a single native executable.
- **.NET tool packaging.** `dotnet pack entra-appreg.cs` produces an installable tool package; the package ID and command are both `entra-appreg`.
- **Tests.** A dependency-free test runner, `tests/entra-appreg.tests.cs`, with 75 tests that need no Azure sign-in or network. Graph calls run against a local mock server, Key Vault runs through the real SDK with an in-process fake transport, and sign-in uses a fake `az` on `PATH` (macOS and Linux).
- **Project structure.** The code is split into `src/` and compiled with `#:include`; `src/EntraAppReg.Core.cs` builds the same files as a library for the tests, which reference it with `#:ref`.
- **Tooling.** `.editorconfig` for `dotnet format`, sample params files in `examples/`, and a README.

### Fixed

- **Secret reports.** Reports use owner-only Unix modes and, on Windows, a protected ACL that names the current user (also set as owner) and SYSTEM, so files created from an elevated terminal are not readable by every local administrator. If report creation fails while stdout is redirected, the secret is written to a per-user recovery file (directory tightened to owner-only on Unix) instead of process output.
- **All-registration export.** Application IDs are consumed page by page, relationship reads run concurrently per registration, and Markdown is staged in a private temporary file, so memory no longer grows with the total export size. The staging file is removed even if the process is interrupted or killed, and the output file is still created only after every read succeeds.
- **Test runner.** The mock server now qualifies `System.Uri` explicitly so its `Uri` property does not shadow the URI decoder.
- **`delete` terminal check is tested every run.** The entry point takes an optional terminal flag, so the "delete requires terminal stdin and stderr" refusal is checked deterministically instead of only when the test run happens to have redirected input.

### Documentation

- **README.** Expanded `export` usage (output naming, document layout, what is left out, failure behaviour, and Bash/PowerShell recipes for multiple apps, name prefixes, folders, params files, snapshots and CI), more `list` examples, a Common workflows section, Key Vault and sign-in details, test layout, and a Known limitations section.
- **AGENTS.md.** Added repository guidelines for AI assistants, covering architecture, security and performance patterns, dependencies, testing, and the rule that every fix gets a changelog entry and a test.

### Changed

- **.NET 11 toolchain.** `global.json` pins the .NET 11 SDK (`11.0.100`, newer 11.0.x feature bands only), so builds no longer pick up a .NET 10 SDK.
- **Version.** The default build version is now `0.2.0` (was `0.1.0`).
- **Key Vault through the Azure SDK.** Secrets are stored with `Azure.Security.KeyVault.Secrets` (`SecretClient`) instead of a hand-written HTTP request. It is configured to keep the existing rules: no retries, no redirects, a 10-second network timeout, no SDK logging or telemetry, and error messages that show only the HTTP status. The SDK uses the current Key Vault API version and Key Vault's sign-in challenge.
- **Sign-in through Azure.Identity.** Graph and Key Vault tokens come from `AzureCliCredential` instead of the tool running `az` itself. It is still your `az login` session, with a 10-second timeout, and `az` is never run from the current folder. A missing `az` now reports the same "Run 'az login'" hint as a missing sign-in.
- **First NuGet dependencies.** `Azure.Identity` 1.21.0 and `Azure.Security.KeyVault.Secrets` 4.12.0, declared with `#:package` in `entra-appreg.cs` and `src/EntraAppReg.Core.cs`.
- **Entry point moved.** The command dispatch and exit-code mapping moved from `entra-appreg.cs` to `src/Program.cs`, so the tests can cover them.
- **Tests.** 75 tests, up from 36: Key Vault through the real SDK with a fake transport; create with Key Vault (success, failure with a recovery report, sign-in failure before any change); secret, vault and scope option validation; the interactive and fully failed report fallbacks; a missing key ID; `expose-api`, `list` and `export` edge cases; the end-to-end export redaction; Graph deadlines, tenant checks, repeated next-page links and client-ID lookup; params-file limits and types; report naming limits; exit codes, including `delete` refusing redirected input; and sign-in against a fake `az`. Windows-only checks (report access lists) run only on Windows.

### Performance

- **Smaller, fewer connections.** Graph requests accept gzip, deflate and Brotli responses and prefer HTTP/2, so the parallel reads in an export share one connection instead of opening one TLS connection each. Plain HTTP/1.1 is still used when HTTP/2 isn't available.
- **Less copying.** Graph responses are parsed straight from the response stream instead of being read into a string first; page items are detached rather than deep-copied; export rendering skips empty values in place instead of building a pruned copy of each registration; escaping, credential-key checks and `list` sorting no longer allocate per value or per comparison.
- **Faster `create` with Key Vault.** The Key Vault token (`az account get-access-token`, about a second) is fetched while the duplicate-name and tenant checks run, instead of afterwards.
- **Request deadline.** The 10-second limit per request now covers reading the response body as well as the headers.

### Changed from the Rust version

- **`--version` output.** Shows the version and git commit only; the build date is no longer included.
- **Help.** `help <command>` now lists each command's options; the Rust version printed a short placeholder.
- **Times in the report.** Secret start and expiry times are written in whole seconds (for example `2027-06-01T10:15:00Z`), without fractional seconds.
- **Duplicate-name check.** `create` stops reading after the first registration with a matching name, instead of reading every page of matches.
- **Client ID lookup.** When an `--appid` isn't found as an object ID, the tool now uses Graph's documented `applications(appId='...')` form, with the parentheses unencoded.
- **Key Vault URIs.** `https://Key.vault.azure.net` is accepted. The Rust test expected it to be rejected, but no rule in the Rust code rejected it, since "key" is a valid vault name.
- **Params files.** A UTF-8 byte order mark at the start of the file is now accepted, which helps with files saved by some Windows editors.
- **Azure CLI on Windows.** `az` is found by Azure.Identity's `AzureCliCredential`, which runs it from a fixed system folder, never the current folder.
- **Unexpected errors.** Any error the tool doesn't recognise is printed as a one-line `Error:` message with exit code 1, rather than a stack trace.
