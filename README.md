# entra-appreg

A command-line tool for managing Microsoft Entra ID app registrations for single-page apps (SPAs). It can create a registration with its service principal, an optional API scope and an optional client secret; add a scope to an existing app; list, delete, and export registrations as Markdown.

It is a C# [file-based app](https://learn.microsoft.com/dotnet/core/sdk/file-based-apps) with no NuGet dependencies and no project file. It runs straight from source with `dotnet`, publishes to a native executable, and installs as a .NET tool.

## Getting started

```bash
cd entra-appreg-v2              # the folder holding entra-appreg.cs, src/, tests/ and examples/
az login                        # sign in once; the tool reuses this session
dotnet entra-appreg.cs -- --help
dotnet entra-appreg.cs -- list  # a safe first command: read-only
```

The first command compiles the tool, which takes a few seconds; later runs reuse the build. If you see a "File included via #:include directive ... not found" error, a file from `src/` is missing; see [Project layout](#project-layout) for the full list.

## Requirements

- **.NET 11 SDK.** The files target `net11.0`, and `#:include`, `#:ref` and quoted `#:property` values need .NET 11. `global.json` pins SDK `11.0.100` and rolls forward to newer 11.0.x feature bands only.
- **Azure CLI (`az`)**, signed in with `az login`. The tool gets its Microsoft Graph and Key Vault tokens from your Azure CLI session; it never asks for credentials itself.
- **Entra permissions** for what you want to do. Creating registrations needs an account allowed to register applications (for example the Application Developer role, or a tenant that lets users register apps). Deleting or changing an existing app needs ownership of it or a role such as Application Administrator. `list` and `export` only read.
- **Key Vault permissions** (only with `--keyvault-uri`): the signed-in account must be able to set secrets in the vault, for example with the Key Vault Secrets Officer role.

`--help` and `--version` work without signing in.

## Running it

From source. The first run compiles; later runs of unchanged code reuse the cached build, including native AOT output on .NET 11, so they start much faster:

```bash
dotnet entra-appreg.cs -- list
```

Everything after `--` is passed to the tool. On macOS and Linux you can also run the file directly:

```bash
chmod +x entra-appreg.cs
./entra-appreg.cs list
```

### Publish a native executable

```bash
dotnet publish entra-appreg.cs
./artifacts/entra-appreg/entra-appreg --version
```

File-based apps publish with native AOT by default, so the result is a single self-contained executable with fast startup. Use `--output <dir>` to put it somewhere else.

### Install as a .NET tool

```bash
dotnet pack entra-appreg.cs --output ./artifacts/packages
dotnet tool install --global --add-source ./artifacts/packages entra-appreg
entra-appreg --help
```

The package ID and command name are both `entra-appreg`. To update an installed copy, pack again with a higher `ENTRA_APPREG_VERSION` and run `dotnet tool update --global --add-source ./artifacts/packages entra-appreg`.

### Setting the version

The version shown by `--version` comes from the `ENTRA_APPREG_VERSION` environment variable at build time (default `0.2.0`). When you build inside a git repository, the SDK adds the commit hash.

```bash
ENTRA_APPREG_VERSION=1.2.0 dotnet publish entra-appreg.cs
```

## Commands

```text
entra-appreg [command] [options]
```

| Command | What it does |
| --- | --- |
| `create` | Create an app registration (the default; the word can be left out). |
| `expose-api` | Add an API scope to an existing app. |
| `list` | List app registrations in the tenant (read-only). |
| `delete` | Delete an app registration after typed confirmation. |
| `export` | Write one or all registrations to a Markdown document (read-only). |
| `help [command]` | Show help for a command. |

Options are always written as `--name value` (not `--name=value`). Each command accepts only its own options, and unknown or misplaced options are rejected before anything runs. Wherever an app is referenced with `--appid`, either its object ID or its client (application) ID works.

### create

```bash
entra-appreg --name "Contoso Web" \
  --redirect-urls https://contoso.example,https://contoso.example/auth/callback
```

This runs in a fixed order, with every check done before anything is created:

1. If `--appid` is given and that app exists, it stops without changing anything.
2. It validates all options and confirms no registration already has the same name.
3. It creates the app registration (SPA platform, Microsoft Graph `User.Read` delegated permission) and its service principal.
4. If `--scope-name` is given, it exposes an API scope (as `expose-api` does) and grants the app that scope.
5. If `--create-secret` is given, it adds a client secret, stored in Key Vault when `--keyvault-uri` is given.
6. It writes a details report, `<name>.txt`, to the current directory.

| Option | Description |
| --- | --- |
| `--name <text>` | Display name. Required; must be unique in the tenant. |
| `--appid <id>` | If this app already exists, do nothing. |
| `--redirect-urls <uri[,uri...]>` | SPA redirect URIs (absolute `http`/`https`). Repeatable; `--redirect-url` also works. Without any, the app can't sign anyone in until one is added. |
| `--audience <type>` | `AzureADMyOrg` (default), `AzureADMultipleOrgs`, `AzureADandPersonalMicrosoftAccount` or `PersonalMicrosoftAccount`. |
| `--scope-name <name>` and `--scope-*` | Expose an API scope; see [expose-api](#expose-api). |
| `--create-secret` | Add a client secret. |
| `--secret-expiry <days\|custom>` | `90`, `180` (default), `365`, `545`, `730` or `custom`. |
| `--secret-start <DD/MM/YYYY>` | Custom lifetime start, today or later (UTC). |
| `--secret-end <DD/MM/YYYY>` | Custom lifetime end, required for `custom`. The secret expires at 23:59:59 UTC that day. |
| `--keyvault-uri <uri>` | Store the secret in this vault, given as `https://<vault-name>.vault.azure.net`. |
| `--keyvault-secret-name <name>` | Name of the Key Vault secret (letters, digits and hyphens). Required with `--keyvault-uri`. |
| `--params-file <file.json>` | Read options from a JSON file; see [Params files](#params-files). |

The tool prints `AUTH_APP_ID`, `AUTH_CLIENT_ID` and `AUTH_SP_ID` as it goes, so the IDs are visible even if a later step fails. If the service principal can't be created, it prints the `az ad sp create --id <client id>` command to finish the job once the cause is fixed.

#### Client secrets and the report

- **Without Key Vault**, the report contains the plaintext secret. Report files are owner-only on Unix and restricted to the current user and SYSTEM on Windows; delete the file once the secret is stored safely.
- **With Key Vault**, the report shows the Key Vault secret version ID instead of the value. The vault secret's expiry and start date match the Entra secret, and it is tagged with the app's client ID and the secret's key ID.
- **If storing in Key Vault fails**, the secret has already been created in Entra and Graph never shows it again. A private recovery report is saved and the command exits with an error; when stdout is interactive, the report may be printed there instead.
- **If the report can't be written**, an interactive stdout receives the report contents. When stdout is redirected, the report is saved under the user's local application data directory and its path is printed to stderr, never the secret to redirected output.

### expose-api

```bash
entra-appreg expose-api --appid <id> --scope-name access_as_user --scope-consent users
```

Adds a delegated scope while keeping the app's existing API settings and optional claims. It also switches the app to v2 access tokens, adds the `auth_time` access-token claim, and sets the Application ID URI to `api://<client id>` if the app has none. It refuses to add a scope whose name already exists.

| Option | Description |
| --- | --- |
| `--scope-name <name>` | Required. 1-120 letters, digits, `.`, `_` or `-`; can't start with `.`. |
| `--scope-display-name <text>` | Admin consent display name (default `Access <app name>`). |
| `--scope-description <text>` | Admin consent description. |
| `--scope-consent <admins\|users>` | Who can consent (default `admins`). |
| `--scope-user-display-name <text>` | User consent display name (requires `--scope-consent users`). |
| `--scope-user-description <text>` | User consent description (requires `--scope-consent users`). |
| `--scope-state <enabled\|disabled>` | Default `enabled`. |

### list

```bash
entra-appreg list --name Contoso --top 20
entra-appreg list --json > apps.json
```

| Option | Description |
| --- | --- |
| `--name <prefix>` | Only names starting with this text. |
| `--top <n\|all>` | Maximum to show (default 50). |
| `--json` | Write a JSON array of `displayName`, `appId` and `id` to stdout; tenant details and notices go to stderr. |

Results are sorted by name. If more registrations exist than `--top` allows, the output says so.

### delete

```bash
entra-appreg delete --appid <id>
```

Shows the app's name and IDs, then deletes it only if you type exactly `yes` and press Enter. Anything else cancels. It must be run in an interactive terminal; it refuses to run if stdin or stderr is redirected, so it can't be scripted by accident.

### export

```bash
entra-appreg export --appid <id>
entra-appreg export --all
```

Writes `<name>-settings.md` (or `all-registrations-settings.md` with `--all`) to the current directory and prints its path. The document covers the application's properties and its owners, federated identity credentials, extension properties, assigned policies, creator and logo metadata.

Exports are for documentation, not for restoring an app:

- Client secrets, passwords, private and public key material, certificate bytes and tokens are removed, including from JSON stored inside string values. Certificate metadata and federated identity settings are kept.
- Empty values are left out; `false` and `0` are kept.
- All Graph data is read before the file is created, so a failed read never leaves a partial document.
- Service principal (enterprise application) settings, consent grants and assignments are not included.

## Params files

Any command accepts `--params-file <file.json>`. The file holds one JSON object whose keys are option names without the leading dashes:

```json
{
  "name": "Contoso Web",
  "redirect-urls": [
    "https://dev.contoso.example",
    "https://dev.contoso.example/auth/callback"
  ],
  "scope-name": "access_as_user",
  "scope-consent": "users",
  "create-secret": true,
  "secret-expiry": 365
}
```

- Options given on the command line override the file.
- `redirect-urls` can be a string or an array of strings.
- Flags (`create-secret`, `json`, `all`) take `true` or `false`.
- `top` and `secret-expiry` can be a string or a whole number; all other values must be strings.
- `null` means "not set". Unknown keys are an error.
- The file can be at most 1 MiB.

[`examples/api.params.json`](examples/api.params.json) (an API with a scope and a secret) and [`examples/spa.params.json`](examples/spa.params.json) (a SPA with redirect URIs) are ready-made starting points.

## Exit codes

| Code | Meaning |
| --- | --- |
| 0 | Success, including `--help`, `--version` and a cancelled delete. |
| 1 | The command failed (for example a Graph or Key Vault error). |
| 2 | Usage error: invalid options, a duplicate name, or no arguments at all (help is printed). |

## Security behaviour

- Requests to Microsoft Graph and Key Vault never follow redirects and are never retried, with a 10-second timeout.
- When reading results across several pages, the tool only follows next-page links that point back to Microsoft Graph's `/v1.0/` endpoint.
- Error messages include the HTTP status but never the response body, and never a secret value.
- Report files are never overwritten: if the name is taken, a numbered name such as `Contoso-Web-1.txt` is used. Files are owner-only on Unix and restricted to the current user and SYSTEM on Windows. File names are reduced to letters, digits, `-` and `_`, and Windows device names are avoided.
- Text from Graph is escaped in exports so it can't inject Markdown formatting or links.

## Development

### Project layout

```text
entra-appreg.cs              The tool: build settings, entry point, and #:include of src/
src/
  EntraAppReg.Core.cs        The same src/ files built as a library, for the tests
  Cli.cs                     Argument parsing, params files and help text
  Workflows.cs               The create, expose-api, list, delete and export commands
  WorkflowModels.cs          Scope settings, secret lifetimes and report records
  GraphClient.cs             Microsoft Graph client (no redirects, no retries, safe paging)
  KeyVault.cs                Key Vault secret storage and vault URI checks
  AzureCli.cs                Access tokens from the Azure CLI sign-in
  Redaction.cs               Credential scrubbing for exports
  MarkdownExport.cs          Markdown rendering for exports
  Reports.cs                 Exclusive, owner-only report files
  JsonModels.cs              Typed Graph and Key Vault payloads (source-generated JSON)
  JsonUtil.cs                Helpers for untyped Graph JSON
  TextUtil.cs                Text formatting and comparison helpers
  Errors.cs                  Exception types and their exit codes
  BuildInfo.cs               Version string for --version
tests/
  entra-appreg.tests.cs      Test runner; references src/EntraAppReg.Core.cs with #:ref
  TestKit.cs                 Assertions, local mock HTTP server, temporary folders
  CliTests.cs                Argument parsing and params files
  GraphTests.cs              Graph client, credential scrubbing and Markdown export
  FileAndVaultTests.cs       Report files and Key Vault
  WorkflowTests.cs           The commands end to end against the mock server
examples/
  api.params.json            Sample: an API with a scope and a client secret
  spa.params.json            Sample: a SPA with redirect URIs (also used by the tests)
README.md                    This file
CHANGELOG.md                 Release history and differences from the Rust version
.editorconfig                Code style for dotnet format
```

`entra-appreg.cs` must stay in the project root, next to `src/`, because its `#:include` paths are relative to it. The same goes for `tests/entra-appreg.tests.cs`, which refers to `../src/` and `../examples/`.

The tool compiles the `src/` files directly with `#:include`. `src/EntraAppReg.Core.cs` compiles the same files into a library that the tests reference with `#:ref`, so the tool and the tests share one copy of the code. The library's types are `internal`; it grants the test assembly access with `InternalsVisibleTo`.

### Adding a source file

1. Create the file in `src/`. It can declare types but not top-level statements; only `entra-appreg.cs` has those.
2. Add `#:include src/<file>.cs` to `entra-appreg.cs`.
3. Add `#:include <file>.cs` to `src/EntraAppReg.Core.cs`, so the tests see it too.

Both lists use literal paths rather than wildcards, because wildcards turn off the SDK's build caching.

To add a test, add a `public static` method (returning `void` or `Task`) to one of the suite classes in `tests/`. The runner finds it automatically. For a new suite class, add it to the `suites` list in `tests/entra-appreg.tests.cs`, and its file to the `#:include` lines there.

### Tests

```bash
dotnet tests/entra-appreg.tests.cs            # run everything
dotnet tests/entra-appreg.tests.cs -- Graph   # only tests whose name contains "Graph"
```

The tests are ported from the Rust version and need no Azure sign-in. Tests that make HTTP calls run against a small local mock server, so they check the real request behaviour: one request per call, redirects not followed, foreign next-page links refused, and no response bodies or secrets in error messages. The runner prints each result and exits with 1 if any test fails, so it can gate CI.

### Formatting

```bash
dotnet format entra-appreg.cs
dotnet format tests/entra-appreg.tests.cs
```

Style comes from `.editorconfig`. It keeps LF line endings and UTF-8 without a byte order mark, which the `#!` lines at the top of `entra-appreg.cs` and the test runner need.

### Checks before committing

These are the same steps a CI job should run. Each one exits with a non-zero code on failure:

```bash
dotnet format entra-appreg.cs --verify-no-changes
dotnet format tests/entra-appreg.tests.cs --verify-no-changes
dotnet build entra-appreg.cs
dotnet tests/entra-appreg.tests.cs
dotnet publish entra-appreg.cs
```

The publish step matters because it is where native AOT problems show up; a plain build doesn't report them all.

### Build environment

The SDK applies `Directory.Build.props`, `Directory.Build.targets`, `Directory.Packages.props`, `nuget.config` and `global.json` files found in this folder or any parent folder. Keep `entra-appreg.cs` in a folder that is not inside a `.csproj` project's tree, so those settings don't change how it builds.

If you run the tool in parallel (for example in CI), build it once first and then run each instance without rebuilding:

```bash
dotnet build entra-appreg.cs
dotnet run entra-appreg.cs --no-build -- list
```
