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
                    string normalized = NormalizeKey(key);
                    JsonNode? child = obj[key];
                    bool remove = SensitiveKeys.Contains(normalized)
                        || (normalized is "accesstoken" or "idtoken" && IsString(child))
                        || (key.StartsWith("@odata.", StringComparison.Ordinal) && key != "@odata.type")
                        || (normalized == "key" && !obj.ContainsKey("value"));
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

    private static string NormalizeKey(string key)
    {
        var output = new StringBuilder(key.Length);
        foreach (char c in key)
        {
            if (c is '_' or '-')
            {
                continue;
            }
            output.Append(c is >= 'A' and <= 'Z' ? (char)(c + 32) : c);
        }
        return output.ToString();
    }

    private static bool TryScrubEmbeddedJson(JsonNode? node, out string? result)
    {
        result = null;
        if (node is not JsonValue value || value.GetValueKind() != JsonValueKind.String)
        {
            return false;
        }
        string trimmed = value.GetValue<string>().Trim();
        if (!trimmed.StartsWith('{') && !trimmed.StartsWith('['))
        {
            return false;
        }
        JsonNode? nested;
        try
        {
            nested = JsonNode.Parse(trimmed);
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
