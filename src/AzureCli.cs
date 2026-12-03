using Azure.Core;
using Azure.Identity;

/// <summary>
/// Access tokens from an existing Azure CLI sign-in, through Azure.Identity's AzureCliCredential.
/// The credential runs `az account get-access-token` with a fixed working directory (never the
/// current folder) and a 10-second process timeout.
/// </summary>
static class AzureCli
{
    /// <summary>Scope for Microsoft Graph tokens.</summary>
    public const string GraphScope = "https://graph.microsoft.com/.default";

    /// <summary>Scope for Key Vault tokens.</summary>
    public const string VaultScope = "https://vault.azure.net/.default";

    private const string LoginHint = "Could not authenticate with Azure CLI. Run 'az login' and try again.";
    private static readonly TimeSpan AuthTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Creates the Azure CLI credential used for Graph and Key Vault.</summary>
    public static TokenCredential CreateCredential() =>
        new AzureCliCredential(new AzureCliCredentialOptions { ProcessTimeout = AuthTimeout });

    /// <summary>Gets a token for one scope.</summary>
    /// <exception cref="AppException">If az is missing, times out, or is not signed in. The message never includes az output.</exception>
    public static async Task<AccessToken> GetTokenAsync(TokenCredential credential, string scope)
    {
        try
        {
            return await credential.GetTokenAsync(new TokenRequestContext([scope]), CancellationToken.None);
        }
        catch (Exception ex) when (ex is CredentialUnavailableException or AuthenticationFailedException or OperationCanceledException)
        {
            throw new AppException(LoginHint);
        }
    }
}

/// <summary>A credential that hands out one token fetched earlier (so the fetch can overlap other work).</summary>
/// <param name="token">The token.</param>
sealed class StaticTokenCredential(AccessToken token) : TokenCredential
{
    /// <inheritdoc />
    public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) => token;

    /// <inheritdoc />
    public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) => new(token);
}
