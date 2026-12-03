using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

/// <summary>Key Vault secret storage.</summary>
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

    /// <summary>Stores a secret in one request (no retries, no redirects).</summary>
    /// <returns>The secret version ID.</returns>
    /// <exception cref="AppException">On failure. The message never contains the secret value.</exception>
    public static async Task<string> SetSecretAsync(
        string vaultUri, string token, string name, string value,
        DateTimeOffset expires, DateTimeOffset? notBefore, Dictionary<string, string> tags)
    {
        using HttpClient http = Http.CreateClient();
        var body = new SetSecretRequest(
            value,
            new SecretAttributes(expires.ToUnixTimeSeconds(), notBefore?.ToUnixTimeSeconds()),
            tags);
        using var request = new HttpRequestMessage(HttpMethod.Put, $"{vaultUri}/secrets/{name}?api-version=7.4")
        {
            Content = Http.JsonBody(JsonSerializer.Serialize(body, AppJsonContext.Default.SetSecretRequest)),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw new AppException($"Could not store secret '{name}' in Key Vault (transport failure).");
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                throw new AppException($"Could not store secret '{name}' in Key Vault (HTTP {(int)response.StatusCode}).");
            }
            VaultSecretResult? result;
            try
            {
                result = JsonSerializer.Deserialize(await response.Content.ReadAsStringAsync(), AppJsonContext.Default.VaultSecretResult);
            }
            catch (JsonException)
            {
                throw new AppException("Key Vault returned an invalid secret response.");
            }
            return result?.Id is { Length: > 0 } id
                ? id
                : throw new AppException("Key Vault response is missing the secret version ID.");
        }
    }
}
