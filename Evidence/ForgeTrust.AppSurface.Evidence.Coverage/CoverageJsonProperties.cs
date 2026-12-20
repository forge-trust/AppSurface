using System.Text.Json;

namespace ForgeTrust.AppSurface.Evidence.Coverage;

/// <summary>Reads coverage JSON fields without accepting ambiguous duplicate properties.</summary>
internal static class CoverageJsonProperties
{
    /// <summary>Looks up a property on a JSON object and rejects duplicates under the selected comparison.</summary>
    /// <param name="element">The JSON object to inspect.</param>
    /// <param name="name">The expected property name.</param>
    /// <param name="value">On success, the property's value or an undefined element when an optional property is absent.</param>
    /// <param name="required">Whether the property must be present. Defaults to true.</param>
    /// <param name="ignoreCase">Use ordinal case-insensitive matching for MSBuild names. JSON contracts default to exact names.</param>
    /// <returns>Whether the object contains exactly one match or the caller permits an absent property.</returns>
    internal static bool TryGetUniqueProperty(
        JsonElement element, string name, out JsonElement value, bool required = true, bool ignoreCase = false)
    {
        value = default;
        if (element.ValueKind != JsonValueKind.Object) return false;

        foreach (var property in element.EnumerateObject())
        {
            if (ignoreCase ? !string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase) : !property.NameEquals(name)) continue;
            if (value.ValueKind != JsonValueKind.Undefined) return false;
            value = property.Value;
        }

        return !required || value.ValueKind != JsonValueKind.Undefined;
    }
}
