/// <summary>Ported from cli.rs.</summary>
static class CliTests
{
    public static void OfflineExitsPrecedeFlagValidation()
    {
        Assert.Equal(InvocationKind.Version, Cli.Parse(["--version", "--not-a-flag"]).Kind);
        Invocation help = Cli.Parse(["--help", "--not-a-flag"]);
        Assert.Equal(InvocationKind.Help, help.Kind);
        Assert.Equal(Command.General, help.Topic);
        Assert.Equal(InvocationKind.NoArguments, Cli.Parse([]).Kind);
    }

    public static void CommandFoldingIsAsciiOnlyAndUnknownPrecedesVersion()
    {
        Invocation help = Cli.Parse(["LiSt", "--help"]);
        Assert.Equal(InvocationKind.Help, help.Kind);
        Assert.Equal(Command.List, help.Topic);

        CliException error = Assert.Throws<CliException>(() => Cli.Parse(["LİST", "--version"]));
        Assert.Contains("lİst", error.Message);
        Assert.Throws<CliException>(() => Cli.Parse(["nonesuch", "--version"]));
    }

    public static void StrictSyntaxAndCommandValidation()
    {
        Assert.Throws<CliException>(() => Cli.Parse(["list", "--top=0"]));
        Assert.Throws<CliException>(() => Cli.Parse(["list", "--", "x"]));
        Assert.Throws<CliException>(() => Cli.Parse(["list", "extra"]));
        Assert.Contains("positive whole number", Assert.Throws<CliException>(() => Cli.Parse(["list", "--top", "0"])).Message);
        Assert.Contains("either --appid or --all", Assert.Throws<CliException>(() => Cli.Parse(["export", "--appid", "id", "--all"])).Message);
        Assert.Contains("can't be used", Assert.Throws<CliException>(() => Cli.Parse(["list", "--appid", "id"])).Message);
    }

    public static void ParamsMergePreservesCliValuesAndRedirectPresence()
    {
        using var directory = new TempDirectory();
        string path = directory.Write("list.json", """{"name":"file","top":12}""");
        Options list = TestHelpers.Run("list", "--name", "cli", "--params-file", path);
        Assert.Equal("cli", list["name"]);
        Assert.Equal(12, list.ListLimit);

        string redirectPath = directory.Write("redirects.json", """{"redirect-urls":["https://file.invalid/cb"]}""");
        Options create = TestHelpers.Run("create", "--name", "cli", "--redirect-urls", "https://cli.invalid/cb", "--params-file", redirectPath);
        Assert.SequenceEqual(["https://cli.invalid/cb"], create.Redirects);
    }

    public static void CanonicalParamsSamplesParseWithExpectedValues()
    {
        string examples = Path.Combine(TestHelpers.RepositoryRoot(), "examples");

        Options api = TestHelpers.Run("--params-file", Path.Combine(examples, "api.params.json"));
        Assert.Equal(Command.Create, api.Command);
        Assert.Equal("access_as_user", api["scope-name"]);
        Assert.Equal("365", api["secret-expiry"]);
        Assert.True(api.CreateSecret, "api sample creates a secret");
        Assert.False(api.RedirectsSupplied, "api sample has no redirects");

        Options spa = TestHelpers.Run("--params-file", Path.Combine(examples, "spa.params.json"));
        Assert.SequenceEqual(
            ["https://dev.example.com", "https://www.dev.example.com", "https://dev.example.com/auth/callback"],
            spa.Redirects);
        Assert.False(spa.CreateSecret, "spa sample has no secret");
        Assert.False(spa.Has("scope-name"), "spa sample has no scope");
    }

    public static void ParamsUnknownKeysAreSortedAndNullIsAbsent()
    {
        using var directory = new TempDirectory();
        string path = directory.Write("params.json", """{"name":null,"zeta":1,"alpha":1}""");
        CliException error = Assert.Throws<CliException>(() => Cli.Parse(["--params-file", path]));
        Assert.Contains("\"alpha\"", error.Message);
    }
}
