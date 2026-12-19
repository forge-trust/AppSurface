namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Checks coverage source, shard and staging paths after absolute path resolution.</summary>
/// <remarks>Lexical checks do not inspect the filesystem. Verify links separately before opening files.</remarks>
internal static class CoveragePaths
{
    /// <summary>Checks for a strict descendant, excluding the directory itself even with a trailing separator.</summary>
    /// <param name="root">The normalized absolute parent directory.</param>
    /// <param name="candidate">The normalized absolute file or directory to check.</param>
    internal static bool IsDescendant(string root, string candidate) =>
        Contains(root, candidate, includeRoot: false, StringComparison.Ordinal);

    /// <summary>Accepts the directory itself or one of its descendants using exact path spelling.</summary>
    /// <param name="root">The normalized absolute parent directory.</param>
    /// <param name="candidate">The normalized absolute file or directory to check.</param>
    internal static bool IsSameOrDescendant(string root, string candidate) =>
        Contains(root, candidate, includeRoot: true, StringComparison.Ordinal);

    /// <summary>Checks for coincident or nested staging directories in either direction.</summary>
    /// <param name="first">The first normalized absolute directory.</param>
    /// <param name="second">The second normalized absolute directory.</param>
    /// <param name="comparison">Use ordinal comparison for Linux replay and ignore case for artifact handoff.</param>
    internal static bool Overlap(string first, string second, StringComparison comparison) =>
        Contains(first, second, includeRoot: true, comparison) || Contains(second, first, includeRoot: true, comparison);

    private static bool Contains(string root, string candidate, bool includeRoot, StringComparison comparison)
    {
        root = Path.TrimEndingDirectorySeparator(root);
        candidate = Path.TrimEndingDirectorySeparator(candidate);
        if (!candidate.StartsWith(root, comparison)) return false;
        if (candidate.Length == root.Length) return includeRoot;
        // Trimming preserves the separator of a filesystem root. Other prefixes need a component boundary.
        return Path.EndsInDirectorySeparator(root) || candidate[root.Length] == Path.DirectorySeparatorChar;
    }

    /// <summary>Checks an Observation replay path and every ancestor before reading or staging its files.</summary>
    /// <param name="path">The path to an existing replay input or staging location.</param>
    /// <exception cref="InvalidDataException">A component is linked or a required component is missing.</exception>
    internal static void RejectObservationLinks(string path) => RejectLinkChain(path,
        linked: "Observation coverage paths cannot contain symbolic links or reparse points.",
        missing: "Observation coverage input path is missing.");

    /// <summary>Checks a collection path and every ancestor during handoff, with collection diagnostics.</summary>
    /// <param name="path">The path to an existing collection entry or destination.</param>
    /// <exception cref="InvalidDataException">A component is linked or a required component is missing.</exception>
    internal static void RejectCollectionLinks(string path) => RejectLinkChain(path,
        linked: "Coverage collection paths cannot contain links.",
        missing: "Coverage collection input is missing.");

    private static void RejectLinkChain(string path, string linked, string missing)
    {
        try
        {
            for (var current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
                if (File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidDataException(linked);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new InvalidDataException(missing, exception);
        }
    }
}
