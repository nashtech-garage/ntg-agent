using System.Text.Json;

namespace NTG.Agent.AITools.SearchOnlineTool.Extensions;

internal static class JsonElementExtensions
{
    /// <summary>Returns the named string property, or an empty string when it is missing or not a string.</summary>
    public static string GetStringOrEmpty(this JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()!
            : string.Empty;
}
