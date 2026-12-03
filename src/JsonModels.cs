using System.Text.Json.Serialization;

/// <summary>az account get-access-token output.</summary>
sealed record TokenResponse(string? AccessToken);

/// <summary>GET /organization response.</summary>
sealed record OrganizationList(List<Organization>? Value);

/// <summary>A tenant organization.</summary>
sealed record Organization(string? Id, string? DisplayName);

/// <summary>POST /applications body.</summary>
sealed record ApplicationCreateRequest(
    string DisplayName, string SignInAudience, SpaSettings Spa,
    List<RequiredResource> RequiredResourceAccess, ApiSettings? Api);

/// <summary>Single-page app platform settings.</summary>
sealed record SpaSettings(List<string> RedirectUris);

/// <summary>Application API settings set at creation.</summary>
sealed record ApiSettings(int RequestedAccessTokenVersion);

/// <summary>Permissions requested from one resource application.</summary>
sealed record RequiredResource(string ResourceAppId, List<ResourcePermission> ResourceAccess);

/// <summary>One requested permission.</summary>
sealed record ResourcePermission(string Id, string Type);

/// <summary>IDs returned when an application or service principal is created.</summary>
sealed record CreatedObject(string? Id, string? AppId);

/// <summary>POST /servicePrincipals body.</summary>
sealed record ServicePrincipalCreateRequest(string AppId);

/// <summary>POST /applications/{id}/addPassword body.</summary>
sealed record AddPasswordRequest(PasswordCredentialRequest PasswordCredential);

/// <summary>Requested password credential.</summary>
sealed record PasswordCredentialRequest(string DisplayName, string EndDateTime, string? StartDateTime);

/// <summary>PUT /secrets/{name} body.</summary>
sealed record SetSecretRequest(string Value, SecretAttributes Attributes, Dictionary<string, string> Tags);

/// <summary>Key Vault secret attributes (Unix seconds).</summary>
sealed record SecretAttributes(long Exp, long? Nbf);

/// <summary>PUT /secrets/{name} response.</summary>
sealed record VaultSecretResult(string? Id);

/// <summary>Source-generated serializers for every model above.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(TokenResponse))]
[JsonSerializable(typeof(OrganizationList))]
[JsonSerializable(typeof(ApplicationCreateRequest))]
[JsonSerializable(typeof(CreatedObject))]
[JsonSerializable(typeof(ServicePrincipalCreateRequest))]
[JsonSerializable(typeof(AddPasswordRequest))]
[JsonSerializable(typeof(List<RequiredResource>))]
[JsonSerializable(typeof(SetSecretRequest))]
[JsonSerializable(typeof(VaultSecretResult))]
internal sealed partial class AppJsonContext : JsonSerializerContext
{
}
