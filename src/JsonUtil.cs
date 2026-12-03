using System.Text.Json;
using System.Text.Json.Nodes;

/// <summary>Helpers for reading untyped Graph JSON.</summary>
static class JsonUtil
{
    /// <summary>Returns a string property, or null if missing or not a string.</summary>
    public static string? Str(JsonNode? node, string field) =>
        node is JsonObject obj && obj[field] is JsonValue value && value.GetValueKind() == JsonValueKind.String
            ? value.GetValue<string>()
            : null;

    /// <summary>Returns a non-empty string property.</summary>
    /// <exception cref="AppException">If it is missing or empty.</exception>
    public static string Required(JsonNode? node, string field) => Required(Str(node, field), field);

    /// <summary>Returns the value if non-empty.</summary>
    /// <exception cref="AppException">If it is null or empty.</exception>
    public static string Required(string? value, string field) =>
        value is { Length: > 0 } ? value : throw new AppException($"Graph response requires an object with string '{field}'");

    /// <summary>Detaches and returns an object property (a new object if missing or null).</summary>
    public static JsonObject TakeObject(JsonObject parent, string key, string error)
    {
        if (!parent.TryGetPropertyValue(key, out JsonNode? node) || node is null)
        {
            parent.Remove(key);
            return new JsonObject();
        }
        if (node is not JsonObject obj)
        {
            throw new AppException(error);
        }
        parent.Remove(key);
        return obj;
    }

    /// <summary>Detaches and returns an array property (a new array if missing or null).</summary>
    public static JsonArray TakeArray(JsonObject parent, string key, string error)
    {
        if (!parent.TryGetPropertyValue(key, out JsonNode? node) || node is null)
        {
            parent.Remove(key);
            return new JsonArray();
        }
        if (node is not JsonArray array)
        {
            throw new AppException(error);
        }
        parent.Remove(key);
        return array;
    }
}
