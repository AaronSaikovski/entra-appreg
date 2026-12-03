using System.Diagnostics;
using System.Text.Json;

/// <summary>Gets access tokens from an existing Azure CLI sign-in.</summary>
static class AzureCli
{
    /// <summary>Resource for Microsoft Graph tokens.</summary>
    public const string GraphResource = "https://graph.microsoft.com/";

    /// <summary>Resource for Key Vault tokens.</summary>
    public const string VaultResource = "https://vault.azure.net/";

    private const string LoginHint = "Could not authenticate with Azure CLI. Run 'az login' and try again.";
    private static readonly TimeSpan AuthTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Runs `az account get-access-token` for a resource.</summary>
    /// <param name="resource">Resource URI.</param>
    /// <returns>The access token.</returns>
    /// <exception cref="AppException">If az is missing, times out, or is not signed in.</exception>
    public static async Task<string> GetTokenAsync(string resource)
    {
        string executable = FindExecutable()
            ?? throw new AppException("Azure CLI (az) is not installed or is not on PATH.");
        var startInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        string[] arguments = ["account", "get-access-token", "--resource", resource, "--output", "json", "--only-show-errors"];
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        Process process;
        try
        {
            process = Process.Start(startInfo) ?? throw new AppException(LoginHint);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new AppException(LoginHint);
        }

        using (process)
        {
            process.StandardInput.Close();
            Task<string> stdout = process.StandardOutput.ReadToEndAsync();
            Task<string> stderr = process.StandardError.ReadToEndAsync(); // Drained and discarded.
            using var timeout = new CancellationTokenSource(AuthTimeout);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                throw new AppException("Could not authenticate with Azure CLI within 10 seconds.");
            }

            string output = await stdout;
            _ = await stderr;
            if (process.ExitCode != 0)
            {
                throw new AppException(LoginHint);
            }
            TokenResponse? response;
            try
            {
                response = JsonSerializer.Deserialize(output, AppJsonContext.Default.TokenResponse);
            }
            catch (JsonException)
            {
                throw new AppException(LoginHint);
            }
            return response?.AccessToken is { Length: > 0 } token ? token : throw new AppException(LoginHint);
        }
    }

    /// <summary>Finds az on PATH (az.cmd on Windows). The current directory is never searched.</summary>
    private static string? FindExecutable()
    {
        string[] names = OperatingSystem.IsWindows() ? ["az.cmd", "az.exe", "az.bat"] : ["az"];
        string path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (string directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (string name in names)
            {
                string candidate = Path.Combine(directory.Trim('"'), name);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }
        return null;
    }
}
