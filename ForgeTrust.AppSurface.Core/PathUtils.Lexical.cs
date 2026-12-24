using System.Diagnostics.CodeAnalysis;

#if APPSURFACE_EMBEDDED_PATH_UTILS
// Friend assemblies can also reference Core's public PathUtils. Keep the embedded type distinct.
namespace ForgeTrust.AppSurface.Core.Embedded;
#else
namespace ForgeTrust.AppSurface.Core;
#endif

// Core's other partial makes this type public in Core. Projects linking only this part keep it internal.
static partial class PathUtils
{
    /// <summary>
    /// Resolves an absolute path that is the same as or a descendant of <paramref name="basePath"/>.
    /// </summary>
    /// <param name="basePath">The non-empty directory that bounds the returned path.</param>
    /// <param name="relativeSegments">
    /// One or more non-empty relative path segments. Rooted values and parent traversal are rejected.
    /// </param>
    /// <returns>A normalized full path under <paramref name="basePath"/>.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="relativeSegments"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// Thrown when the base path or a relative segment is invalid, or when normalization escapes the base path.
    /// </exception>
    /// <remarks>
    /// This helper enforces lexical containment and does not resolve symbolic-link targets. Use a filesystem posture
    /// check as well when callers must reject links or aliases.
    /// </remarks>
    public static string PathUnder(string basePath, params string[] relativeSegments)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(basePath);
        ArgumentNullException.ThrowIfNull(relativeSegments);

        if (relativeSegments.Length == 0)
        {
            throw new ArgumentException("At least one relative path segment is required.", nameof(relativeSegments));
        }

        var normalizedSegments = new string[relativeSegments.Length];
        for (var index = 0; index < relativeSegments.Length; index++)
        {
            var segment = relativeSegments[index] ??
                throw new ArgumentException("Relative path segments cannot be null.", nameof(relativeSegments));
            if (string.IsNullOrWhiteSpace(segment))
            {
                throw new ArgumentException("Relative path segments cannot be empty.", nameof(relativeSegments));
            }

            if (IsRootedOrAbsoluteLooking(segment))
            {
                throw new ArgumentException("Relative path segments cannot be rooted.", nameof(relativeSegments));
            }

            var normalizedSegment = segment.Trim(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.IsNullOrWhiteSpace(normalizedSegment))
            {
                throw new ArgumentException("Relative path segments cannot be empty.", nameof(relativeSegments));
            }

            if (ContainsParentTraversalSegment(normalizedSegment))
            {
                throw new ArgumentException("Relative path segments cannot contain parent traversal.", nameof(relativeSegments));
            }

            normalizedSegments[index] = normalizedSegment;
        }

        var fullBasePath = Path.GetFullPath(basePath);
        var relativePath = string.Join(Path.DirectorySeparatorChar, normalizedSegments);
        var candidatePath = Path.GetFullPath(relativePath, fullBasePath);
        if (!IsSameOrDescendant(fullBasePath, candidatePath))
        {
            throw new ArgumentException("Relative path segments must stay under the base path.", nameof(relativeSegments));
        }

        return candidatePath;
    }

    /// <summary>
    /// Determines whether a path segment uses rooted syntax on the current platform or common Windows absolute syntax.
    /// </summary>
    /// <param name="segment">A non-empty path segment.</param>
    /// <returns><see langword="true" /> when the segment could reset the caller-supplied base path.</returns>
    /// <remarks>
    /// The explicit drive-letter and leading-separator checks reject Windows-looking inputs even on Unix hosts, so a
    /// configuration validated on one operating system cannot become rooted when consumed on another.
    /// </remarks>
    private static bool IsRootedOrAbsoluteLooking(string segment)
    {
        if (Path.IsPathRooted(segment))
        {
            return true;
        }

        return (segment.Length >= 2 && char.IsAsciiLetter(segment[0]) && segment[1] == ':')
            || segment[0] is '\\' or '/';
    }

    /// <summary>
    /// Determines whether a relative path contains a parent-directory traversal component.
    /// </summary>
    /// <param name="segment">A non-empty relative path that may contain either directory separator.</param>
    /// <returns><see langword="true" /> when any component normalizes to <c>..</c>.</returns>
    /// <remarks>
    /// Components are whitespace-trimmed before comparison because Windows filesystem APIs can discard surrounding
    /// whitespace from path components. The comparison remains ordinal and does not reject dots embedded in names.
    /// </remarks>
    private static bool ContainsParentTraversalSegment(string segment) =>
        segment
            .Replace('\\', '/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Any(static part => string.Equals(part.Trim(), "..", StringComparison.Ordinal));

    /// <summary>
    /// Determines whether a normalized candidate is the same as or lexically below a normalized base path.
    /// </summary>
    /// <param name="basePath">The normalized absolute base path.</param>
    /// <param name="candidatePath">The normalized absolute candidate path.</param>
    /// <returns><see langword="true" /> when the candidate stays within the base path boundary.</returns>
    /// <remarks>
    /// The separator appended to the descendant prefix prevents sibling names that merely share the base path text from
    /// matching. This is a lexical check and does not resolve symbolic links.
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

    /// <summary>
    /// Gets the path comparison used by the current filesystem family.
    /// </summary>
    /// <returns>Case-insensitive ordinal comparison on Windows; case-sensitive ordinal comparison elsewhere.</returns>
    /// <remarks>
    /// This follows the repository's supported operating-system boundary. It does not probe per-volume case sensitivity.
    /// </remarks>
    [ExcludeFromCodeCoverage(Justification = "Runtime OS probe; Windows and Unix CI exercise opposite path-comparison branches.")]
    private static StringComparison GetFilesystemPathComparison() =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
}
