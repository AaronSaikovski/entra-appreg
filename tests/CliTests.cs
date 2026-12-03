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

    public static void ParamsFileLimitsAndFormat()
    {
        using var directory = new TempDirectory();

        string large = directory.Write("large.json", "{\"name\":\"" + new string('x', 1 << 20) + "\"}");
        Assert.Contains("larger than", Assert.Throws<CliException>(() => Cli.Parse(["list", "--params-file", large])).Message);

        string bom = Path.Combine(directory.Path, "bom.json");
        File.WriteAllBytes(bom, [0xEF, 0xBB, 0xBF, .. System.Text.Encoding.UTF8.GetBytes("""{"name":"from-bom"}""")]);
        Assert.Equal("from-bom", TestHelpers.Run("list", "--params-file", bom)["name"]);

        string invalid = directory.Write("invalid.json", "{not json");
        Assert.Contains("not valid JSON", Assert.Throws<CliException>(() => Cli.Parse(["list", "--params-file", invalid])).Message);

        string array = directory.Write("array.json", "[]");
        Assert.Contains("JSON object", Assert.Throws<CliException>(() => Cli.Parse(["list", "--params-file", array])).Message);

        Assert.Contains("Could not read", Assert.Throws<CliException>(() =>
            Cli.Parse(["list", "--params-file", Path.Combine(directory.Path, "missing.json")])).Message);
        Assert.Contains("blank", Assert.Throws<CliException>(() => Cli.Parse(["list", "--params-file", " "])).Message);
    }

    public static void ParamsValueTypesAreChecked()
    {
        using var directory = new TempDirectory();
        foreach (string json in (string[])["""{"name":5}""", """{"json":"yes"}""", """{"top":1.5}""", """{"redirect-urls":[1]}"""])
        {
            string path = directory.Write($"types-{Guid.NewGuid():N}.json", json);
            Assert.Throws<CliException>(() => Cli.Parse(["list", "--params-file", path]));
        }

        string typed = directory.Write("typed.json", """{"top":7,"json":true}""");
        Options options = TestHelpers.Run("list", "--params-file", typed);
        Assert.Equal(7, options.ListLimit);
        Assert.True(options.Json, "json flag from file");
    }

    public static void TopAllMeansUnlimited()
    {
        Assert.True(TestHelpers.Run("list", "--top", "all").ListLimit >= 1_000_000, "--top all lifts the limit");
        Assert.Equal(50, TestHelpers.Run("list").ListLimit);
    }
}
