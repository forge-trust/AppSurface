using System.Reflection;

/// <summary>Reads the ordered test policy embedded in the repository evidence tools.</summary>
/// <remarks>The same filter parser serves workflow collection, attestation, and native lifecycle validation.</remarks>
internal static class NativeCoverageTestInventory
{
    private const string FilterPrefix = "FullyQualifiedName~";
    private const string ResourcePrefix = "ForgeTrust.AppSurface.Coverage.Dogfood.native-coverage-test-";

    /// <summary>Reads the repository-relative test projects in collection and attestation order.</summary>
    /// <returns>The complete ordered native project inventory.</returns>
    /// <exception cref="InvalidOperationException">The project inventory resource is missing.</exception>
    /// <exception cref="InvalidDataException">A project is missing, blank, or duplicated.</exception>
    internal static string[] ReadNativeProjects()
    {
        using var reader = OpenInventory("projects");
        var projects = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (!line.EndsWith(".csproj", StringComparison.Ordinal) || line != line.Trim() || !seen.Add(line))
                throw new InvalidDataException("The native coverage project inventory contains an invalid entry.");

            projects.Add(line);
        }

        if (projects.Count == 0)
            throw new InvalidDataException("The native coverage project inventory is empty.");

        return projects.ToArray();
    }

    /// <summary>Builds a test filter from the embedded selector inventory.</summary>
    /// <param name="lane">The native coverage, shared CLI, or project-specific native lifecycle filter.</param>
    /// <returns>The selected filter terms joined in checked-in policy order.</returns>
    /// <exception cref="ArgumentException">The filter name is unsupported.</exception>
    /// <exception cref="InvalidOperationException">The selector inventory resource is missing.</exception>
    /// <exception cref="InvalidDataException">The selection is empty or the inventory contains an invalid entry.</exception>
    internal static string ReadFilter(string lane = "native") => Include(ReadTerms(lane));

    /// <summary>Builds the portion of a lane's filter that the native coverage run does not own.</summary>
    /// <param name="lane">The same inventory selection as <see cref="ReadFilter"/>.</param>
    /// <returns>A VSTest filter in inventory order, or null if native coverage owns every case.</returns>
    /// <remarks>
    /// A term containing a shorter native term is wholly covered. For partial intersections
    /// exclude each native term at test execution time. Only disjoint selections may run together.
    /// </remarks>
    internal static string? ReadRemainingFilter(string lane)
    {
        var native = ReadTerms("native");
        var remaining = ReadTerms(lane).Where(term =>
            !native.Any(covered => term.Contains(covered, StringComparison.OrdinalIgnoreCase))).ToArray();
        if (remaining.Length == 0) return null;

        var exclusions = string.Join('&', native.Select(term => "FullyQualifiedName!~" + term));
        return $"({Include(remaining)})&{exclusions}";
    }

    private static string Include(IEnumerable<string> terms) =>
        string.Join('|', terms.Select(term => FilterPrefix + term));

    private static bool IsLane(string lane) =>
        lane is "native" or "shared-cli" or "lifecycle-cli" or "lifecycle-aspire";

    private static List<string> ReadTerms(string lane)
    {
        if (!IsLane(lane))
            throw new ArgumentException("Unknown native test filter.", nameof(lane));

        using var reader = OpenInventory("selectors");
        return ReadSelectors(reader, lane);
    }

    /// <summary>Validates the entire selector inventory and returns the requested terms in file order.</summary>
    /// <param name="reader">Caller-owned, tab-separated selector rows without a header.</param>
    /// <param name="lane">A validated lane. The Aspire lifecycle lane excludes shared CLI selectors.</param>
    /// <returns>Nonempty filter terms without their VSTest prefixes.</returns>
    /// <exception cref="InvalidDataException">A row is invalid, even in another lane, or the requested selection is empty.</exception>
    internal static List<string> ReadSelectors(TextReader reader, string lane)
    {
        var selectors = new List<string>();
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            var entry = line.Split('\t', 2);
            if (entry.Length != 2 || !IsLane(entry[0]) ||
                !entry[1].StartsWith(FilterPrefix, StringComparison.Ordinal) || entry[1].Length == FilterPrefix.Length ||
                entry[1][FilterPrefix.Length..].Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_')))
                throw new InvalidDataException("The native coverage selector inventory contains an invalid entry.");

            if (entry[0] == lane || (lane != "lifecycle-aspire" && entry[0] == "shared-cli"))
                selectors.Add(entry[1][FilterPrefix.Length..]);
        }

        if (selectors.Count == 0)
            throw new InvalidDataException("The native coverage selector inventory has no entries for the requested filter.");

        return selectors;
    }

    private static StreamReader OpenInventory(string inventory)
        => new(Assembly.GetExecutingAssembly().GetManifestResourceStream($"{ResourcePrefix}{inventory}.txt")
            ?? throw new InvalidOperationException($"The native coverage {inventory} inventory is missing."));
}
