using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json.Nodes;

/// <summary>Ported from report.rs.</summary>
static class ReportTests
{
    public static void NamesAvoidWindowsDevicesAndInvalidCharacters()
    {
        Assert.Equal("CON_", Reports.FileStem(" CON. "));
        Assert.Equal("_My-App_", Reports.FileStem("../My App?"));
        Assert.Equal("app-registration", Reports.FileStem("..."));
        foreach ((string name, string stem) in (ValueTuple<string, string>[])[
                     ("COM1", "COM1_"), ("lpt9", "lpt9_"), ("NUL", "NUL_"), ("aux", "aux_"), ("PRN", "PRN_"),
                     ("COM0", "COM0"), ("CONSOLE", "CONSOLE"), ("Café Ünïcode", "Caf_-_n_code")])
        {
            Assert.Equal(stem, Reports.FileStem(name), $"stem for {name}");
        }
    }

    public static void NumberedNamesRunOutWithAnError()
    {
        using var directory = new TempDirectory();
        File.Create(Path.Combine(directory.Path, "full.txt")).Dispose();
        for (int suffix = 1; suffix <= 10_000; suffix++)
        {
            File.Create(Path.Combine(directory.Path, $"full-{suffix}.txt")).Dispose();
        }

        AppException error = Assert.Throws<AppException>(() => Reports.WriteReport(directory.Path, "full", "contents"));

        Assert.Contains("exhausted", error.Message);
    }

    public static void MissingDirectoryIsAReportError()
    {
        using var directory = new TempDirectory();
        AppException error = Assert.Throws<AppException>(() =>
            Reports.WriteReport(Path.Combine(directory.Path, "missing"), "name", "contents"));
        Assert.Contains("Could not create report file", error.Message);
    }

    public static void SettingsAreExclusiveAndPrivateOnEveryPlatform()
    {
        using var directory = new TempDirectory();
        string first = Reports.WriteSettings(directory.Path, "all-registrations", "safe");
        string second = Reports.WriteSettings(directory.Path, "all-registrations", "next");
        Assert.Equal("all-registrations-settings.md", Path.GetFileName(first));
        Assert.Equal("all-registrations-settings-1.md", Path.GetFileName(second));
        Assert.Equal("safe", File.ReadAllText(first));
        Assert.Equal("next", File.ReadAllText(second));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(second), "file mode");
        }
        else
        {
            FileSecurity security = new FileInfo(second).GetAccessControl();
            SecurityIdentifier user = WindowsIdentity.GetCurrent().User!;
            var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            Assert.True(security.AreAccessRulesProtected, "report ACL does not inherit other users");
            Assert.Equal<IdentityReference?>(user, security.GetOwner(typeof(SecurityIdentifier)), "owner is the current user");
            var grantees = new List<IdentityReference>();
            foreach (FileSystemAccessRule rule in security.GetAccessRules(includeExplicit: true, includeInherited: true, targetType: typeof(SecurityIdentifier)))
            {
                grantees.Add(rule.IdentityReference);
            }
            Assert.Equal(2, grantees.Count, "ACL entries");
            Assert.True(grantees.Contains(user) && grantees.Contains(system), "only the current user and SYSTEM are granted");
        }
    }
}

/// <summary>Ported from keyvault.rs.</summary>
static class KeyVaultTests
{
    public static void VaultUrisAllowOnlyPublicDnsOrigin()
    {
        Assert.Equal("https://example-123.vault.azure.net", KeyVault.ParseVaultUri("https://Example-123.vault.azure.net/"));
        // The Rust test also listed https://Key.vault.azure.net as invalid, but no rule in
        // parse_vault_uri rejects it ("key" is a valid vault name), so it is left out here.
        foreach (string uri in (string[])[
                     "http://vault.vault.azure.net",
                     "https://vault.vault.azure.net:443",
                     "https://user@vault.vault.azure.net",
                     "https://vault.vault.azure.net/path",
                     "https://vault.vault.azure.net/?next=https://evil.example",
                     "https://evil.example"])
        {
            Assert.Throws<UsageException>(() => KeyVault.ParseVaultUri(uri));
        }
    }

    public static void SecretNamesAreAsciiAndBounded()
    {
        Assert.True(KeyVault.ValidSecretName("client-secret-1"), "hyphenated name is valid");
        Assert.False(KeyVault.ValidSecretName("secret_name"), "underscore is invalid");
        Assert.False(KeyVault.ValidSecretName("clé"), "non-ASCII is invalid");
        Assert.False(KeyVault.ValidSecretName(new string('x', 128)), "128 characters is too long");
    }

    private const string VaultUri = "https://vault-name.vault.azure.net";
    private static readonly DateTimeOffset Expiry = DateTimeOffset.UnixEpoch.AddDays(20000);
    private static readonly Dictionary<string, string> Tags = new() { ["entra-client-id"] = "client" };

    private static Task<string> Store(FakeVault vault, DateTimeOffset? notBefore = null) =>
        KeyVault.SetSecretAsync(VaultUri, new FakeCredential(), "secret-name", "never-log-this", Expiry, notBefore, Tags, vault.Transport());

    public static async Task SecretIsStoredWithOneAuthorizedPut()
    {
        var vault = new FakeVault(200,
            """{"id":"https://vault-name.vault.azure.net/secrets/secret-name/version","value":"never-log-this","attributes":{"enabled":true}}""");
        DateTimeOffset notBefore = Expiry.AddDays(-30);

        string id = await Store(vault, notBefore);

        Assert.Equal("https://vault-name.vault.azure.net/secrets/secret-name/version", id);
        VaultRequest put = vault.AuthorizedRequests.Single();
        Assert.Equal("PUT", put.Method);
        Assert.Equal("/secrets/secret-name", put.Uri.AbsolutePath);
        Assert.Equal("Bearer vault-token", put.Authorization);
        JsonNode body = JsonNode.Parse(put.Body)!;
        Assert.Equal("never-log-this", JsonUtil.Str(body, "value"));
        Assert.Equal("client", JsonUtil.Str(body["tags"], "entra-client-id"));
        Assert.Equal(Expiry.ToUnixTimeSeconds(), body["attributes"]!["exp"]!.GetValue<long>());
        Assert.Equal(notBefore.ToUnixTimeSeconds(), body["attributes"]!["nbf"]!.GetValue<long>());
        Assert.True(vault.Requests.Count <= 2, "at most the challenge probe plus one PUT");
    }

    public static async Task VaultErrorsReportOnlyTheStatusAndAreNotRetried()
    {
        foreach (int status in (int[])[403, 429, 500, 503])
        {
            var vault = new FakeVault(status, """{"error":{"message":"sensitive vault body"}}""");

            AppException error = await Assert.ThrowsAsync<AppException>(() => Store(vault));

            Assert.Contains($"HTTP {status}", error.Message);
            Assert.DoesNotContain("sensitive vault body", error.Message);
            Assert.DoesNotContain("never-log-this", error.Message);
            Assert.Equal(1, vault.AuthorizedRequests.Count, $"authorized requests for HTTP {status} (no retries)");
        }
    }

    public static async Task VaultRedirectsAreNotFollowed()
    {
        var vault = new FakeVault(302, null, ("Location", "https://attacker.example/secrets/secret-name"));

        AppException error = await Assert.ThrowsAsync<AppException>(() => Store(vault));

        Assert.DoesNotContain("never-log-this", error.Message);
        Assert.True(vault.Requests.All(r => r.Uri.Host == "vault-name.vault.azure.net"), "no request left the vault host");
        Assert.Equal(1, vault.AuthorizedRequests.Count, "authorized requests");
    }

    public static async Task VaultReplyWithoutAnIdOrValidJsonIsAnError()
    {
        AppException missing = await Assert.ThrowsAsync<AppException>(() => Store(new FakeVault(200, """{"value":"never-log-this"}""")));
        Assert.Contains("version ID", missing.Message);

        AppException invalid = await Assert.ThrowsAsync<AppException>(() => Store(new FakeVault(200, "not json")));
        Assert.DoesNotContain("never-log-this", invalid.Message);
    }
}
