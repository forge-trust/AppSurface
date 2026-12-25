namespace ForgeTrust.AppSurface.Testing;

using System.Diagnostics.CodeAnalysis;

/// <summary>
/// Provides path helpers for tests that need deterministic containment under a known root.
/// </summary>
/// <remarks>
/// These helpers make test path intent explicit instead of relying on <see cref="Path.Combine(string, string)" />,
/// whose rooted later segments can discard earlier arguments. Path construction is lexical. Use
/// <see cref="ResolveDirectoryAliases(string)"/> separately to compare existing fixture directories across symlinks.
/// None of these helpers provides a production filesystem sandbox.
/// When a test fixture creates a path beneath a known root, prefer <see cref="PathUnder(string, string[])" /> over
/// raw <see cref="Path.Combine(string, string)" /> or <see cref="Path.Join(string, string)" /> composition, even when
/// the current segments are literals. The containment contract should survive later fixture changes.
/// </remarks>
public static class TestPathUtils
{
    /// <summary>
    /// Resolves an absolute path that is the same as or a descendant of <paramref name="basePath" />.
    /// </summary>
    /// <param name="basePath">The non-empty root directory that bounds the returned path.</param>
    /// <param name="relativeSegments">
    /// One or more relative path segments. Each segment must be non-empty after separator trimming, non-null, not
    /// rooted, and must not contain a parent traversal segment.
    /// </param>
    /// <returns>A full path under <paramref name="basePath" /> using the current platform's path normalization.</returns>
    /// <exception cref="ArgumentException">
    /// Thrown when <paramref name="basePath" /> is blank, when a relative segment is invalid, or when the resolved path
    /// escapes <paramref name="basePath" /> after normalization.
    /// </exception>
    /// <remarks>
    /// Containment is checked by <see cref="IsSameOrDescendant" /> after <see cref="RelativePath" /> validates and trims
    /// segment separators. Comparison is case-insensitive on Windows and case-sensitive elsewhere.
    /// </remarks>
    public static string PathUnder(string basePath, params string[] relativeSegments)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(basePath);

        var fullBasePath = Path.GetFullPath(basePath);
        var candidatePath = Path.GetFullPath(Path.Join(fullBasePath, RelativePath(relativeSegments)));
        if (!IsSameOrDescendant(fullBasePath, candidatePath))
        {
            throw new ArgumentException("Relative path segments must stay under the base path.", nameof(relativeSegments));
        }

        return candidatePath;
    }

    /// <summary>Follows directory links in every component of a trusted fixture directory.</summary>
    /// <param name="path">An existing directory path, such as a NuGet feed or a package cache used by a test.</param>
    /// <returns>An absolute path with directory aliases resolved, retaining the separator on a filesystem root.</returns>
    /// <remarks>
    /// Use this when a tool reports a physical path for an alias such as /var on macOS. The result can leave
    /// the original tree. Use <see cref="PathUnder"/> separately for lexical construction beneath a known root.
    /// </remarks>
    /// <exception cref="IOException">A link could not be resolved or its target contains more than 40 nested aliases.</exception>
    public static string ResolveDirectoryAliases(string path) => ResolveDirectoryAliases(path, remainingDepth: 40);

    private static string ResolveDirectoryAliases(string path, int remainingDepth)
    {
        var fullPath = Path.GetFullPath(path);
        var current = Path.GetPathRoot(fullPath)
            ?? throw new InvalidOperationException($"Expected an absolute directory path, received '{path}'.");
        foreach (var segment in fullPath[current.Length..].Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            // Preserve native names from the normalized path. PathUnder rejects Unix components like C:feed.
            var child = Path.GetFullPath(segment, current);
            // A link's final target can itself have an aliased parent, such as /var on macOS.
            if (new DirectoryInfo(child).ResolveLinkTarget(returnFinalTarget: true) is { } target)
            {
                if (remainingDepth == 0) throw new IOException("Too many nested directory aliases.");
                current = ResolveDirectoryAliases(target.FullName, remainingDepth - 1);
            }
            else
            {
                current = child;
            }
        }

        return Path.GetFullPath(current);
    }

    /// <summary>
    /// Builds a platform-relative path from validated path segments.
    /// </summary>
    /// <param name="segments">Relative path segments to normalize and join.</param>
    /// <returns>The segments joined with <see cref="Path.DirectorySeparatorChar" />.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="segments" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">
    /// Thrown when no segments are supplied, a segment is <see langword="null" />, blank, rooted, absolute-looking on
    /// Windows, contains parent traversal, or trims to empty after removing directory separators.
    /// </exception>
    /// <remarks>
    /// This helper is safe relative formatting only. It intentionally rejects rooted, Windows absolute-looking, and
    /// parent traversal segments so callers cannot accidentally make a relative path that resets or escapes a later
    /// base. Use <see cref="PathUnder(string, string[])" /> when constructing a full filesystem path under a base.
    /// </remarks>
    public static string RelativePath(params string[] segments)
    {
        ArgumentNullException.ThrowIfNull(segments);

        if (segments.Length == 0)
        {
            throw new ArgumentException("At least one relative path segment is required.", nameof(segments));
        }

        var normalizedSegments = new string[segments.Length];
        for (var index = 0; index < segments.Length; index++)
        {
            var segment = segments[index] ?? throw new ArgumentException("Relative path segments cannot be null.", nameof(segments));
            if (string.IsNullOrWhiteSpace(segment))
            {
                throw new ArgumentException("Relative path segments cannot be empty.", nameof(segments));
            }

            if (IsRootedOrAbsoluteLooking(segment))
            {
                throw new ArgumentException("Relative path segments cannot be rooted.", nameof(segments));
            }

            var normalizedSegment = segment.Trim(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.IsNullOrWhiteSpace(normalizedSegment))
            {
                throw new ArgumentException("Relative path segments cannot be empty.", nameof(segments));
            }

            if (ContainsParentTraversalSegment(normalizedSegment))
            {
                throw new ArgumentException("Relative path segments cannot contain parent traversal.", nameof(segments));
            }

            normalizedSegments[index] = normalizedSegment;
        }

        return string.Join(Path.DirectorySeparatorChar, normalizedSegments);
    }

    /// <summary>
    /// Finds the repository root by walking upward from a file or directory start path until the solution file is found.
    /// </summary>
    /// <param name="startPath">
    /// Directory or file path to begin searching from. Existing files start at their parent directory; existing directories
    /// and non-existent inputs are treated as directory start paths.
    /// </param>
    /// <returns>
    /// The directory containing <c>ForgeTrust.AppSurface.slnx</c>. This discovery result is not itself a containment
    /// guarantee; use <see cref="PathUnder(string, string[])" /> or <see cref="RelativePath(string[])" /> for paths that
    /// must remain under the discovered root.
    /// </returns>
    /// <exception cref="ArgumentException">
    /// Thrown by <see cref="ArgumentException.ThrowIfNullOrWhiteSpace(string?, string?)" /> when
    /// <paramref name="startPath" /> is blank.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// Thrown when <c>ForgeTrust.AppSurface.slnx</c> cannot be found in any ancestor.
    /// </exception>
    /// <remarks>
    /// The sentinel file name is intentionally hardcoded to <c>ForgeTrust.AppSurface.slnx</c> because this helper is scoped
    /// to this repository's test projects.
    /// </remarks>
    public static string FindRepoRoot(string startPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(startPath);

        var current = ResolveStartDirectory(startPath);
        while (current != null)
        {
            if (File.Exists(PathUnder(current.FullName, "ForgeTrust.AppSurface.slnx")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new InvalidOperationException("Could not locate repository root.");
    }

    /// <summary>
    /// Returns whether <paramref name="candidatePath" /> is equal to or nested below <paramref name="basePath" />.
    /// </summary>
    /// <param name="basePath">Normalized full root path.</param>
    /// <param name="candidatePath">Normalized full path to test.</param>
    /// <returns><see langword="true" /> when the candidate is the root itself or has the root as a directory prefix.</returns>
    /// <remarks>
    /// Trailing directory separators are ignored for equality. The comparison follows filesystem casing expectations:
    /// ordinal-ignore-case on Windows and ordinal on other platforms.
    /// </remarks>
    private static bool IsSameOrDescendant(string basePath, string candidatePath)
    {
        var comparison = GetFilesystemPathComparison();
        if (string.Equals(
            Path.TrimEndingDirectorySeparator(candidatePath),
            Path.TrimEndingDirectorySeparator(basePath),
            comparison))
        {
            return true;
        }

        var basePrefix = Path.EndsInDirectorySeparator(basePath)
            ? basePath
            : basePath + Path.DirectorySeparatorChar;
        return candidatePath.StartsWith(basePrefix, comparison);
    }

    [ExcludeFromCodeCoverage(Justification = "Runtime OS probe; Linux/macOS and Windows exercise opposite branches in their own CI environments.")]
    private static StringComparison GetFilesystemPathComparison()
    {
        return OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
    }

    private static DirectoryInfo ResolveStartDirectory(string startPath)
    {
        if (File.Exists(startPath))
        {
            return new FileInfo(startPath).Directory
                ?? throw new InvalidOperationException($"Could not resolve parent directory for '{startPath}'.");
        }

        if (Directory.Exists(startPath))
        {
            return new DirectoryInfo(startPath);
        }

        return new DirectoryInfo(startPath);
    }

    private static bool IsRootedOrAbsoluteLooking(string segment)
    {
        if (Path.IsPathRooted(segment))
        {
            return true;
        }

        return (segment.Length >= 2
                && char.IsAsciiLetter(segment[0])
                && segment[1] == ':')
            || segment.StartsWith(@"\", StringComparison.Ordinal)
            || segment.StartsWith("/", StringComparison.Ordinal)
            || segment.StartsWith(@"\\", StringComparison.Ordinal)
            || segment.StartsWith("//", StringComparison.Ordinal);
    }

    private static bool ContainsParentTraversalSegment(string segment)
    {
        return segment
            .Replace('\\', '/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Any(part => string.Equals(part, "..", StringComparison.Ordinal));
    }
}
