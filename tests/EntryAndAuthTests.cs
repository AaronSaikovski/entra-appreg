/// <summary>The program entry point: exit codes and output for runs that need no sign-in.</summary>
static class EntryTests
{
    public static async Task UsageErrorsExitWithTwo()
    {
        using var console = new ConsoleCapture();
        Assert.Equal(2, await EntraAppReg.MainAsync(["list", "--not-a-flag"]), "exit code");
        Assert.Contains("--not-a-flag", console.Error.ToString());
        Assert.Equal("", console.Out.ToString(), "stdout");
    }

    public static async Task NoArgumentsPrintHelpAndExitWithTwo()
    {
        using var console = new ConsoleCapture();
        Assert.Equal(2, await EntraAppReg.MainAsync([]), "exit code");
        Assert.Contains("export", console.Out.ToString());
    }

    public static async Task HelpAndVersionExitWithZero()
    {
        using (var console = new ConsoleCapture())
        {
            Assert.Equal(0, await EntraAppReg.MainAsync(["--version"]), "--version exit code");
            Assert.Contains($"entra-appreg {BuildInfo.FullVersion()}", console.Out.ToString());
        }
        using (var console = new ConsoleCapture())
        {
            Assert.Equal(0, await EntraAppReg.MainAsync(["help", "export"]), "help exit code");
            Assert.Contains("--appid", console.Out.ToString());
        }
    }

    public static async Task DeleteRefusesRedirectedInput()
    {
        using var console = new ConsoleCapture();
        Assert.Equal(2, await EntraAppReg.MainAsync(["delete", "--appid", "object"], hasTerminal: false), "exit code");
        Assert.Contains("requires terminal", console.Error.ToString());
        Assert.Equal("", console.Out.ToString(), "stdout");
    }
}

/// <summary>Token acquisition through Azure.Identity's AzureCliCredential, against a fake `az` on PATH.</summary>
static class AuthTests
{
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static string FakeAz(TempDirectory directory, string script)
    {
        string path = Path.Combine(directory.Path, "az");
        File.WriteAllText(path, "#!/bin/sh\n" + script + "\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return directory.Path;
    }

    public static async Task TokenComesFromAzureCli()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // The fake az is a shell script.
        }
        using var directory = new TempDirectory();
        string bin = FakeAz(directory,
            """echo '{"accessToken":"fake-graph-token","expiresOn":"2099-01-01 00:00:00.000000","expires_on":4070908800,"tokenType":"Bearer"}'""");
        using var path = new EnvironmentOverride("PATH", bin);

        Azure.Core.AccessToken token = await AzureCli.GetTokenAsync(AzureCli.CreateCredential(), AzureCli.GraphScope);

        Assert.Equal("fake-graph-token", token.Token);
    }

    public static async Task SignInProblemsBecomeALoginHintWithoutAzOutput()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        using var failing = new TempDirectory();
        string bin = FakeAz(failing, "echo \"ERROR: secret-az-output Please run 'az login'\" >&2; exit 1");
        using (new EnvironmentOverride("PATH", bin))
        {
            AppException error = await Assert.ThrowsAsync<AppException>(() =>
                AzureCli.GetTokenAsync(AzureCli.CreateCredential(), AzureCli.GraphScope));
            Assert.Contains("az login", error.Message);
            Assert.DoesNotContain("secret-az-output", error.Message);
        }

        using var empty = new TempDirectory();
        using (new EnvironmentOverride("PATH", empty.Path))
        {
            AppException missing = await Assert.ThrowsAsync<AppException>(() =>
                AzureCli.GetTokenAsync(AzureCli.CreateCredential(), AzureCli.GraphScope));
            Assert.Contains("az login", missing.Message);
        }
    }
}
