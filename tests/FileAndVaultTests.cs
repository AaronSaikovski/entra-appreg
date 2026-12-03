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

    public static async Task SecretRequestIsSingleShotAndNeverRedirects()
    {
        var tags = new Dictionary<string, string> { ["entra-client-id"] = "client" };
        DateTimeOffset expiry = DateTimeOffset.UnixEpoch.AddDays(90);

        using (var server = new MockServer())
        {
            server.On("PUT", "/secrets/secret-name", 201,
                """{"id":"https://vault.vault.azure.net/secrets/secret-name/version"}""");
            string id = await KeyVault.SetSecretAsync(
                server.Uri.TrimEnd('/'), "test-token", "secret-name", "never-log-this", expiry, null, tags);
            Assert.Equal("https://vault.vault.azure.net/secrets/secret-name/version", id);

            IReadOnlyList<RecordedRequest> requests = server.Requests;
            Assert.Equal(1, requests.Count, "request count");
            Assert.Equal("Bearer test-token", requests[0].Headers["authorization"]);
            JsonNode body = JsonNode.Parse(requests[0].Body)!;
            Assert.Equal("never-log-this", JsonUtil.Str(body, "value"));
            Assert.Equal("client", JsonUtil.Str(body["tags"], "entra-client-id"));
        }

        using (var redirect = new MockServer())
        {
            redirect.On("PUT", "/secrets/secret-name", 302, null, ("location", "https://attacker.example/"));
            AppException error = await Assert.ThrowsAsync<AppException>(() => KeyVault.SetSecretAsync(
                redirect.Uri.TrimEnd('/'), "test-token", "secret-name", "never-log-this", expiry, null, tags));
            Assert.DoesNotContain("never-log-this", error.Message);
            Assert.Equal(1, redirect.Requests.Count, "request count");
        }
    }
}
