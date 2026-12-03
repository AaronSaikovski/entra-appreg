using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Azure.Core;

/// <summary>The command implementations.</summary>
static class Workflows
{
    private const string GraphAppId = "00000003-0000-0000-c000-000000000000";
    private const string UserReadId = "e1fe6dd8-ba31-4d61-89e7-88639da4683d";
    private static readonly string ReportIndent = new(' ', 25);
    private static readonly string[] Audiences =
        ["AzureADMyOrg", "AzureADMultipleOrgs", "AzureADandPersonalMicrosoftAccount", "PersonalMicrosoftAccount"];
    private static readonly int[] ExpiryDays = [90, 180, 365, 545, 730];

    private static RequiredResource GraphUserRead() => new(GraphAppId, [new ResourcePermission(UserReadId, "Scope")]);

    // ----- list -----

    /// <summary>Lists app registrations, sorted by name (ASCII case-insensitive, stable).</summary>
    public static async Task ListAsync(Options options, GraphClient graph, TextWriter stdout, TextWriter stderr)
    {
        (string tenantId, string tenantName) = await graph.GetTenantAsync();
        int top = options.ListLimit;
        string query = $"applications?$select=id,appId,displayName&$top={Math.Min(top, 999)}";
        if (options["name"] is { } prefix)
        {
            query += "&$filter=" + Uri.EscapeDataString($"startswith(displayName,'{prefix.Trim().Replace("'", "''")}')");
        }
        PageResult page = await graph.GetPagesAsync(query, top);
        List<ListedApplication> applications = page.Items
            .Select(item => new ListedApplication(
                JsonUtil.Str(item, "displayName") ?? "",
                JsonUtil.Required(item, "appId"),
                JsonUtil.Required(item, "id")))
            .OrderBy(app => app.DisplayName, Comparer<string>.Create(TextUtil.AsciiFoldCompare))
            .ToList();

        if (options.Json)
        {
            stderr.WriteLine($"Tenant: {TextUtil.DebugQuote(tenantName)}\nTenant ID: {tenantId}");
            stdout.WriteLine(FormatListJson(applications));
            if (page.HasMore)
            {
                stderr.WriteLine($"Showing the first {top}; more exist. Use --top or --name.");
            }
            return;
        }

        stdout.WriteLine($"Tenant: {TextUtil.DebugQuote(tenantName)}\nTenant ID: {tenantId}\n");
        if (applications.Count == 0)
        {
            stdout.WriteLine(options["name"] is { } name
                ? $"No app registrations found with a name starting with '{name.Trim()}'."
                : "No app registrations found.");
            return;
        }
        int width = applications.Count.ToString(CultureInfo.InvariantCulture).Length;
        string pad = new(' ', width + 2);
        for (int i = 0; i < applications.Count; i++)
        {
            ListedApplication app = applications[i];
            stdout.WriteLine($"{(i + 1).ToString(CultureInfo.InvariantCulture).PadLeft(width)}. {TextUtil.DebugQuote(app.DisplayName)}\n{pad}Application (client) ID: {app.AppId}\n{pad}Object ID: {app.Id}");
        }
        stdout.WriteLine();
        stdout.WriteLine(page.HasMore
            ? $"Showing the first {applications.Count} app registrations; more exist. Use --top <n|all> or --name <text> to see others."
            : $"{applications.Count} app registration(s).");
    }

    private static string FormatListJson(IReadOnlyList<ListedApplication> applications)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            writer.WriteStartArray();
            foreach (ListedApplication app in applications)
            {
                writer.WriteStartObject();
                writer.WriteString("displayName", app.DisplayName);
                writer.WriteString("appId", app.AppId);
                writer.WriteString("id", app.Id);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    // ----- export -----

    /// <summary>Writes a Markdown snapshot of one or all registrations and prints its path.</summary>
    public static async Task ExportAsync(
        Options options,
        GraphClient graph,
        string directory,
        TextWriter stdout,
        string? stagingDirectory = null)
    {
        using FileStream staging = Reports.CreateStagingFile(stagingDirectory);
        int count = 0;
        string outputName = "all-registrations";
        using (TextWriter writer = Reports.CreateUtf8Writer(staging))
        {
            var markdown = new StringBuilder()
                .Append("# Application registration settings\n\n")
                .Append($"Exported at: {TextUtil.FormatTime(DateTimeOffset.UtcNow)}\n\n")
                .Append(MarkdownExport.Preamble);
            Reports.WritePlatformText(writer, markdown);
            markdown.Clear();

            async Task AppendRegistrationAsync(string id)
            {
                RegistrationSettings settings = await graph.GetRegistrationSettingsAsync(id)
                    ?? throw new AppException("Application registration was not found by object ID or client ID");
                if (options.All)
                {
                    if (count > 0)
                    {
                        markdown.Append("****\n\n");
                    }
                    markdown.Append($"## Registration {count + 1}\n\n");
                    MarkdownExport.AppendSections(markdown, "###", settings);
                }
                else
                {
                    outputName = JsonUtil.Str(settings.Application, "displayName") ?? "";
                    MarkdownExport.AppendSections(markdown, "##", settings);
                }
                count++;
                Reports.WritePlatformText(writer, markdown);
                markdown.Clear();
            }

            if (options.All)
            {
                await foreach (JsonNode? item in graph.GetItemsAsync("applications?$select=id&$top=999"))
                {
                    await AppendRegistrationAsync(JsonUtil.Required(item, "id"));
                }
                if (count == 0)
                {
                    markdown.Append("No application registrations found.\n");
                    Reports.WritePlatformText(writer, markdown);
                }
            }
            else
            {
                await AppendRegistrationAsync(options["appid"] ?? "");
            }
            writer.Flush();
        }

        // Every Graph read has succeeded; only now is the output file created.
        string path;
        try
        {
            path = Reports.WriteSettingsFromStream(directory, outputName, staging);
        }
        catch (AppException ex)
        {
            throw new AppException($"Could not write registration settings document: {ex.Message}");
        }
        stdout.WriteLine(path);
    }

    // ----- expose-api -----

    /// <summary>Adds an API scope to an existing application.</summary>
    public static Task ExposeApiAsync(Options options, GraphClient graph, TextWriter stdout) =>
        ExposeApiCoreAsync(options, graph, stdout, options["appid"]!, createMode: false);

    /// <summary>
    /// Adds a scope while preserving the existing api and optionalClaims settings, sets v2 access
    /// tokens, adds the auth_time claim, and sets api://{clientId} if there is no identifier URI.
    /// In create mode it also requests the new scope for the app itself.
    /// </summary>
    /// <returns>The new scope's ID.</returns>
    private static async Task<string> ExposeApiCoreAsync(
        Options options, GraphClient graph, TextWriter stdout, string reference, bool createMode)
    {
        JsonObject application = await graph.GetApplicationAsync(reference)
            ?? throw new AppException($"Application not found: {reference}");
        string objectId = JsonUtil.Required(application, "id");
        string clientId = JsonUtil.Required(application, "appId");
        string name = JsonUtil.Str(application, "displayName") ?? reference;
        ScopeSettings scope = ScopeSettings.Resolve(options, name, usage: false)
            ?? throw new AppException("Missing required option --scope-name.");

        JsonObject api = JsonUtil.TakeObject(application, "api", "Graph returned an invalid application API settings object.");
        JsonArray scopes = JsonUtil.TakeArray(api, "oauth2PermissionScopes", "Graph returned invalid oauth2PermissionScopes.");
        if (scopes.Any(existing => string.Equals(JsonUtil.Str(existing, "value"), scope.Name, StringComparison.OrdinalIgnoreCase)))
        {
            throw new AppException($"'{name}' already has a scope named '{scope.Name}'. Nothing was changed.");
        }

        string existingUri = application["identifierUris"] is JsonArray uris
            ? uris.Select(uri => uri is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null)
                  .FirstOrDefault(uri => !string.IsNullOrEmpty(uri)) ?? ""
            : "";
        string identifier = existingUri.Length == 0 ? $"api://{clientId}" : existingUri;
        string fullName = $"{identifier.TrimEnd('/')}/{scope.Name}";
        string scopeId = Guid.NewGuid().ToString();

        JsonNode newScope = new JsonObject
        {
            ["id"] = scopeId,
            ["value"] = scope.Name,
            ["type"] = scope.UserConsent ? "User" : "Admin",
            ["isEnabled"] = scope.Enabled,
            ["adminConsentDisplayName"] = scope.AdminDisplayName,
            ["adminConsentDescription"] = scope.AdminDescription,
        };
        if (scope.UserConsent)
        {
            newScope["userConsentDisplayName"] = scope.UserDisplayName;
            newScope["userConsentDescription"] = scope.UserDescription;
        }
        scopes.Add(newScope);
        api["oauth2PermissionScopes"] = scopes;
        api["requestedAccessTokenVersion"] = 2;

        JsonObject claims = JsonUtil.TakeObject(application, "optionalClaims", "Graph returned invalid optionalClaims.");
        JsonArray accessClaims = JsonUtil.TakeArray(claims, "accessToken", "Graph returned invalid access-token optional claims.");
        if (!accessClaims.Any(claim => JsonUtil.Str(claim, "name") == "auth_time"))
        {
            accessClaims.Add((JsonNode)new JsonObject { ["name"] = "auth_time" });
        }
        claims["accessToken"] = accessClaims;

        var patch = new JsonObject { ["api"] = api, ["optionalClaims"] = claims };
        if (createMode)
        {
            List<RequiredResource> access = [GraphUserRead(), new RequiredResource(clientId, [new ResourcePermission(scopeId, "Scope")])];
            patch["requiredResourceAccess"] = JsonSerializer.SerializeToNode(access, AppJsonContext.Default.ListRequiredResource);
        }
        if (existingUri.Length == 0)
        {
            patch["identifierUris"] = new JsonArray(JsonValue.Create(identifier));
        }
        await graph.PatchAsync($"applications/{GraphClient.Escape(objectId)}", patch);

        stdout.WriteLine($"AUTH_APP_ID={objectId}\nAUTH_CLIENT_ID={clientId}\nApplication ID URI: {identifier}\nScope (full name):  {fullName}\nScope ID: {scopeId}");
        return scopeId;
    }

    // ----- delete -----

    /// <summary>Deletes an application after the user types exactly "yes" followed by Enter.</summary>
    public static async Task DeleteAsync(Options options, GraphClient graph, TextReader stdin, TextWriter stderr)
    {
        string reference = options["appid"]!;
        JsonObject application = await graph.GetApplicationAsync(reference)
            ?? throw new AppException($"Application not found: {reference}");
        string objectId = JsonUtil.Required(application, "id");
        string clientId = JsonUtil.Required(application, "appId");
        string name = JsonUtil.Str(application, "displayName") ?? "(unnamed)";

        stderr.WriteLine($"Delete this app registration?\n  Name: {TextUtil.DebugQuote(name)}\n  Object ID: {TextUtil.DebugQuote(objectId)}\n  Application (client) ID: {TextUtil.DebugQuote(clientId)}\nDeletion can interrupt applications using this registration.");
        stderr.Write("Type 'yes' to delete; any other answer cancels: ");
        stderr.Flush();

        if (ReadTerminatedLine(stdin) != "yes")
        {
            stderr.WriteLine("Deletion cancelled. Nothing was deleted.");
            return;
        }
        await graph.DeleteAsync($"applications/{GraphClient.Escape(objectId)}");
        stderr.WriteLine($"Deleted application {TextUtil.DebugQuote(objectId)} (Application (client) ID: {TextUtil.DebugQuote(clientId)}).");
    }

    /// <summary>Reads one line that must end with a newline; returns null at end of input.</summary>
    private static string? ReadTerminatedLine(TextReader reader)
    {
        var line = new StringBuilder();
        int c;
        while ((c = reader.Read()) != -1)
        {
            if (c == '\n')
            {
                if (line.Length > 0 && line[^1] == '\r')
                {
                    line.Length--;
                }
                return line.ToString();
            }
            line.Append((char)c);
        }
        return null;
    }

    // ----- create -----

    /// <summary>
    /// Creates an SPA app registration with a service principal, and optionally an API scope and
    /// a client secret (stored in Key Vault or in the report). All validation and read-only checks
    /// happen before anything is created.
    /// </summary>
    public static async Task CreateAsync(
        Options options,
        GraphClient graph,
        TextWriter stdout,
        TextWriter stderr,
        string reportDirectory,
        bool stdoutIsRedirected = true,
        string? secureRecoveryDirectory = null,
        KeyVaultAccess? keyVault = null)
    {
        if (options["appid"] is { } reference && reference != "no-id")
        {
            stdout.WriteLine($"Checking if application {reference} exists");
            if (await graph.GetApplicationAsync(reference) is not null)
            {
                stdout.WriteLine("Application already exists, not creating new one.");
                return;
            }
            stdout.WriteLine("Application not found");
        }

        // Validate everything before any change is made.
        string name = options["name"] ?? "";
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new UsageException("--name is required when creating an application.");
        }
        string audience = ResolveAudience(options["audience"]);
        List<string> redirects = ResolveRedirects(options.Redirects);
        ScopeSettings? scope = ScopeSettings.Resolve(options, name, usage: true);
        SecretLifetime? lifetime = ResolveLifetime(options);
        VaultTarget? vault = ResolveVault(options);
        // The Key Vault token (az, about a second) is fetched now so it overlaps the Graph checks below,
        // and is awaited before anything is created so a sign-in problem changes nothing.
        KeyVaultAccess? vaultAccess = vault is null ? null : keyVault ?? new KeyVaultAccess(AzureCli.CreateCredential());
        Task<AccessToken>? vaultTokenTask = vaultAccess is null ? null : AzureCli.GetTokenAsync(vaultAccess.Credential, AzureCli.VaultScope);

        string filter = Uri.EscapeDataString($"displayName eq '{name.Replace("'", "''")}'");
        PageResult duplicates = await graph.GetPagesAsync($"applications?$filter={filter}&$select=id&$top=1", limit: 1);
        if (duplicates.Items.Count > 0)
        {
            throw new UsageException($"An app registration named {TextUtil.DebugQuote(name)} already exists in this tenant. Choose a different --name, or use --appid to reference an existing registration.");
        }
        (string tenantId, _) = await graph.GetTenantAsync();
        AccessToken? vaultToken = vaultTokenTask is null ? null : await vaultTokenTask;
        if (redirects.Count == 0)
        {
            stderr.WriteLine("Warning: no --redirect-urls given. The app cannot sign anyone in until a SPA redirect URI is added (Entra admin center > App registrations > Authentication).");
        }

        // Application.
        stdout.WriteLine($"Creating application registration '{name}'");
        bool personalAccounts = audience is "AzureADandPersonalMicrosoftAccount" or "PersonalMicrosoftAccount";
        var createRequest = new ApplicationCreateRequest(
            name, audience, new SpaSettings(redirects), [GraphUserRead()],
            personalAccounts ? new ApiSettings(2) : null);
        CreatedObject created = await graph.PostAsync(
            "applications", createRequest, AppJsonContext.Default.ApplicationCreateRequest, AppJsonContext.Default.CreatedObject);
        string objectId = JsonUtil.Required(created.Id, "id");
        string clientId = JsonUtil.Required(created.AppId, "appId");
        stdout.WriteLine($"AUTH_APP_ID={objectId}\nAUTH_CLIENT_ID={clientId}");

        // Service principal.
        stdout.WriteLine("Creating service principal (enterprise application)");
        CreatedObject servicePrincipal;
        try
        {
            servicePrincipal = await graph.PostAsync(
                "servicePrincipals", new ServicePrincipalCreateRequest(clientId),
                AppJsonContext.Default.ServicePrincipalCreateRequest, AppJsonContext.Default.CreatedObject);
        }
        catch (AppException)
        {
            stderr.WriteLine($"The app registration was created without a service principal. Once the cause is fixed, create it with: az ad sp create --id {clientId}");
            throw;
        }
        string servicePrincipalId = JsonUtil.Required(servicePrincipal.Id, "id");
        stdout.WriteLine($"AUTH_SP_ID={servicePrincipalId}");

        // API scope.
        ScopeReport? scopeReport = null;
        if (scope is not null)
        {
            string scopeId = await ExposeApiCoreAsync(options, graph, stdout, objectId, createMode: true);
            string identifier = $"api://{clientId}";
            scopeReport = new ScopeReport(identifier, $"{identifier}/{scope.Name}", scopeId, scope);
        }
        else
        {
            stdout.WriteLine("Skipping API scope (pass --scope-name to expose an API)");
        }

        // Client secret.
        CreatedSecret? secret = null;
        string? vaultId = null;
        if (lifetime is not null)
        {
            string description = SecretDescription(name);
            var credential = new PasswordCredentialRequest(
                description, TextUtil.FormatTime(lifetime.End),
                lifetime.Start is { } start ? TextUtil.FormatTime(start) : null);
            // Read as untyped JSON so an odd keyId can never cause the one-time secret to be lost.
            JsonObject reply = await graph.PostForObjectAsync(
                $"applications/{GraphClient.Escape(objectId)}/addPassword",
                new AddPasswordRequest(credential), AppJsonContext.Default.AddPasswordRequest);
            string value = JsonUtil.Required(reply, "secretText");
            string? keyId = JsonUtil.Str(reply, "keyId");

            if (vault is not null && vaultAccess is not null && vaultToken is { } token)
            {
                var tags = new Dictionary<string, string>(StringComparer.Ordinal) { ["entra-client-id"] = clientId };
                if (keyId is not null)
                {
                    tags["entra-key-id"] = keyId;
                }
                try
                {
                    vaultId = await KeyVault.SetSecretAsync(
                        vault.Uri, new StaticTokenCredential(token), vault.Name, value, lifetime.End, lifetime.Start, tags, vaultAccess.Transport);
                }
                catch (AppException ex)
                {
                    // Key Vault failed: keep the secret recoverable in the report.
                    var recoverySecret = new ReportSecret(description, keyId, value, lifetime.Start, lifetime.End, vault.Name, vault.Uri, VaultId: null);
                    string recovery = BuildCreateReport(new CreateReport(
                        name, audience, tenantId, objectId, clientId, servicePrincipalId, redirects, scopeReport, recoverySecret));
                    WriteCreateReport(reportDirectory, name, recovery, stdout, stderr, stdoutIsRedirected, secureRecoveryDirectory);
                    throw new AppException($"{ex.Message}; the plaintext secret is retained in the report.");
                }
            }
            secret = new CreatedSecret(description, keyId, value, lifetime.Start, lifetime.End);
        }
        else
        {
            stdout.WriteLine("Skipping client secret (pass --create-secret to create one)");
        }

        // Report.
        ReportSecret? reportSecret = secret is null
            ? null
            : new ReportSecret(secret.Description, secret.KeyId, secret.Value, secret.Start, secret.End, vault?.Name, vault?.Uri, vaultId);
        string contents = BuildCreateReport(new CreateReport(
            name, audience, tenantId, objectId, clientId, servicePrincipalId, redirects, scopeReport, reportSecret));
        WriteCreateReport(reportDirectory, name, contents, stdout, stderr, stdoutIsRedirected, secureRecoveryDirectory);

        if (secret is not null && secret.KeyId is null)
        {
            throw new AppException(MissingKeyIdMessage(inKeyVault: vaultId is not null));
        }
    }

    /// <summary>Error for an addPassword reply without a keyId, saying where the secret can be recovered.</summary>
    internal static string MissingKeyIdMessage(bool inKeyVault) =>
        "Graph's addPassword response had a missing or invalid keyId; "
        + (inKeyVault ? "the secret remains in Key Vault (version ID in the report)." : "the plaintext secret is retained for recovery.");

    internal static string ResolveAudience(string? value)
    {
        string requested = string.IsNullOrWhiteSpace(value) ? "AzureADMyOrg" : value.Trim();
        return Audiences.FirstOrDefault(candidate => candidate.Equals(requested, StringComparison.OrdinalIgnoreCase))
            ?? throw new UsageException($"--audience must be one of {string.Join(", ", Audiences)}, got: {requested}");
    }

    /// <summary>Requires absolute http(s) URIs with a host; removes duplicates, keeping order.</summary>
    internal static List<string> ResolveRedirects(IEnumerable<string> values)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        List<string> redirects = [];
        foreach (string value in values)
        {
            foreach (string raw in value.Split(','))
            {
                string uri = raw.Trim();
                int separator = uri.IndexOf("://", StringComparison.Ordinal);
                string scheme = separator < 0 ? "" : uri[..separator];
                string authority = separator < 0 ? "" : uri[(separator + 3)..];
                bool valid = (scheme.Equals("http", StringComparison.OrdinalIgnoreCase) || scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
                    && authority.Length > 0
                    && !authority.StartsWith('/')
                    && !authority.StartsWith('\\')
                    && Uri.TryCreate(uri, UriKind.Absolute, out Uri? parsed)
                    && (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps)
                    && parsed.Host.Length > 0
                    && parsed.Port != 0;
                if (!valid)
                {
                    throw new UsageException($"--redirect-urls must contain absolute http(s) URIs, got: {uri}");
                }
                if (seen.Add(uri))
                {
                    redirects.Add(uri);
                }
            }
        }
        return redirects;
    }

    /// <summary>
    /// Works out the secret lifetime: a preset number of days (default 180), or "custom" with
    /// DD/MM/YYYY start and end dates (start today or later; end at 23:59:59 UTC).
    /// </summary>
    private static SecretLifetime? ResolveLifetime(Options options)
    {
        bool customFields = options.Has("secret-start") || options.Has("secret-end");
        if (!options.CreateSecret)
        {
            if (customFields || options.Has("secret-expiry"))
            {
                throw new UsageException("--secret-expiry, --secret-start and --secret-end require --create-secret.");
            }
            return null;
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        string mode = options["secret-expiry"]?.Trim() ?? (customFields ? "custom" : "180");
        if (mode.Equals("custom", StringComparison.OrdinalIgnoreCase))
        {
            string endText = options["secret-end"]
                ?? throw new UsageException("--secret-end (DD/MM/YYYY) is required for a custom secret lifetime.");
            DateOnly endDate = ParseDate(endText);
            DateOnly today = DateOnly.FromDateTime(now.UtcDateTime);
            DateOnly startDate = options["secret-start"] is { } startText ? ParseDate(startText) : today;
            if (startDate < today)
            {
                throw new UsageException($"--secret-start cannot be in the past (today is {today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}).");
            }
            if (endDate <= startDate)
            {
                throw new UsageException("--secret-end must be after --secret-start.");
            }
            var start = new DateTimeOffset(startDate.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            var end = new DateTimeOffset(endDate.ToDateTime(new TimeOnly(23, 59, 59)), TimeSpan.Zero);
            return new SecretLifetime(startDate > today ? start : null, end);
        }

        if (!int.TryParse(mode, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int days) || !ExpiryDays.Contains(days))
        {
            throw new UsageException($"--secret-expiry must be one of 90, 180, 365, 545, 730 or custom, got: {mode}");
        }
        if (customFields)
        {
            throw new UsageException("--secret-start and --secret-end can only be used with --secret-expiry custom.");
        }
        return new SecretLifetime(null, now.AddDays(days));
    }

    private static DateOnly ParseDate(string value) =>
        DateOnly.TryParseExact(value.Trim(), "dd/MM/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly date)
            ? date
            : throw new UsageException($"Secret date must be a real date in DD/MM/YYYY format, got: {value}");

    private static VaultTarget? ResolveVault(Options options)
    {
        string? uri = options["keyvault-uri"];
        string? name = options["keyvault-secret-name"];
        if (uri is null && name is null)
        {
            return null;
        }
        if (!options.CreateSecret)
        {
            throw new UsageException("--keyvault-uri and --keyvault-secret-name require --create-secret.");
        }
        if (uri is null || name is null)
        {
            throw new UsageException("--keyvault-uri and --keyvault-secret-name must be given together.");
        }
        string normalized = KeyVault.ParseVaultUri(uri);
        if (!KeyVault.ValidSecretName(name))
        {
            throw new UsageException("--keyvault-secret-name must be 1-127 letters, digits or hyphens.");
        }
        return new VaultTarget(normalized, name);
    }

    /// <summary>"{name} secret", cut to Graph's 128 UTF-16 unit limit without splitting a character.</summary>
    internal static string SecretDescription(string name)
    {
        var description = new StringBuilder();
        int units = 0;
        foreach (Rune rune in $"{name} secret".EnumerateRunes())
        {
            units += rune.Utf16SequenceLength;
            if (units > 128)
            {
                break;
            }
            description.Append(rune.ToString());
        }
        return description.ToString();
    }

    internal static string BuildCreateReport(CreateReport report)
    {
        var output = new StringBuilder()
            .Append($"Application name:        {report.Name}\n")
            .Append($"Application (client) ID: {report.ClientId}\n")
            .Append($"Object ID:               {report.ObjectId}\n")
            .Append($"Service principal ID:    {report.ServicePrincipalId}\n")
            .Append($"Directory (tenant) ID:   {report.TenantId}\n")
            .Append($"Supported account types: {report.Audience}\n");

        if (report.Scope is { } scope)
        {
            ScopeSettings s = scope.Settings;
            output.Append($"Application ID URI:      {scope.Identifier}\n")
                .Append($"Scope (full name):       {scope.FullName}\n")
                .Append($"Scope ID:                {scope.Id}\n")
                .Append($"Scope display name:      {s.AdminDisplayName}\n")
                .Append($"Scope description:       {s.AdminDescription}\n")
                .Append($"Scope consent:           {(s.UserConsent ? "Admins and users" : "Admins only")}\n")
                .Append($"Scope state:             {(s.Enabled ? "Enabled" : "Disabled")}\n");
            if (s.UserConsent)
            {
                output.Append($"Scope user display name: {s.UserDisplayName}\n")
                    .Append($"Scope user description:  {s.UserDescription}\n");
            }
        }

        if (report.Secret is { } secret)
        {
            string start = secret.Start is { } startTime ? TextUtil.FormatTime(startTime) : "now";
            string displayValue = secret.VaultId is { } id ? $"(stored in Key Vault: {id})" : secret.Value;
            output.Append($"Secret description:      {secret.Description}\n")
                .Append($"Secret ID:               {secret.KeyId ?? "(not returned by Graph)"}\n")
                .Append($"Secret value:            {displayValue}\n")
                .Append($"Secret starts:           {start}\n")
                .Append($"Secret expires:          {TextUtil.FormatTime(secret.End)}\n");
            if (secret.VaultName is { } vaultName && secret.VaultUri is { } vaultUri)
            {
                output.Append($"Key Vault secret:        {vaultName} in {vaultUri}\n")
                    .Append($"Key Vault secret ID:     {secret.VaultId ?? "(not stored)"}\n");
            }
        }

        string permissions = report.Scope is { } permissionScope
            ? $"Microsoft Graph User.Read (delegated)\n{ReportIndent}{permissionScope.FullName} (delegated)"
            : "Microsoft Graph User.Read (delegated)";
        output.Append($"API permissions:         {permissions}\n")
            .Append($"Redirect URIs (SPA):     {string.Join("\n" + ReportIndent, report.Redirects)}\n");
        return output.ToString();
    }

    /// <summary>Writes the report; redirected output uses a private recovery file instead of printing secrets.</summary>
    private static void WriteCreateReport(
        string directory,
        string name,
        string contents,
        TextWriter stdout,
        TextWriter stderr,
        bool stdoutIsRedirected,
        string? secureRecoveryDirectory)
    {
        contents = TextUtil.PlatformNewlines(contents);
        try
        {
            string path = Reports.WriteReport(directory, name, contents);
            stdout.WriteLine($"Wrote details to {path}");
        }
        catch (AppException ex)
        {
            if (!stdoutIsRedirected)
            {
                stderr.WriteLine($"Could not write the output file: {ex.Message}\nPrinting the values here instead so they are not lost:");
                stdout.WriteLine(contents);
            }
            else
            {
                try
                {
                    string recoveryDirectory = Reports.EnsurePrivateDirectory(secureRecoveryDirectory ?? Reports.DefaultRecoveryDirectory());
                    string recoveryPath = Reports.WriteReport(recoveryDirectory, $"{name}-recovery", contents);
                    stderr.WriteLine($"Could not write the output file: {ex.Message}\nSensitive report saved to {recoveryPath}.");
                }
                catch (Exception recoveryException) when (recoveryException is AppException or IOException or UnauthorizedAccessException)
                {
                    stderr.WriteLine("Could not write the output file or create a private recovery report. Sensitive values were not printed because stdout is redirected.");
                }
            }
            throw;
        }
    }
}
