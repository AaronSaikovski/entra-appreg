using System.Buffers;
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

    private static readonly SearchValues<char> Special = SearchValues.Create("&<>\"'\\`*_[]#|~\n\r\u2028\u2029");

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
            if (IsEmpty(value))
            {
                continue;
            }
            output.Append($"{heading} {title}\n\n");
            RenderValue(output, value!, 0);
            output.Append('\n');
        }
    }

    /// <summary>
    /// Whether a value has nothing to show: null, a blank string, or an array/object whose values
    /// are all empty (recursively). False and zero are not empty.
    /// </summary>
    public static bool IsEmpty(JsonNode? node) => node switch
    {
        null => true,
        JsonObject obj => obj.All(property => IsEmpty(property.Value)),
        JsonArray array => array.All(IsEmpty),
        JsonValue value when value.GetValueKind() == JsonValueKind.String => string.IsNullOrWhiteSpace(value.GetValue<string>()),
        _ => false,
    };

    /// <summary>
    /// Renders a value as nested Markdown bullets with keys sorted ordinally, skipping empty values
    /// in place (no pruned copy is built). Numbers keep their exact original text.
    /// </summary>
    public static void RenderValue(StringBuilder output, JsonNode node, int indent)
    {
        switch (node)
        {
            case JsonObject obj:
                output.Append('\n');
                foreach (string key in obj.Where(property => !IsEmpty(property.Value)).Select(property => property.Key).Order(StringComparer.Ordinal))
                {
                    output.Append(' ', indent).Append("- **");
                    AppendEscaped(output, key);
                    output.Append("**: ");
                    RenderValue(output, obj[key]!, indent + 2);
                }
                break;
            case JsonArray array:
                output.Append('\n');
                int item = 0;
                foreach (JsonNode? child in array)
                {
                    if (IsEmpty(child))
                    {
                        continue;
                    }
                    output.Append(' ', indent).Append("- **Item ").Append(++item).Append("**: ");
                    RenderValue(output, child!, indent + 2);
                }
                break;
            case JsonValue value when value.GetValueKind() == JsonValueKind.String:
                AppendEscaped(output, value.GetValue<string>());
                output.Append('\n');
                break;
            default:
                output.Append(node.ToJsonString()).Append('\n');
                break;
        }
    }

    /// <summary>Appends escaped text, copying runs of ordinary characters in one call.</summary>
    private static void AppendEscaped(StringBuilder output, string value)
    {
        ReadOnlySpan<char> remaining = value;
        while (true)
        {
            int index = remaining.IndexOfAny(Special);
            if (index < 0)
            {
                output.Append(remaining);
                return;
            }
            output.Append(remaining[..index]);
            char c = remaining[index];
            switch (c)
            {
                case '&': output.Append("&amp;"); break;
                case '<': output.Append("&lt;"); break;
                case '>': output.Append("&gt;"); break;
                case '"': output.Append("&#34;"); break;
                case '\'': output.Append("&#39;"); break;
                case '\n' or '\r' or '\u2028' or '\u2029': output.Append("<br>"); break;
                default: output.Append("&#").Append((int)c).Append(';'); break;
            }
            remaining = remaining[(index + 1)..];
        }
    }
}
