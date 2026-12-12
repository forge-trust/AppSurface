using System.Collections.Immutable;
using System.Text.RegularExpressions;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>One package in the shared Config compatibility inventory.</summary>
/// <param name="Id">NuGet package ID expected in either feed.</param>
/// <param name="ProjectPath">Slash-separated project path relative to the source snapshot.</param>
/// <param name="VersionProperty">MSBuild property that pins the package in the candidate fixture.</param>
internal sealed record ConfigCompatibilityPackage(string Id, string ProjectPath, string VersionProperty);

/// <summary>Reads the Config package family shared by the compiler feeds and compatibility runner.</summary>
internal static partial class ConfigCompatibilityPackageInventory
{
    private const string ResourceName = "ForgeTrust.AppSurface.Evidence.Validation.ConfigPackageFamily.tsv";
    private static readonly Lazy<ImmutableArray<ConfigCompatibilityPackage>> EmbeddedInventory = new(ReadEmbedded);

    /// <summary>Gets the inventory embedded in the validator for standalone compiler capture.</summary>
    /// <remarks>The verified compatibility route reads the inventory from committed HEAD instead.</remarks>
    internal static ImmutableArray<ConfigCompatibilityPackage> Embedded => EmbeddedInventory.Value;

    /// <summary>Reads package ID, project path, and candidate version property from each TSV row in pack order.</summary>
    /// <param name="reader">The caller-owned reader for the embedded or committed inventory.</param>
    /// <returns>The validated, immutable inventory.</returns>
    /// <exception cref="InvalidDataException">The inventory is empty or contains an invalid or duplicate row.</exception>
    internal static ImmutableArray<ConfigCompatibilityPackage> Read(TextReader reader)
    {
        var packages = ImmutableArray.CreateBuilder<ConfigCompatibilityPackage>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var projects = new HashSet<string>(StringComparer.Ordinal);
        var properties = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (reader.ReadLine() is { } line)
        {
            if (line.Split('\t') is not [var id, var project, var property]
                || id.Length == 0 || !char.IsAsciiLetterOrDigit(id[0])
                || !id.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-')
                || !ProjectPathPattern().IsMatch(project)
                || property.Length == 0 || !(char.IsAsciiLetter(property[0]) || property[0] == '_')
                || !property.All(character => char.IsAsciiLetterOrDigit(character) || character == '_')
                || !ids.Add(id) || !projects.Add(project) || !properties.Add(property))
            {
                throw new InvalidDataException("The Config compatibility package inventory contains an invalid or duplicate record.");
            }
            packages.Add(new(id, project, property));
        }

        if (packages.Count == 0)
            throw new InvalidDataException("The Config compatibility package inventory is empty.");
        return packages.ToImmutable();
    }

    private static ImmutableArray<ConfigCompatibilityPackage> ReadEmbedded()
    {
        using var resource = typeof(ConfigCompatibilityPackageInventory).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException("The validator is missing the Config compatibility package inventory.");
        using var reader = new StreamReader(resource);
        return Read(reader);
    }

    [GeneratedRegex(@"\A(?:[A-Za-z0-9_-][A-Za-z0-9_.-]*/)*[A-Za-z0-9_-][A-Za-z0-9_.-]*\.csproj\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex ProjectPathPattern();
}
