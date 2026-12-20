using System.Text.Json;

namespace ForgeTrust.AppSurface.Evidence.Coverage;

/// <summary>Reads coverage JSON fields without accepting ambiguous duplicate properties.</summary>
internal static class CoverageJsonProperties
{
    /// <summary>Looks up an exact property name on a JSON object and rejects duplicates.</summary>
    /// <param name="element">The JSON object to inspect.</param>
    /// <param name="name">The case-sensitive property name.</param>
    /// <param name="value">On success, the property's value or an undefined element when an optional property is absent.</param>
    /// <param name="required">Whether the property must be present. Defaults to true.</param>
    /// <returns>Whether the object contains exactly one match or the caller permits an absent property.</returns>
    internal static bool TryGetUniqueProperty(
        JsonElement element, string name, out JsonElement value, bool required = true)
    {
        value = default;
        if (element.ValueKind != JsonValueKind.Object) return false;

        foreach (var property in element.EnumerateObject())
        {
            if (!property.NameEquals(name)) continue;
            if (value.ValueKind != JsonValueKind.Undefined) return false;
            value = property.Value;
        }

        return !required || value.ValueKind != JsonValueKind.Undefined;
    }
}
