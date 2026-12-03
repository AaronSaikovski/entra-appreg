using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

/// <summary>Removes secrets, key material and tokens from Graph JSON before it is written anywhere.</summary>
static class Redaction
{
    private static readonly HashSet<string> SensitiveKeys = new(StringComparer.Ordinal)
    {
        "passwordcredentials", "secrettext", "secret", "secrets", "clientsecret", "clientsecrets",
        "password", "passwords", "privatekey", "publickey", "keymaterial", "certificate",
        "certificatedata", "pem", "pfx", "refreshtoken", "authorization",
    };
    private static readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> SensitiveLookup =
        SensitiveKeys.GetAlternateLookup<ReadOnlySpan<char>>();

    /// <summary>
    /// Recursively removes credential properties (compared case-insensitively, ignoring '_' and '-'),
    /// string-valued accessToken/idToken, non-type @odata annotations, and "key" unless it is a
    /// key/value pair. JSON embedded in strings is parsed and scrubbed too.
    /// </summary>
    public static void ScrubCredentials(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (string key in obj.Select(property => property.Key).ToList())
                {
                    JsonNode? child = obj[key];
                    bool remove = IsSensitive(key, child, obj);
                    if (remove)
                    {
                        obj.Remove(key);
                    }
                    else if (TryScrubEmbeddedJson(child, out string? replaced))
                    {
                        obj[key] = replaced;
                    }
                    else
                    {
                        ScrubCredentials(child);
                    }
                }
                break;
            case JsonArray array:
                for (int i = 0; i < array.Count; i++)
                {
                    if (TryScrubEmbeddedJson(array[i], out string? replaced))
                    {
                        array[i] = replaced;
                    }
                    else
                    {
                        ScrubCredentials(array[i]);
                    }
                }
                break;
        }
    }

    /// <summary>
    /// Scrubs app management policies but keeps restrictions.passwordCredentials (the policy's
    /// lifetime rules), with any injected credential material inside it removed.
    /// </summary>
    public static void ScrubAppManagementPolicies(JsonNode? value)
    {
        if (value is not JsonArray policies)
        {
            ScrubCredentials(value);
            return;
        }
        foreach (JsonNode? policy in policies)
        {
            bool found = false;
            JsonNode? preserved = null;
            if (policy is JsonObject policyObject && policyObject["restrictions"] is JsonObject restrictions
                && restrictions.TryGetPropertyValue("passwordCredentials", out preserved))
            {
                found = true;
                restrictions.Remove("passwordCredentials");
            }
            ScrubCredentials(policy);
            if (found)
            {
                ScrubCredentials(preserved);
                if (policy is JsonObject scrubbed && scrubbed["restrictions"] is JsonObject after)
                {
                    after["passwordCredentials"] = preserved;
                }
            }
        }
    }

    private static bool IsString(JsonNode? node) => node is JsonValue value && value.GetValueKind() == JsonValueKind.String;

    /// <summary>Classifies a key without allocating: normalizes into a stack buffer and looks it up by span.</summary>
    private static bool IsSensitive(string key, JsonNode? child, JsonObject parent)
    {
        if (key.StartsWith("@odata.", StringComparison.Ordinal))
        {
            return key != "@odata.type";
        }
        Span<char> buffer = key.Length <= 128 ? stackalloc char[key.Length] : new char[key.Length];
        int length = 0;
        foreach (char c in key)
        {
            if (c is '_' or '-')
            {
                continue;
            }
            buffer[length++] = c is >= 'A' and <= 'Z' ? (char)(c + 32) : c;
        }
        ReadOnlySpan<char> normalized = buffer[..length];
        return SensitiveLookup.Contains(normalized)
            || (normalized is "accesstoken" or "idtoken" && IsString(child))
            || (normalized is "key" && !parent.ContainsKey("value"));
    }

    private static bool TryScrubEmbeddedJson(JsonNode? node, out string? result)
    {
        result = null;
        if (node is not JsonValue value || value.GetValueKind() != JsonValueKind.String)
        {
            return false;
        }
        string text = value.GetValue<string>();
        ReadOnlySpan<char> trimmed = text.AsSpan().Trim();
        if (trimmed.Length == 0 || (trimmed[0] != '{' && trimmed[0] != '['))
        {
            return false;
        }
        JsonNode? nested;
        try
        {
            nested = JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            return false;
        }
        ScrubCredentials(nested);
        result = nested?.ToJsonString() ?? "null";
        return true;
    }
}
