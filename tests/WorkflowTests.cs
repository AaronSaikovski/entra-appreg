using System.Text.Json.Nodes;

/// <summary>Ported from app.rs, create.rs and workflows.rs.</summary>
static class WorkflowTests
{
    private const string Organization = """{"value":[{"id":"tenant-id","displayName":"Tenant"}]}""";

    // ----- list and export (app.rs) -----

    public static async Task ListOrdersFirstNThenStablyAsciiSortsAndEscapesFilter()
    {
        using var server = new MockServer();
        server.On("GET", "/v1.0/organization", 200, Organization);
        server.On("GET", "/v1.0/applications", 200, """
            {"value":[
              {"displayName":"Beta","appId":"client-b","id":"object-b"},
              {"displayName":"alpha","appId":"client-a","id":"object-a"},
              {"displayName":"Gamma","appId":"client-g","id":"object-g"}
            ]}
            """);
        using GraphClient graph = TestHelpers.Graph(server);
        Options options = TestHelpers.Run("list", "--name", "A'&", "--top", "2");
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        await Workflows.ListAsync(options, graph, stdout, stderr);

        string output = stdout.ToString();
        Assert.Contains("1. \"alpha\"", output);
        Assert.Contains("2. \"Beta\"", output);
        Assert.DoesNotContain("Gamma", output);
        Assert.Contains("Showing the first 2 app registrations", output);
        Assert.Contains("Tenant ID: tenant-id", output);
        Assert.Equal("", stderr.ToString(), "stderr");
        RecordedRequest query = server.Requests.Single(r => r.Path == "/v1.0/applications");
        Assert.Equal("startswith(displayName,'A''&')", query.Query["$filter"]);
    }

    public static async Task ExportReadFailureNeverCreatesADocumentOrExposesGraphBody()
    {
        using var server = new MockServer();
        server.On("GET", "/v1.0/applications/object", 200, """
            {"id":"object","appId":"client","displayName":"Sensitive",
             "passwordCredentials":[{"secretText":"never-write"}],
             "authenticationBehaviors":{},"managerApplications":[]}
            """);
        server.On("GET", "/v1.0/applications/object/owners", 500, "sensitive Graph body");
        using GraphClient graph = TestHelpers.Graph(server);
        using var directory = new TempDirectory();
        using var staging = new TempDirectory();
        var stdout = new StringWriter();

        AppException error = await Assert.ThrowsAsync<AppException>(() =>
            Workflows.ExportAsync(TestHelpers.Run("export", "--appid", "object"), graph, directory.Path, stdout, staging.Path));

        Assert.DoesNotContain("sensitive Graph body", error.Message);
        Assert.Equal("", stdout.ToString(), "stdout");
        Assert.Equal(0, directory.FileCount, "files written");
        Assert.Equal(0, staging.FileCount, "staging files left behind");
    }

    public static async Task ExportAllStreamsPagesAndKeepsRegistrationOrder()
    {
        using var server = new MockServer();
        server.On("GET", "/v1.0/applications", 200,
            $$"""{"value":[{"id":"first"}],"@odata.nextLink":"{{server.GraphBase}}applications/page2?$skiptoken=page2"}""");
        server.On("GET", "/v1.0/applications/page2", 200, """{"value":[{"id":"second"}]}""");
        foreach ((string id, string name) in (ValueTuple<string, string>[])[("first", "First"), ("second", "Second")])
        {
            server.On("GET", $"/v1.0/applications/{id}", 200,
                $$"""{"id":"{{id}}","appId":"client-{{id}}","displayName":"{{name}}","authenticationBehaviors":{},"managerApplications":[]}""");
            foreach (string relation in (string[])["owners", "federatedIdentityCredentials", "extensionProperties",
                         "appManagementPolicies", "tokenIssuancePolicies", "tokenLifetimePolicies"])
            {
                server.On("GET", $"/v1.0/applications/{id}/{relation}", 200, """{"value":[]}""");
            }
            server.On("GET", $"/v1.0/applications/{id}/createdOnBehalfOf", 404);
        }
        using GraphClient graph = TestHelpers.Graph(server);
        using var directory = new TempDirectory();
        using var staging = new TempDirectory();
        var stdout = new StringWriter();

        await Workflows.ExportAsync(TestHelpers.Run("export", "--all"), graph, directory.Path, stdout, staging.Path);

        Assert.Equal(0, staging.FileCount, "staging files left behind");

        string markdown = File.ReadAllText(Path.Combine(directory.Path, "all-registrations-settings.md"));
        Assert.True(markdown.IndexOf("Registration 1", StringComparison.Ordinal) < markdown.IndexOf("Registration 2", StringComparison.Ordinal));
        Assert.Contains("****", markdown);
        Assert.Equal(20, server.Requests.Count, "two listing pages and nine requests per registration");
    }

    // ----- create (create.rs) -----

    public static void ValidatesAudiencesRedirectsAndUtf16SecretDescription()
    {
        Assert.Equal("AzureADMyOrg", Workflows.ResolveAudience(null));
        Assert.Throws<UsageException>(() => Workflows.ResolveAudience("invalid"));
        Assert.SequenceEqual(
            ["https://example.invalid/cb"],
            Workflows.ResolveRedirects(["https://example.invalid/cb,https://example.invalid/cb"]));
        Assert.Throws<UsageException>(() => Workflows.ResolveRedirects(["https:host"]));
        string description = Workflows.SecretDescription(string.Concat(Enumerable.Repeat("😀", 70)));
        Assert.True(description.Length <= 128, $"description is {description.Length} UTF-16 units");
    }

    public static void MissingKeyIdErrorPointsToTheRecoveryLocation()
    {
        Assert.Equal(
            "Graph's addPassword response had a missing or invalid keyId; the secret remains in Key Vault (version ID in the report).",
            Workflows.MissingKeyIdMessage(inKeyVault: true));
        Assert.Equal(
            "Graph's addPassword response had a missing or invalid keyId; the plaintext secret is retained for recovery.",
            Workflows.MissingKeyIdMessage(inKeyVault: false));
    }

    public static void StoredSecretReportShowsVaultReferenceNotPlaintext()
    {
        const string versionId = "https://vault.vault.azure.net/secrets/client-secret/version";
        string report = Workflows.BuildCreateReport(new CreateReport(
            "Sample", "AzureADMyOrg", "tenant", "object", "client", "service-principal", [], null,
            new ReportSecret("Sample secret", null, "must-not-appear", null, DateTimeOffset.UnixEpoch.AddDays(90),
                "client-secret", "https://vault.vault.azure.net", versionId)));

        Assert.Contains($"Secret value:            (stored in Key Vault: {versionId})", report);
        Assert.Contains("Key Vault secret:        client-secret in https://vault.vault.azure.net", report);
        Assert.Contains($"Key Vault secret ID:     {versionId}", report);
        Assert.DoesNotContain("must-not-appear", report);
    }

    public static async Task CreateValidationAndDuplicateNamesAreUsageErrors()
    {
        using var server = new MockServer();
        server.On("GET", "/v1.0/applications", 200, """{"value":[{"id":"duplicate"}]}""");
        using GraphClient graph = TestHelpers.Graph(server);
        using var directory = new TempDirectory();
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        UsageException invalid = await Assert.ThrowsAsync<UsageException>(() => Workflows.CreateAsync(
            TestHelpers.Run("--name", "Sample", "--audience", "invalid"), graph, stdout, stderr, directory.Path));
        Assert.Equal(2, invalid.ExitCode, "exit code");

        UsageException duplicate = await Assert.ThrowsAsync<UsageException>(() => Workflows.CreateAsync(
            TestHelpers.Run("--name", "Sample"), graph, stdout, stderr, directory.Path));
        Assert.Equal(2, duplicate.ExitCode, "exit code");
        Assert.Equal(1, server.Requests.Count, "request count");
    }

    public static async Task CreateReadsChecksBeforeMutationAndWritesRecoveryReport()
    {
        using var server = new MockServer();
        server.On("GET", "/v1.0/applications", 200, """{"value":[]}""");
        server.On("GET", "/v1.0/organization", 200, Organization);
        server.On("POST", "/v1.0/applications", 201, """{"id":"object","appId":"client"}""");
        server.On("POST", "/v1.0/servicePrincipals", 201, """{"id":"service-principal"}""");
        server.On("GET", "/v1.0/applications/object", 200,
            """{"id":"object","appId":"client","displayName":"Sample","api":{"oauth2PermissionScopes":[]},"optionalClaims":{}}""");
        server.On("PATCH", "/v1.0/applications/object", 204);
        server.On("POST", "/v1.0/applications/object/addPassword", 200,
            """{"secretText":"one-time-secret","keyId":"secret-key-id"}""");
        using GraphClient graph = TestHelpers.Graph(server);
        using var directory = new TempDirectory();
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        Options options = TestHelpers.Run(
            "--name", "Sample", "--scope-name", "access_as_user", "--scope-consent", "user", "--create-secret");

        await Workflows.CreateAsync(options, graph, stdout, stderr, directory.Path);

        IReadOnlyList<RecordedRequest> requests = server.Requests;
        Assert.Equal(7, requests.Count, "request count");
        Assert.SequenceEqual(["GET", "GET"], requests.Take(2).Select(r => r.Method)); // Reads before any change.
        string report = File.ReadAllText(Path.Combine(directory.Path, "Sample.txt"));
        Assert.Contains("one-time-secret", report);
        Assert.Contains("secret-key-id", report);
        Assert.Contains("api://client/access_as_user", report);
        Assert.Contains("Wrote details to", stdout.ToString());
    }

    public static async Task RedirectedCreateOutputStoresRecoveryReportPrivately()
    {
        using var server = new MockServer();
        server.On("GET", "/v1.0/applications", 200, """{"value":[]}""");
        server.On("GET", "/v1.0/organization", 200, Organization);
        server.On("POST", "/v1.0/applications", 201, """{"id":"object","appId":"client"}""");
        server.On("POST", "/v1.0/servicePrincipals", 201, """{"id":"service-principal"}""");
        server.On("GET", "/v1.0/applications/object", 200,
            """{"id":"object","appId":"client","displayName":"Sample","api":{"oauth2PermissionScopes":[]},"optionalClaims":{}}""");
        server.On("PATCH", "/v1.0/applications/object", 204);
        server.On("POST", "/v1.0/applications/object/addPassword", 200,
            """{"secretText":"one-time-secret","keyId":"secret-key-id"}""");
        using GraphClient graph = TestHelpers.Graph(server);
        using var directory = new TempDirectory();
        string badOutputDirectory = Path.Combine(directory.Path, "missing");
        string recoveryDirectory = Path.Combine(directory.Path, "recovery");
        Directory.CreateDirectory(recoveryDirectory);
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        await Assert.ThrowsAsync<AppException>(() => Workflows.CreateAsync(
            TestHelpers.Run("--name", "Sample", "--create-secret"), graph, stdout, stderr, badOutputDirectory,
            stdoutIsRedirected: true, secureRecoveryDirectory: recoveryDirectory));

        Assert.DoesNotContain("one-time-secret", stdout.ToString());
        Assert.Contains(recoveryDirectory, stderr.ToString());
        string reportPath = Directory.GetFiles(recoveryDirectory).Single();
        Assert.Contains("one-time-secret", File.ReadAllText(reportPath));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(reportPath), "recovery report mode");
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                File.GetUnixFileMode(recoveryDirectory), "pre-existing recovery directory is tightened to owner-only");
        }
    }

    public static async Task ServicePrincipalFailureIsReportedWithoutAReport()
    {
        using var server = new MockServer();
        server.On("GET", "/v1.0/applications", 200, """{"value":[]}""");
        server.On("GET", "/v1.0/organization", 200, Organization);
        server.On("POST", "/v1.0/applications", 201, """{"id":"object","appId":"client"}""");
        server.On("POST", "/v1.0/servicePrincipals", 403, """{"error":{"message":"service principal blocked"}}""");
        using GraphClient graph = TestHelpers.Graph(server);
        using var directory = new TempDirectory();
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        AppException error = await Assert.ThrowsAsync<AppException>(() => Workflows.CreateAsync(
            TestHelpers.Run("--name", "Sample", "--create-secret"), graph, stdout, stderr, directory.Path));

        Assert.False(error is UsageException, "runtime error, not a usage error");
        Assert.Contains("403", error.Message);
        Assert.DoesNotContain("service principal blocked", error.Message);
        Assert.Contains("AUTH_CLIENT_ID=client", stdout.ToString());
        Assert.Contains("az ad sp create --id client", stderr.ToString());
        Assert.Equal(4, server.Requests.Count, "request count");
        Assert.Equal(0, directory.FileCount, "files written");
    }

    // ----- delete and expose-api (workflows.rs) -----

    public static async Task DeleteRequiresAnExactYesLine()
    {
        foreach ((string answer, bool shouldDelete) in (ValueTuple<string, bool>[])[
                     ("yes\n", true), ("yes\r\n", true), ("yes", false), ("YES\n", false), ("yes \n", false), ("\n", false)])
        {
            using var server = new MockServer();
            server.On("GET", "/v1.0/applications/object", 200, """{"id":"object","appId":"client","displayName":"Sample"}""");
            if (shouldDelete)
            {
                server.On("DELETE", "/v1.0/applications/object", 204);
            }
            using GraphClient graph = TestHelpers.Graph(server);

            await Workflows.DeleteAsync(
                TestHelpers.Run("delete", "--appid", "object"), graph, new StringReader(answer), new StringWriter());

            Assert.Equal(shouldDelete ? 2 : 1, server.Requests.Count, $"requests for answer {TextUtil.DebugQuote(answer)}");
        }
    }

    public static async Task ExposeApiPreservesExistingApiAndClaimsWhileAddingV2AuthTime()
    {
        using var server = new MockServer();
        server.On("GET", "/v1.0/applications/object", 200, """
            {
              "id": "object", "appId": "client", "displayName": "Example",
              "identifierUris": ["https://api.example"],
              "api": {
                "requestedAccessTokenVersion": 1,
                "unknownApiField": {"keep": true},
                "oauth2PermissionScopes": [{"id": "existing-id", "value": "existing"}]
              },
              "optionalClaims": {
                "idToken": [{"name": "upn"}],
                "accessToken": [{"name": "email"}],
                "saml2Token": []
              }
            }
            """);
        server.On("PATCH", "/v1.0/applications/object", 204);
        using GraphClient graph = TestHelpers.Graph(server);

        await Workflows.ExposeApiAsync(
            TestHelpers.Run("expose-api", "--appid", "object", "--scope-name", "read", "--scope-consent", "users"),
            graph, new StringWriter());

        JsonNode body = JsonNode.Parse(server.Requests[1].Body)!;
        Assert.Equal(true, body["api"]!["unknownApiField"]!["keep"]!.GetValue<bool>());
        Assert.Equal(2, body["api"]!["requestedAccessTokenVersion"]!.GetValue<int>());
        Assert.Equal(2, body["api"]!["oauth2PermissionScopes"]!.AsArray().Count, "scope count");
        Assert.Equal("upn", JsonUtil.Str(body["optionalClaims"]!["idToken"]![0], "name"));
        Assert.Equal("email", JsonUtil.Str(body["optionalClaims"]!["accessToken"]![0], "name"));
        Assert.Equal("auth_time", JsonUtil.Str(body["optionalClaims"]!["accessToken"]![1], "name"));
        Assert.False(body.AsObject().ContainsKey("identifierUris"), "existing identifier URI is kept");
        Assert.Equal("Access Example", JsonUtil.Str(body["api"]!["oauth2PermissionScopes"]![1], "userConsentDisplayName"));
    }
}
