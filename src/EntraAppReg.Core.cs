#:property TargetFramework=net11.0
#:property OutputType=Library
#:property AssemblyName=EntraAppReg.Core
#:property ImplicitUsings=enable
#:property Nullable=enable
#:property PublishAot=false
#:property IsAotCompatible=true
#:property PackAsTool=false
#:package Azure.Identity@1.21.0
#:package Azure.Security.KeyVault.Secrets@4.12.0
#:include Errors.cs
#:include BuildInfo.cs
#:include Cli.cs
#:include TextUtil.cs
#:include AzureCli.cs
#:include GraphClient.cs
#:include KeyVault.cs
#:include JsonModels.cs
#:include JsonUtil.cs
#:include Redaction.cs
#:include MarkdownExport.cs
#:include Reports.cs
#:include WorkflowModels.cs
#:include Workflows.cs
#:include Program.cs

// Library build of the shared source files in this folder.
//
// The tool (../entra-appreg.cs) compiles these same files directly with #:include. This file
// compiles them into a separate library so the test app (../tests/entra-appreg.tests.cs) can
// reference it with #:ref. Keep the #:include list here in sync with the tool's list.

using System.Runtime.CompilerServices;

// The types are internal; only the test app may see them.
[assembly: InternalsVisibleTo("EntraAppReg.Tests")]
