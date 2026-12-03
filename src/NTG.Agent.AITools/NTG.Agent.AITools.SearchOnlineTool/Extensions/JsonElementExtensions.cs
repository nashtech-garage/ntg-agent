using System.Text.Json;

namespace NTG.Agent.AITools.SearchOnlineTool.Extensions;

internal static class JsonElementExtensions
{
    /// <summary>Returns the named string property, or an empty string when it is missing or not a string.</summary>
    public static string GetStringOrEmpty(this JsonElement element, string propertyName) =>
        element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(propertyName, out var value)
            && value.ValueKind == JsonValueKind.String
            ? value.GetString()!
            : string.Empty;

    /// <summary>Returns the items of the named array property, or none when it is missing or not an array.</summary>
    public static IEnumerable<JsonElement> GetArrayOrEmpty(this JsonElement element, string propertyName) =>
        element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(propertyName, out var value)
            && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray()
            : [];
}
