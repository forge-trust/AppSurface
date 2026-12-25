using System.Text.Json;

namespace ForgeTrust.AppSurface.Evidence.Coverage;

/// <summary>Reads coverage JSON fields without accepting ambiguous duplicate properties.</summary>
internal static class CoverageJsonProperties
{
    /// <summary>Looks up a property name on a JSON object and rejects duplicates.</summary>
    /// <param name="element">The JSON object to inspect.</param>
    /// <param name="name">The property name.</param>
    /// <param name="value">On success, the property's value or an undefined element when an optional property is absent.</param>
    /// <param name="required">Whether the property must be present. Defaults to true.</param>
    /// <param name="comparison">Use ordinal matching for schema keys (the default) and ordinal ignore-case for MSBuild metadata. Duplicates are rejected under the selected comparison.</param>
    /// <returns>Whether the object contains exactly one match or the caller permits an absent property.</returns>
    internal static bool TryGetUniqueProperty(
        JsonElement element, string name, out JsonElement value, bool required = true,
        StringComparison comparison = StringComparison.Ordinal)
    {
        value = default;
        if (element.ValueKind != JsonValueKind.Object) return false;

        foreach (var property in element.EnumerateObject())
        {
            var matches = comparison == StringComparison.Ordinal
                ? property.NameEquals(name)
                : string.Equals(property.Name, name, comparison);
            if (!matches) continue;
            if (value.ValueKind != JsonValueKind.Undefined) return false;
            value = property.Value;
        }

        return !required || value.ValueKind != JsonValueKind.Undefined;
    }
}
