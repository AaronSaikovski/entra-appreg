using Azure.Core;

/// <summary>Program entry point: parses arguments, dispatches, and maps errors to exit codes.</summary>
static class EntraAppReg
{
    /// <summary>Runs the tool.</summary>
    /// <param name="args">Command-line arguments.</param>
    /// <param name="hasTerminal">Whether stdin and stderr are a terminal; null asks the console. Overridable for testing.</param>
    /// <returns>0 on success, 1 for runtime failures, 2 for usage errors.</returns>
    public static async Task<int> MainAsync(string[] args, bool? hasTerminal = null)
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
        if (options.Command == Command.Delete && !(hasTerminal ?? !(Console.IsInputRedirected || Console.IsErrorRedirected)))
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

    /// <summary>Signs in through the Azure CLI credential and runs the selected command.</summary>
    /// <param name="options">Validated options.</param>
    /// <exception cref="AppException">On any failure.</exception>
    private static async Task RunAsync(Options options)
    {
        TokenCredential credential = AzureCli.CreateCredential();
        AccessToken token = await AzureCli.GetTokenAsync(credential, AzureCli.GraphScope);
        using var graph = new GraphClient(token.Token);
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
                    stdoutIsRedirected: Console.IsOutputRedirected, keyVault: new KeyVaultAccess(credential));
                break;
            default:
                throw new AppException("No command workflow was selected.");
        }
    }
}
