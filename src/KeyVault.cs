using System.Text;
using Azure;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Identity;
using Azure.Security.KeyVault.Secrets;

/// <summary>Key Vault secret storage through the Azure SDK (Azure.Security.KeyVault.Secrets).</summary>
static class KeyVault
{
    private const string VaultSuffix = ".vault.azure.net";

    /// <summary>
    /// Accepts only https://&lt;vault-name&gt;.vault.azure.net (optional trailing slash): no port,
    /// user info, path, query or fragment.
    /// </summary>
    /// <returns>The normalized vault origin, lower case and without a trailing slash.</returns>
    /// <exception cref="UsageException">If the URI is not a plain public vault origin.</exception>
    public static string ParseVaultUri(string raw)
    {
        var error = new UsageException($"--keyvault-uri must look like https://<vault-name>.vault.azure.net, got: {raw}");
        if (!raw.StartsWith("https://", StringComparison.Ordinal))
        {
            throw error;
        }
        string rest = raw["https://".Length..];
        int end = rest.IndexOfAny(['/', '?', '#']);
        string authority = end < 0 ? rest : rest[..end];
        if (authority.Length == 0 || !Ascii.IsValid(authority) || authority.Contains(':') || authority.Contains('@'))
        {
            throw error;
        }
        if (!Uri.TryCreate(raw, UriKind.Absolute, out Uri? uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || uri.UserInfo.Length > 0
            || uri.AbsolutePath is not ("" or "/")
            || uri.Query.Length > 0
            || uri.Fragment.Length > 0)
        {
            throw error;
        }
        string host = uri.Host.ToLowerInvariant();
        if (!host.EndsWith(VaultSuffix, StringComparison.Ordinal) || !ValidVaultName(host[..^VaultSuffix.Length]))
        {
            throw error;
        }
        return $"https://{host}";
    }

    /// <summary>Whether a Key Vault secret name is 1-127 ASCII letters, digits or hyphens.</summary>
    public static bool ValidSecretName(string name) =>
        name.Length is >= 1 and <= 127 && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

    private static bool ValidVaultName(string name) =>
        name.Length is >= 3 and <= 24
        && char.IsAsciiLetter(name[0])
        && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

    /// <summary>
    /// Stores a secret with the SDK, configured to keep this tool's rules: no retries, no
    /// redirects (Azure.Core does not follow them by default), a 10-second network timeout, no
    /// logging or telemetry. Key Vault's challenge-based authentication sends one unauthenticated
    /// probe before the authenticated PUT; that is part of the protocol, not a retry.
    /// </summary>
    /// <param name="transport">Test hook; null uses the SDK's default HTTP transport.</param>
    /// <returns>The secret version ID.</returns>
    /// <exception cref="AppException">On failure. The message never contains the secret value or a response body.</exception>
    public static async Task<string> SetSecretAsync(
        string vaultUri, TokenCredential credential, string name, string value,
        DateTimeOffset expires, DateTimeOffset? notBefore, Dictionary<string, string> tags,
        HttpPipelineTransport? transport = null)
    {
        var options = new SecretClientOptions();
        options.Retry.MaxRetries = 0;
        options.Retry.NetworkTimeout = Http.Timeout;
        options.Diagnostics.IsLoggingEnabled = false;
        options.Diagnostics.IsDistributedTracingEnabled = false;
        options.Diagnostics.IsTelemetryEnabled = false;
        if (transport is not null)
        {
            options.Transport = transport;
        }
        var client = new SecretClient(new Uri(vaultUri), credential, options);

        var secret = new KeyVaultSecret(name, value);
        secret.Properties.ExpiresOn = expires;
        secret.Properties.NotBefore = notBefore;
        foreach ((string key, string tag) in tags)
        {
            secret.Properties.Tags[key] = tag;
        }

        // Two round trips at most (challenge probe + PUT), each bounded by the network timeout.
        using var deadline = new CancellationTokenSource(Http.Timeout * 2);
        Response<KeyVaultSecret> response;
        try
        {
            response = await client.SetSecretAsync(secret, deadline.Token);
        }
        catch (RequestFailedException ex) when (ex.Status != 0)
        {
            // RequestFailedException.Message can include the response body; report only the status.
            throw new AppException($"Could not store secret '{name}' in Key Vault (HTTP {ex.Status}).");
        }
        catch (Exception ex) when (ex is RequestFailedException or OperationCanceledException or HttpRequestException)
        {
            throw new AppException($"Could not store secret '{name}' in Key Vault (transport failure).");
        }
        catch (Exception ex) when (ex is CredentialUnavailableException or AuthenticationFailedException)
        {
            throw new AppException($"Could not store secret '{name}' in Key Vault (authentication failed).");
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException or System.Text.Json.JsonException)
        {
            throw new AppException("Key Vault returned an invalid secret response.");
        }

        return response.Value.Id?.ToString() is { Length: > 0 } id
            ? id
            : throw new AppException("Key Vault response is missing the secret version ID.");
    }
}
