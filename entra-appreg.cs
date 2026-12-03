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

// entra-appreg: manage Microsoft Entra ID app registrations for single-page apps.
//
// A C# file-based app port of the Rust entra-appreg tool. It has no NuGet dependencies,
// so `dotnet publish entra-appreg.cs` produces a native AOT executable. The rest of the
// code lives in src/ and is compiled in through the #:include directives above
// (requires the .NET 11 SDK; global.json pins 11.0.x).
//
// Security properties carried over from the Rust version:
//   * Graph and Key Vault requests never follow redirects and are never retried.
//   * Paging only follows @odata.nextLink URLs on the same origin and /v1.0/ path.
//   * Error messages include the HTTP status, never the response body.
//   * Exports recursively strip secrets, key material and tokens.
//   * Reports are created exclusively (never overwritten) and are owner-only on Unix.


return await EntraAppReg.MainAsync(args);

/// <summary>Program entry point: parses arguments, dispatches, and maps errors to exit codes.</summary>
static class EntraAppReg
{
    /// <summary>Runs the tool.</summary>
    /// <param name="args">Command-line arguments.</param>
    /// <returns>0 on success, 1 for runtime failures, 2 for usage errors.</returns>
    public static async Task<int> MainAsync(string[] args)
    {
        Invocation invocation;
        try
        {
            invocation = Cli.Parse(args);
        }
        catch (CliException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 2;
        }

        string version = BuildInfo.FullVersion();
        switch (invocation.Kind)
        {
            case InvocationKind.NoArguments:
                Console.Out.Write(Cli.HelpText(Command.General, version));
                return 2;
            case InvocationKind.Help:
                Console.Out.Write(Cli.HelpText(invocation.Topic, version));
                return 0;
            case InvocationKind.Version:
                Console.Out.WriteLine($"entra-appreg {version}");
                return 0;
        }

        Options options = invocation.RunOptions!;
        if (options.Command == Command.Delete && (Console.IsInputRedirected || Console.IsErrorRedirected))
        {
            Console.Error.WriteLine("delete requires terminal stdin and stderr; no changes made.");
            return 2;
        }

        try
        {
            await RunAsync(options);
            return 0;
        }
        catch (AppException ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return ex.ExitCode;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 1;
        }
    }

    /// <summary>Signs in through Azure CLI and runs the selected command.</summary>
    /// <param name="options">Validated options.</param>
    /// <exception cref="AppException">On any failure.</exception>
    private static async Task RunAsync(Options options)
    {
        string token = await AzureCli.GetTokenAsync(AzureCli.GraphResource);
        using var graph = new GraphClient(token);
        TextWriter stdout = Console.Out;
        TextWriter stderr = Console.Error;
        switch (options.Command)
        {
            case Command.List:
                await Workflows.ListAsync(options, graph, stdout, stderr);
                break;
            case Command.Export:
                await Workflows.ExportAsync(options, graph, Environment.CurrentDirectory, stdout);
                break;
            case Command.ExposeApi:
                await Workflows.ExposeApiAsync(options, graph, stdout);
                break;
            case Command.Delete:
                await Workflows.DeleteAsync(options, graph, Console.In, stderr);
                break;
            case Command.Create:
                await Workflows.CreateAsync(options, graph, stdout, stderr, Environment.CurrentDirectory,
                    stdoutIsRedirected: Console.IsOutputRedirected);
                break;
            default:
                throw new AppException("No command workflow was selected.");
        }
    }
}
