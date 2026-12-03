using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

/// <summary>Markdown rendering for exports.</summary>
static class MarkdownExport
{
    /// <summary>Explanation written at the top of every export.</summary>
    public const string Preamble =
        "Source: Microsoft Graph v1.0 application registration. Read-only snapshot; not a restore manifest.\n\n" +
        "Includes populated application properties and application-owned settings relationships. Nulls, blank strings, empty collections and sections with no remaining values are omitted recursively. False, zero and populated unknown properties are preserved.\n\n" +
        "Credential exclusions: passwordCredentials, secret values, private/public key material and certificate bytes are omitted recursively. Management-policy password restriction settings are retained, with injected credential material removed. Certificate metadata and federated identity configuration are retained. Logo presence and URL are recorded from info.logoUrl; image bytes and byte length are not fetched.\n\n" +
        "Limits: owners and createdOnBehalfOf may expose only IDs/types under Graph's limited-information permissions. Enterprise application/service principal settings, consent grants, assignments, provisioning/synchronization state, and inherited tenant-wide policies are not included. Reads are sequential, not an atomic point-in-time transaction.\n\n";

    /// <summary>Appends each populated section of a registration.</summary>
    public static void AppendSections(StringBuilder output, string heading, RegistrationSettings settings)
    {
        JsonObject r = settings.Relationships;
        (string Title, JsonNode? Value)[] sections =
        [
            ("Application properties", settings.Application),
            ("Owners", r["owners"]),
            ("Federated identity credentials", r["federatedIdentityCredentials"]),
            ("Extension properties", r["extensionProperties"]),
            ("Assigned app management policies", r["appManagementPolicies"]),
            ("Assigned token issuance policies", r["tokenIssuancePolicies"]),
            ("Assigned token lifetime policies", r["tokenLifetimePolicies"]),
            ("Created on behalf of", r["createdOnBehalfOf"]),
            ("Logo metadata", r["logo"]),
        ];
        foreach ((string title, JsonNode? value) in sections)
        {
            if (Prune(value) is not { } pruned)
            {
                continue;
            }
            output.Append($"{heading} {title}\n\n");
            RenderValue(output, pruned, 0);
            output.Append('\n');
        }
    }

    /// <summary>
    /// Returns a copy without nulls, blank strings, or empty arrays and objects (recursively).
    /// False, zero and other values are kept; numbers keep their exact original text.
    /// </summary>
    public static JsonNode? Prune(JsonNode? node)
    {
        switch (node)
        {
            case null:
                return null;
            case JsonObject obj:
                var prunedObject = new JsonObject();
                foreach ((string key, JsonNode? child) in obj)
                {
                    if (Prune(child) is { } kept)
                    {
                        prunedObject[key] = kept;
                    }
                }
                return prunedObject.Count == 0 ? null : prunedObject;
            case JsonArray array:
                var prunedArray = new JsonArray();
                foreach (JsonNode? child in array)
                {
                    if (Prune(child) is { } kept)
                    {
                        prunedArray.Add(kept);
                    }
                }
                return prunedArray.Count == 0 ? null : prunedArray;
            case JsonValue value when value.GetValueKind() == JsonValueKind.String
                                      && string.IsNullOrWhiteSpace(value.GetValue<string>()):
                return null;
            default:
                return node.DeepClone();
        }
    }

    /// <summary>Renders a value as nested Markdown bullets with keys sorted ordinally.</summary>
    public static void RenderValue(StringBuilder output, JsonNode node, int indent)
    {
        switch (node)
        {
            case JsonObject obj:
                output.Append('\n');
                foreach (string key in obj.Select(property => property.Key).Order(StringComparer.Ordinal))
                {
                    output.Append(' ', indent).Append("- **").Append(EscapeText(key)).Append("**: ");
                    RenderValue(output, obj[key]!, indent + 2);
                }
                break;
            case JsonArray array:
                output.Append('\n');
                for (int i = 0; i < array.Count; i++)
                {
                    output.Append(' ', indent).Append($"- **Item {i + 1}**: ");
                    RenderValue(output, array[i]!, indent + 2);
                }
                break;
            case JsonValue value when value.GetValueKind() == JsonValueKind.String:
                output.Append(EscapeText(value.GetValue<string>())).Append('\n');
                break;
            default:
                output.Append(node.ToJsonString()).Append('\n');
                break;
        }
    }

    /// <summary>Escapes HTML and Markdown syntax so Graph values cannot inject formatting or links.</summary>
    public static string EscapeText(string value)
    {
        var output = new StringBuilder(value.Length);
        foreach (char c in value)
        {
            switch (c)
            {
                case '&': output.Append("&amp;"); break;
                case '<': output.Append("&lt;"); break;
                case '>': output.Append("&gt;"); break;
                case '"': output.Append("&#34;"); break;
                case '\'': output.Append("&#39;"); break;
                case '\\' or '`' or '*' or '_' or '[' or ']' or '#' or '|' or '~':
                    output.Append("&#").Append((int)c).Append(';');
                    break;
                case '\n' or '\r' or '\u2028' or '\u2029':
                    output.Append("<br>");
                    break;
                default:
                    output.Append(c);
                    break;
            }
        }
        return output.ToString();
    }
}
