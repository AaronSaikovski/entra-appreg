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

    // ----- shared setup for the tests below -----

    private const string Secret = "one-time-secret";

    /// <summary>A mock Graph that accepts a full create (app, service principal, scope patch, secret).</summary>
    private static MockServer CreateServer(string addPasswordReply = $$"""{"secretText":"{{Secret}}","keyId":"secret-key-id"}""")
    {
        var server = new MockServer();
        server.On("GET", "/v1.0/applications", 200, """{"value":[]}""");
        server.On("GET", "/v1.0/organization", 200, Organization);
        server.On("POST", "/v1.0/applications", 201, """{"id":"object","appId":"client"}""");
        server.On("POST", "/v1.0/servicePrincipals", 201, """{"id":"service-principal"}""");
        server.On("GET", "/v1.0/applications/object", 200,
            """{"id":"object","appId":"client","displayName":"Sample","api":{"oauth2PermissionScopes":[]},"optionalClaims":{}}""");
        server.On("PATCH", "/v1.0/applications/object", 204);
        server.On("POST", "/v1.0/applications/object/addPassword", 200, addPasswordReply);
        return server;
    }

    /// <summary>Adds an exportable registration (the app plus empty relationships).</summary>
    private static void AddRegistration(MockServer server, string id, string displayName, string extraJson = "")
    {
        server.On("GET", $"/v1.0/applications/{id}", 200,
            $$"""{"id":"{{id}}","appId":"client-{{id}}","displayName":"{{displayName}}","authenticationBehaviors":{},"managerApplications":[]{{extraJson}}}""");
        foreach (string relation in (string[])["owners", "federatedIdentityCredentials", "extensionProperties",
                     "appManagementPolicies", "tokenIssuancePolicies", "tokenLifetimePolicies"])
        {
            server.On("GET", $"/v1.0/applications/{id}/{relation}", 200, """{"value":[]}""");
        }
    }

    private static string[] VaultArgs(params string[] extra) =>
        ["--name", "Sample", "--create-secret", "--keyvault-uri", "https://vault-name.vault.azure.net", "--keyvault-secret-name", "client-secret", .. extra];

    /// <summary>Asserts a usage error, whether the parser or the workflow catches it, before any Graph request.</summary>
    private static async Task AssertUsageErrorBeforeAnyRequest(params string[] args)
    {
        using var server = new MockServer();
        using GraphClient graph = TestHelpers.Graph(server);
        using var directory = new TempDirectory();
        try
        {
            Options options = TestHelpers.Run(args);
            UsageException error = await Assert.ThrowsAsync<UsageException>(() =>
                Workflows.CreateAsync(options, graph, new StringWriter(), new StringWriter(), directory.Path));
            Assert.Equal(2, error.ExitCode, "exit code");
        }
        catch (CliException)
        {
            // Rejected by the parser, which is also exit code 2.
        }
        Assert.Equal(0, server.Requests.Count, $"requests for: {string.Join(' ', args)}");
    }

    // ----- create: Key Vault -----

    public static async Task CreateStoresTheSecretInKeyVault()
    {
        using MockServer server = CreateServer();
        using GraphClient graph = TestHelpers.Graph(server);
        using var directory = new TempDirectory();
        var vault = new FakeVault(200,
            """{"id":"https://vault-name.vault.azure.net/secrets/client-secret/v1","value":"x","attributes":{"enabled":true}}""");
        var credential = new FakeCredential();

        await Workflows.CreateAsync(TestHelpers.Run(VaultArgs()), graph, new StringWriter(), new StringWriter(), directory.Path,
            keyVault: new KeyVaultAccess(credential, vault.Transport()));

        string report = File.ReadAllText(Path.Combine(directory.Path, "Sample.txt"));
        Assert.Contains("(stored in Key Vault: https://vault-name.vault.azure.net/secrets/client-secret/v1)", report);
        Assert.DoesNotContain(Secret, report);
        JsonNode put = JsonNode.Parse(vault.AuthorizedRequests.Single().Body)!;
        Assert.Equal(Secret, JsonUtil.Str(put, "value"));
        Assert.Equal("client", JsonUtil.Str(put["tags"], "entra-client-id"));
        Assert.Equal("secret-key-id", JsonUtil.Str(put["tags"], "entra-key-id"));
        Assert.Equal(1, credential.Calls, "the vault token is fetched once, ahead of time");
    }

    public static async Task KeyVaultFailureKeepsTheSecretInARecoveryReport()
    {
        using MockServer server = CreateServer();
        using GraphClient graph = TestHelpers.Graph(server);
        using var directory = new TempDirectory();
        var vault = new FakeVault(403, """{"error":{"message":"sensitive vault body"}}""");

        AppException error = await Assert.ThrowsAsync<AppException>(() => Workflows.CreateAsync(
            TestHelpers.Run(VaultArgs()), graph, new StringWriter(), new StringWriter(), directory.Path,
            keyVault: new KeyVaultAccess(new FakeCredential(), vault.Transport())));

        Assert.Contains("HTTP 403", error.Message);
        Assert.Contains("retained in the report", error.Message);
        Assert.DoesNotContain(Secret, error.Message);
        Assert.DoesNotContain("sensitive vault body", error.Message);
        Assert.Contains(Secret, File.ReadAllText(Path.Combine(directory.Path, "Sample.txt")));
    }

    public static async Task VaultSignInFailureStopsBeforeAnythingIsCreated()
    {
        using MockServer server = CreateServer();
        using GraphClient graph = TestHelpers.Graph(server);
        using var directory = new TempDirectory();

        AppException error = await Assert.ThrowsAsync<AppException>(() => Workflows.CreateAsync(
            TestHelpers.Run(VaultArgs()), graph, new StringWriter(), new StringWriter(), directory.Path,
            keyVault: new KeyVaultAccess(new FailingCredential())));

        Assert.Contains("az login", error.Message);
        Assert.False(server.Requests.Any(r => r.Method != "GET"), "no Graph changes were made");
        Assert.Equal(0, directory.FileCount, "files written");
    }

    // ----- create: other paths -----

    public static async Task CreateValidatesSecretAndVaultOptionsBeforeAnyRequest()
    {
        await AssertUsageErrorBeforeAnyRequest("--name", "Sample", "--create-secret", "--secret-expiry", "custom");
        await AssertUsageErrorBeforeAnyRequest("--name", "Sample", "--create-secret", "--secret-expiry", "custom", "--secret-start", "01/01/2020", "--secret-end", "01/01/2099");
        await AssertUsageErrorBeforeAnyRequest("--name", "Sample", "--create-secret", "--secret-start", "01/01/2099", "--secret-end", "01/01/2098");
        await AssertUsageErrorBeforeAnyRequest("--name", "Sample", "--create-secret", "--secret-end", "31/02/2099");
        await AssertUsageErrorBeforeAnyRequest("--name", "Sample", "--create-secret", "--secret-expiry", "100");
        await AssertUsageErrorBeforeAnyRequest("--name", "Sample", "--create-secret", "--secret-expiry", "90", "--secret-end", "01/01/2099");
        await AssertUsageErrorBeforeAnyRequest("--name", "Sample", "--secret-expiry", "90");
        await AssertUsageErrorBeforeAnyRequest("--name", "Sample", "--keyvault-uri", "https://vault-name.vault.azure.net", "--keyvault-secret-name", "client-secret");
        await AssertUsageErrorBeforeAnyRequest("--name", "Sample", "--create-secret", "--keyvault-uri", "https://vault-name.vault.azure.net");
        await AssertUsageErrorBeforeAnyRequest("--name", "Sample", "--create-secret", "--keyvault-uri", "https://evil.example", "--keyvault-secret-name", "client-secret");
        await AssertUsageErrorBeforeAnyRequest("--name", "Sample", "--create-secret", "--keyvault-uri", "https://vault-name.vault.azure.net", "--keyvault-secret-name", "bad_name");
        await AssertUsageErrorBeforeAnyRequest("--name", "Sample", "--scope-name", ".bad");
        await AssertUsageErrorBeforeAnyRequest("--name", "Sample", "--scope-name", "read", "--scope-user-display-name", "Read");
        await AssertUsageErrorBeforeAnyRequest("--name", " ");
    }

    public static async Task CreateWithAnExistingAppIdChangesNothing()
    {
        using var server = new MockServer();
        server.On("GET", "/v1.0/applications/existing", 200, """{"id":"existing","appId":"client"}""");
        using GraphClient graph = TestHelpers.Graph(server);
        using var directory = new TempDirectory();
        var stdout = new StringWriter();

        await Workflows.CreateAsync(TestHelpers.Run("--name", "Sample", "--appid", "existing"), graph, stdout, new StringWriter(), directory.Path);

        Assert.Contains("already exists", stdout.ToString());
        Assert.Equal(1, server.Requests.Count, "request count");
        Assert.Equal(0, directory.FileCount, "files written");
    }

    public static async Task CreateWithoutSecretOrScopeWritesAPlainReport()
    {
        using MockServer server = CreateServer();
        using GraphClient graph = TestHelpers.Graph(server);
        using var directory = new TempDirectory();
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        await Workflows.CreateAsync(TestHelpers.Run("--name", "Sample"), graph, stdout, stderr, directory.Path);

        Assert.Contains("Skipping client secret", stdout.ToString());
        Assert.Contains("Skipping API scope", stdout.ToString());
        Assert.Contains("no --redirect-urls", stderr.ToString());
        string report = File.ReadAllText(Path.Combine(directory.Path, "Sample.txt"));
        Assert.DoesNotContain("Secret value", report);
        Assert.False(server.Requests.Any(r => r.Path.EndsWith("/addPassword", StringComparison.Ordinal)), "no secret requested");
    }

    public static async Task InteractiveCreatePrintsTheReportWhenItCannotBeWritten()
    {
        using MockServer server = CreateServer();
        using GraphClient graph = TestHelpers.Graph(server);
        using var directory = new TempDirectory();
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        await Assert.ThrowsAsync<AppException>(() => Workflows.CreateAsync(
            TestHelpers.Run("--name", "Sample", "--create-secret"), graph, stdout, stderr,
            Path.Combine(directory.Path, "missing"), stdoutIsRedirected: false));

        Assert.Contains(Secret, stdout.ToString());
        Assert.Contains("Printing the values here", stderr.ToString());
    }

    public static async Task RedirectedCreateNeverPrintsTheSecretEvenIfRecoveryFails()
    {
        using MockServer server = CreateServer();
        using GraphClient graph = TestHelpers.Graph(server);
        using var directory = new TempDirectory();
        string notADirectory = directory.Write("recovery-is-a-file", "x");
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        await Assert.ThrowsAsync<AppException>(() => Workflows.CreateAsync(
            TestHelpers.Run("--name", "Sample", "--create-secret"), graph, stdout, stderr,
            Path.Combine(directory.Path, "missing"), stdoutIsRedirected: true, secureRecoveryDirectory: notADirectory));

        Assert.DoesNotContain(Secret, stdout.ToString());
        Assert.DoesNotContain(Secret, stderr.ToString());
        Assert.Contains("Sensitive values were not printed", stderr.ToString());
    }

    public static async Task MissingKeyIdStillWritesTheSecretThenFails()
    {
        using MockServer server = CreateServer(addPasswordReply: $$"""{"secretText":"{{Secret}}"}""");
        using GraphClient graph = TestHelpers.Graph(server);
        using var directory = new TempDirectory();

        AppException error = await Assert.ThrowsAsync<AppException>(() => Workflows.CreateAsync(
            TestHelpers.Run("--name", "Sample", "--create-secret"), graph, new StringWriter(), new StringWriter(), directory.Path));

        Assert.Equal(Workflows.MissingKeyIdMessage(inKeyVault: false), error.Message);
        string report = File.ReadAllText(Path.Combine(directory.Path, "Sample.txt"));
        Assert.Contains(Secret, report);
        Assert.Contains("(not returned by Graph)", report);
    }

    // ----- expose-api -----

    public static async Task ExposeApiRefusesADuplicateScope()
    {
        using var server = new MockServer();
        server.On("GET", "/v1.0/applications/object", 200,
            """{"id":"object","appId":"client","displayName":"Example","api":{"oauth2PermissionScopes":[{"id":"x","value":"Read"}]},"optionalClaims":{}}""");
        using GraphClient graph = TestHelpers.Graph(server);

        AppException error = await Assert.ThrowsAsync<AppException>(() => Workflows.ExposeApiAsync(
            TestHelpers.Run("expose-api", "--appid", "object", "--scope-name", "read"), graph, new StringWriter()));

        Assert.Contains("already has a scope", error.Message);
        Assert.False(server.Requests.Any(r => r.Method == "PATCH"), "nothing was changed");
    }

    public static async Task ExposeApiReportsAMissingApp()
    {
        using var server = new MockServer();
        using GraphClient graph = TestHelpers.Graph(server);

        AppException error = await Assert.ThrowsAsync<AppException>(() => Workflows.ExposeApiAsync(
            TestHelpers.Run("expose-api", "--appid", "missing", "--scope-name", "read"), graph, new StringWriter()));

        Assert.Contains("Application not found", error.Message);
    }

    public static async Task ExposeApiSetsTheDefaultIdentifierUri()
    {
        using var server = new MockServer();
        server.On("GET", "/v1.0/applications/object", 200,
            """{"id":"object","appId":"client","displayName":"Example","identifierUris":[],"api":{},"optionalClaims":{}}""");
        server.On("PATCH", "/v1.0/applications/object", 204);
        using GraphClient graph = TestHelpers.Graph(server);
        var stdout = new StringWriter();

        await Workflows.ExposeApiAsync(TestHelpers.Run("expose-api", "--appid", "object", "--scope-name", "read"), graph, stdout);

        JsonNode body = JsonNode.Parse(server.Requests.Single(r => r.Method == "PATCH").Body)!;
        Assert.Equal("api://client", body["identifierUris"]![0]!.GetValue<string>());
        Assert.Equal("Admin", JsonUtil.Str(body["api"]!["oauth2PermissionScopes"]![0], "type"));
        Assert.Contains("api://client/read", stdout.ToString());
    }

    public static async Task ExposeApiValidatesScopeOptionsBeforePatching()
    {
        foreach (string[] args in (string[][])[
                     ["expose-api", "--appid", "object", "--scope-name", ".bad"],
                     ["expose-api", "--appid", "object", "--scope-name", "read", "--scope-user-description", "x"],
                     ["expose-api", "--appid", "object", "--scope-name", "read", "--scope-state", "maybe"]])
        {
            using var server = new MockServer();
            server.On("GET", "/v1.0/applications/object", 200,
                """{"id":"object","appId":"client","displayName":"Example","api":{},"optionalClaims":{}}""");
            using GraphClient graph = TestHelpers.Graph(server);
            try
            {
                await Assert.ThrowsAsync<AppException>(() => Workflows.ExposeApiAsync(TestHelpers.Run(args), graph, new StringWriter()));
            }
            catch (CliException)
            {
                // Rejected by the parser instead.
            }
            Assert.False(server.Requests.Any(r => r.Method == "PATCH"), $"no PATCH for: {string.Join(' ', args)}");
        }
    }

    // ----- list -----

    public static async Task ListJsonKeepsStdoutMachineReadable()
    {
        using var server = new MockServer();
        server.On("GET", "/v1.0/organization", 200, Organization);
        server.On("GET", "/v1.0/applications", 200,
            $$"""{"value":[{"displayName":"b","appId":"cb","id":"ob"},{"displayName":"A","appId":"ca","id":"oa"}],"@odata.nextLink":"{{server.GraphBase}}applications?$skiptoken=x"}""");
        using GraphClient graph = TestHelpers.Graph(server);
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        await Workflows.ListAsync(TestHelpers.Run("list", "--json", "--top", "2"), graph, stdout, stderr);

        JsonArray apps = JsonNode.Parse(stdout.ToString())!.AsArray();
        Assert.SequenceEqual(["A", "b"], apps.Select(app => JsonUtil.Str(app, "displayName")!));
        Assert.Equal("oa", JsonUtil.Str(apps[0], "id"));
        Assert.Equal("ca", JsonUtil.Str(apps[0], "appId"));
        Assert.Contains("Tenant ID: tenant-id", stderr.ToString());
        Assert.Contains("more exist", stderr.ToString());
    }

    public static async Task ListSaysWhenNothingMatches()
    {
        foreach ((string[] args, string expected) in (ValueTuple<string[], string>[])[
                     (["list"], "No app registrations found."),
                     (["list", "--name", "Zed"], "No app registrations found with a name starting with 'Zed'.")])
        {
            using var server = new MockServer();
            server.On("GET", "/v1.0/organization", 200, Organization);
            server.On("GET", "/v1.0/applications", 200, """{"value":[]}""");
            using GraphClient graph = TestHelpers.Graph(server);
            var stdout = new StringWriter();

            await Workflows.ListAsync(TestHelpers.Run(args), graph, stdout, new StringWriter());

            Assert.Contains(expected, stdout.ToString());
        }
    }

    // ----- export -----

    public static async Task ExportByClientIdNamesTheFileAfterTheApp()
    {
        using var server = new MockServer();
        AddRegistration(server, "object", "Contoso Web");
        server.On("GET", "/v1.0/applications(appId='client-object')", 200,
            """{"id":"object","appId":"client-object","displayName":"Contoso Web","authenticationBehaviors":{},"managerApplications":[]}""");
        server.On("GET", "/v1.0/applications/client-object", 404);
        using GraphClient graph = TestHelpers.Graph(server);
        using var directory = new TempDirectory();
        var stdout = new StringWriter();

        await Workflows.ExportAsync(TestHelpers.Run("export", "--appid", "client-object"), graph, directory.Path, stdout);
        await Workflows.ExportAsync(TestHelpers.Run("export", "--appid", "client-object"), graph, directory.Path, stdout);

        Assert.True(File.Exists(Path.Combine(directory.Path, "Contoso-Web-settings.md")), "first export");
        Assert.True(File.Exists(Path.Combine(directory.Path, "Contoso-Web-settings-1.md")), "second export gets a suffix");
        Assert.SequenceEqual(
            [Path.Combine(directory.Path, "Contoso-Web-settings.md"), Path.Combine(directory.Path, "Contoso-Web-settings-1.md")],
            stdout.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }

    public static async Task ExportOfAMissingAppFailsWithoutAFile()
    {
        using var server = new MockServer();
        using GraphClient graph = TestHelpers.Graph(server);
        using var directory = new TempDirectory();

        AppException error = await Assert.ThrowsAsync<AppException>(() =>
            Workflows.ExportAsync(TestHelpers.Run("export", "--appid", "missing"), graph, directory.Path, new StringWriter()));

        Assert.Contains("not found by object ID or client ID", error.Message);
        Assert.Equal(0, directory.FileCount, "files written");
    }

    public static async Task ExportOfAnEmptyTenantSaysSo()
    {
        using var server = new MockServer();
        server.On("GET", "/v1.0/applications", 200, """{"value":[]}""");
        using GraphClient graph = TestHelpers.Graph(server);
        using var directory = new TempDirectory();

        await Workflows.ExportAsync(TestHelpers.Run("export", "--all"), graph, directory.Path, new StringWriter());

        Assert.Contains("No application registrations found.", File.ReadAllText(Path.Combine(directory.Path, "all-registrations-settings.md")));
    }

    public static async Task ExportedFileContainsNoCredentials()
    {
        using var server = new MockServer();
        AddRegistration(server, "object", "Sensitive",
            """
            ,"passwordCredentials":[{"keyId":"pw-key","secretText":"never-in-file-1"}],
            "keyCredentials":[{"keyId":"cert-key","key":"never-in-file-2","displayName":"Signing cert"}],
            "notes":"{\"clientSecret\":\"never-in-file-3\",\"kept\":\"yes\"}"
            """);
        server.On("GET", "/v1.0/applications/object/appManagementPolicies", 200,
            """{"value":[{"restrictions":{"passwordCredentials":[{"restrictionType":"passwordLifetime","maxLifetime":"P90D","secretText":"never-in-file-4"}]}}]}""");
        using GraphClient graph = TestHelpers.Graph(server);
        using var directory = new TempDirectory();

        await Workflows.ExportAsync(TestHelpers.Run("export", "--appid", "object"), graph, directory.Path, new StringWriter());

        string markdown = File.ReadAllText(Path.Combine(directory.Path, "Sensitive-settings.md"));
        foreach (string secret in (string[])["never-in-file-1", "never-in-file-2", "never-in-file-3", "never-in-file-4", "pw-key"])
        {
            Assert.DoesNotContain(secret, markdown);
        }
        Assert.Contains("cert-key", markdown);
        Assert.Contains("Signing cert", markdown);
        Assert.Contains("P90D", markdown);
        Assert.Contains("kept", markdown);
    }

    public static async Task ExportFailsWhenGraphOmitsSelectedSettings()
    {
        using var server = new MockServer();
        AddRegistration(server, "object", "Sample");
        server.On("GET", "/v1.0/applications/object", 200, """{"id":"object","appId":"client","displayName":"Sample"}""");
        using GraphClient graph = TestHelpers.Graph(server);
        using var directory = new TempDirectory();

        AppException error = await Assert.ThrowsAsync<AppException>(() =>
            Workflows.ExportAsync(TestHelpers.Run("export", "--appid", "object"), graph, directory.Path, new StringWriter()));

        Assert.Contains("authenticationBehaviors", error.Message);
        Assert.Equal(0, directory.FileCount, "files written");
    }
}

/// <summary>A credential whose sign-in always fails, as when `az login` has not been run.</summary>
sealed class FailingCredential : Azure.Core.TokenCredential
{
    public override Azure.Core.AccessToken GetToken(Azure.Core.TokenRequestContext requestContext, CancellationToken cancellationToken) =>
        throw new Azure.Identity.CredentialUnavailableException("Please run 'az login' (test).");

    public override ValueTask<Azure.Core.AccessToken> GetTokenAsync(Azure.Core.TokenRequestContext requestContext, CancellationToken cancellationToken) =>
        throw new Azure.Identity.CredentialUnavailableException("Please run 'az login' (test).");
}
