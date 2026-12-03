#!/usr/bin/env -S dotnet --
#:property TargetFramework=net11.0
#:property AssemblyName=entra-appreg
#:property Version=$([MSBuild]::ValueOrDefault('$(ENTRA_APPREG_VERSION)','0.2.0'))
#:property ImplicitUsings=enable
#:property Nullable=enable
#:property InvariantGlobalization=true
#:property PackageId=entra-appreg
#:property ToolCommandName=entra-appreg
#:property Description="Manage Microsoft Entra ID app registrations for single-page apps"
#:package Azure.Identity@1.21.0
#:package Azure.Security.KeyVault.Secrets@4.12.0
#:include src/Errors.cs
#:include src/BuildInfo.cs
#:include src/Cli.cs
#:include src/TextUtil.cs
#:include src/AzureCli.cs
#:include src/GraphClient.cs
#:include src/KeyVault.cs
#:include src/JsonModels.cs
#:include src/JsonUtil.cs
#:include src/Redaction.cs
#:include src/MarkdownExport.cs
#:include src/Reports.cs
#:include src/WorkflowModels.cs
#:include src/Workflows.cs
#:include src/Program.cs

// entra-appreg: manage Microsoft Entra ID app registrations for single-page apps.
//
// A C# file-based app port of the Rust entra-appreg tool. Its only NuGet dependencies are
// Azure.Identity (the Azure CLI credential) and Azure.Security.KeyVault.Secrets; Graph calls
// are hand-written. `dotnet publish entra-appreg.cs` produces a native AOT executable. The
// rest of the code lives in src/ and is compiled in through the #:include directives above
// (requires the .NET 11 SDK; global.json pins 11.0.x).
//
// Security properties carried over from the Rust version:
//   * Graph and Key Vault requests never follow redirects and are never retried (the Key Vault
//     SDK is configured with MaxRetries = 0).
//   * Paging only follows @odata.nextLink URLs on the same origin and /v1.0/ path.
//   * Error messages include the HTTP status, never the response body.
//   * Exports recursively strip secrets, key material and tokens.
//   * Reports are created exclusively (never overwritten) and are owner-only on Unix.


return await EntraAppReg.MainAsync(args);

