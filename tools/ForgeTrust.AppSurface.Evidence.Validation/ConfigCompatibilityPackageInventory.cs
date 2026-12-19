using System.Collections.Immutable;
using System.Text.RegularExpressions;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>One package in the shared Config compatibility inventory.</summary>
/// <param name="Id">NuGet package ID expected in either feed.</param>
/// <param name="ProjectPath">Slash-separated project path relative to the source snapshot.</param>
/// <param name="VersionProperty">MSBuild property that pins the package in the candidate fixture.</param>
internal sealed record ConfigCompatibilityPackage(string Id, string ProjectPath, string VersionProperty);

/// <summary>Defines the Config package inventory and the compiler's exact restore version arguments.</summary>
internal static partial class ConfigCompatibilityPackageInventory
{
    /// <summary>Builds the exact NuGet version pins for a Config compatibility compiler fixture.</summary>
    /// <param name="family">The candidate or historical Config fixture family.</param>
    /// <param name="version">The version supplied by the fixture's package feed.</param>
    /// <param name="candidateProperties">The version properties from the feed's inventory, in inventory order.</param>
    /// <returns>SDK arguments that require the selected version.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The family does not contain Config compatibility packages.</exception>
    internal static IReadOnlyList<string> GetRestoreVersionArguments(PathPolicyFixturePackages family, string version,
        IEnumerable<string> candidateProperties) => family switch
        {
            PathPolicyFixturePackages.ConfigCandidate => candidateProperties.Select(property => $"-p:{property}=[{version}]").ToArray(),
            PathPolicyFixturePackages.ConfigHistorical => [$"-p:AppSurfacePackageVersion=[{version}]"],
            _ => throw new ArgumentOutOfRangeException(nameof(family))
        };

    /// <summary>Reads package ID, project path, and candidate version property from each TSV row in pack order.</summary>
    /// <param name="reader">The caller-owned reader for the committed inventory.</param>
    /// <returns>The validated, immutable inventory.</returns>
    /// <remarks>NuGet package IDs and MSBuild version property names are case-insensitive.</remarks>
    /// <exception cref="InvalidDataException">The inventory is empty or contains an invalid or duplicate row.</exception>
    internal static ImmutableArray<ConfigCompatibilityPackage> Read(TextReader reader)
    {
        var packages = ImmutableArray.CreateBuilder<ConfigCompatibilityPackage>();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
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

    [GeneratedRegex(@"\A(?:[A-Za-z0-9_-][A-Za-z0-9_.-]*/)*[A-Za-z0-9_-][A-Za-z0-9_.-]*\.csproj\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex ProjectPathPattern();
}
