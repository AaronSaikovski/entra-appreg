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
- **Native AOT.** No NuGet dependencies and source-generated JSON, so `dotnet publish entra-appreg.cs` produces a single native executable.
- **.NET tool packaging.** `dotnet pack entra-appreg.cs` produces an installable tool package; the package ID and command are both `entra-appreg`.
- **Tests.** The Rust unit tests, ported to `tests/entra-appreg.tests.cs`. HTTP tests run against a local mock server, so they check the real request settings.
- **Project structure.** The code is split into `src/` and compiled with `#:include`; `src/EntraAppReg.Core.cs` builds the same files as a library for the tests, which reference it with `#:ref`.
- **Tooling.** `.editorconfig` for `dotnet format`, sample params files in `examples/`, and a README.

### Fixed

- **Secret reports.** Reports use owner-only Unix modes and, on Windows, a protected ACL that names the current user (also set as owner) and SYSTEM, so files created from an elevated terminal are not readable by every local administrator. If report creation fails while stdout is redirected, the secret is written to a per-user recovery file (directory tightened to owner-only on Unix) instead of process output.
- **All-registration export.** Application IDs are consumed page by page, relationship reads run concurrently per registration, and Markdown is staged in a private temporary file, so memory no longer grows with the total export size. The staging file is removed even if the process is interrupted or killed, and the output file is still created only after every read succeeds.
- **Test runner.** The mock server now qualifies `System.Uri` explicitly so its `Uri` property does not shadow the URI decoder.
- **.NET 11 toolchain.** `global.json` pins the .NET 11 SDK so builds no longer pick up a .NET 10 SDK.
- **Version.** The default build version is now `0.2.0` (was `0.1.0`).

### Changed from the Rust version

- **`--version` output.** Shows the version and git commit only; the build date is no longer included.
- **Help.** `help <command>` now lists each command's options; the Rust version printed a short placeholder.
- **Times in the report.** Secret start and expiry times are written in whole seconds (for example `2027-06-01T10:15:00Z`), without fractional seconds.
- **Duplicate-name check.** `create` stops reading after the first registration with a matching name, instead of reading every page of matches.
- **Client ID lookup.** When an `--appid` isn't found as an object ID, the tool now uses Graph's documented `applications(appId='...')` form, with the parentheses unencoded.
- **Key Vault URIs.** `https://Key.vault.azure.net` is accepted. The Rust test expected it to be rejected, but no rule in the Rust code rejected it, since "key" is a valid vault name.
- **Params files.** A UTF-8 byte order mark at the start of the file is now accepted, which helps with files saved by some Windows editors.
- **Azure CLI on Windows.** The tool looks for `az.cmd`, `az.exe` and `az.bat` on `PATH` (never in the current folder).
- **Unexpected errors.** Any error the tool doesn't recognise is printed as a one-line `Error:` message with exit code 1, rather than a stack trace.
