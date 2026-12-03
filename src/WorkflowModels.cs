using Azure.Core;
using Azure.Core.Pipeline;

/// <summary>Resolved settings for a new API scope.</summary>
sealed record ScopeSettings(
    string Name, bool UserConsent, bool Enabled,
    string AdminDisplayName, string AdminDescription,
    string UserDisplayName, string UserDescription)
{
    private static readonly string[] DetailOptions =
    [
        "scope-display-name", "scope-description", "scope-consent",
        "scope-user-display-name", "scope-user-description", "scope-state",
    ];

    /// <summary>Validates the --scope-* options and fills in defaults from the app name.</summary>
    /// <param name="options">Options.</param>
    /// <param name="appName">Application display name, used in default descriptions.</param>
    /// <param name="usage">Throw <see cref="UsageException"/> (exit 2) rather than <see cref="AppException"/>.</param>
    /// <returns>The settings, or null if --scope-name was not given.</returns>
    public static ScopeSettings? Resolve(Options options, string appName, bool usage)
    {
        AppException Fail(string message) => usage ? new UsageException(message) : new AppException(message);
        static bool Is(string value, string expected) => value.Equals(expected, StringComparison.OrdinalIgnoreCase);

        if (!options.Has("scope-name"))
        {
            if (DetailOptions.Any(options.Has))
            {
                throw Fail("--scope-* options require --scope-name.");
            }
            return null;
        }

        string name = options["scope-name"]!.Trim();
        if (name.Length is 0 or > 120 || name.StartsWith('.')
            || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-'))
        {
            throw Fail($"--scope-name must be 1-120 characters using only letters, digits, '.', '_' and '-', and cannot start with '.', got: {name}");
        }

        bool userConsent = options["scope-consent"]?.Trim() switch
        {
            null => false,
            string v when Is(v, "admin") || Is(v, "admins") => false,
            string v when Is(v, "user") || Is(v, "users") => true,
            string v => throw Fail($"--scope-consent must be 'admins' or 'users', got: {v}"),
        };
        bool enabled = options["scope-state"]?.Trim() switch
        {
            null => true,
            string v when Is(v, "enabled") => true,
            string v when Is(v, "disabled") => false,
            string v => throw Fail($"--scope-state must be 'enabled' or 'disabled', got: {v}"),
        };
        foreach (string field in (string[])["scope-display-name", "scope-description", "scope-user-display-name", "scope-user-description"])
        {
            if (options[field] is { } text && string.IsNullOrWhiteSpace(text))
            {
                throw Fail("The --scope-*display-name and --scope-*description options cannot be blank.");
            }
        }
        if (!userConsent && (options.Has("scope-user-display-name") || options.Has("scope-user-description")))
        {
            throw Fail("--scope-user-display-name and --scope-user-description require --scope-consent users.");
        }

        return new ScopeSettings(
            name, userConsent, enabled,
            options["scope-display-name"]?.Trim() ?? $"Access {appName}",
            options["scope-description"]?.Trim() ?? $"Allow the application to access {appName} on behalf of the signed-in user.",
            options["scope-user-display-name"]?.Trim() ?? $"Access {appName}",
            options["scope-user-description"]?.Trim() ?? $"Allow the application to access {appName} on your behalf.");
    }
}

/// <summary>Secret lifetime. A null start means "now".</summary>
sealed record SecretLifetime(DateTimeOffset? Start, DateTimeOffset End);

/// <summary>Where to store the secret in Key Vault.</summary>
sealed record VaultTarget(string Uri, string Name);

/// <summary>How create reaches Key Vault: the credential, and an optional transport (a test hook).</summary>
sealed record KeyVaultAccess(TokenCredential Credential, HttpPipelineTransport? Transport = null);

/// <summary>A secret created by addPassword.</summary>
sealed record CreatedSecret(string Description, string? KeyId, string Value, DateTimeOffset? Start, DateTimeOffset End);

/// <summary>Secret details for the report.</summary>
sealed record ReportSecret(
    string Description, string? KeyId, string Value, DateTimeOffset? Start, DateTimeOffset End,
    string? VaultName, string? VaultUri, string? VaultId);

/// <summary>Scope details for the report.</summary>
sealed record ScopeReport(string Identifier, string FullName, string Id, ScopeSettings Settings);

/// <summary>Everything written to the create report.</summary>
sealed record CreateReport(
    string Name, string Audience, string TenantId, string ObjectId, string ClientId,
    string ServicePrincipalId, IReadOnlyList<string> Redirects, ScopeReport? Scope, ReportSecret? Secret);

/// <summary>A listed application.</summary>
sealed record ListedApplication(string DisplayName, string AppId, string Id);
