namespace ForgeTrust.AppSurface.Evidence.Coverage;

/// <summary>Portable source path parsing shared by compiler metadata and Cobertura composition.</summary>
internal static class CoverageSourcePath
{
    private const string InvalidCoveragePathMessage = "Coverage path is invalid.";

    /// <summary>A parsed absolute source root for resolving portable filenames.</summary>
    internal sealed class Root
    {
        private readonly RootKind _kind;

        internal string Prefix { get; }

        internal Root(string sourceRoot)
        {
            if (string.IsNullOrEmpty(sourceRoot) || sourceRoot.Contains('\0'))
            {
                throw InvalidCoveragePath();
            }

            var normalized = sourceRoot.Replace('\\', '/');
            _kind = GetRootKind(normalized);
            var canonical = NormalizeAbsolutePath(normalized, _kind, allowTrailingSeparator: true);
            Prefix = canonical.EndsWith('/') ? canonical : canonical + "/";
        }

        internal string NormalizeFilename(string filename)
        {
            if (string.IsNullOrEmpty(filename) || filename.Contains('\0'))
            {
                throw InvalidCoveragePath();
            }

            var normalized = filename.Replace('\\', '/');
            var kind = GetRootKind(normalized);
            string relative;
            if (kind == RootKind.Relative)
            {
                relative = normalized;
            }
            else
            {
                var absolutePath = NormalizeAbsolutePath(normalized, kind);
                if (kind != _kind || !absolutePath.StartsWith(Prefix, StringComparison.Ordinal))
                {
                    throw InvalidCoveragePath();
                }

                relative = absolutePath[Prefix.Length..];
            }

            var segments = ParseSegments(relative);
            return string.Join('/', segments);
        }
    }

    /// <summary>Parses an absolute source root without using the host filesystem.</summary>
    internal static Root ParseRoot(string sourceRoot) => new(sourceRoot);

    /// <summary>Checks whether a path uses an absolute portable spelling.</summary>
    internal static bool IsAbsolute(string path) => GetRootKind(path.Replace('\\', '/')) != RootKind.Relative;

    /// <summary>Resolves an absolute compiler document against the producer's recorded source root.</summary>
    internal static string GetRepositoryRelativePath(string path, string sourceRoot)
    {
        if (!IsAbsolute(path)) throw InvalidCoveragePath();
        var relative = ParseRoot(sourceRoot).NormalizeFilename(path);
        return relative.Length > 0 ? relative : throw InvalidCoveragePath();
    }

    /// <summary>Normalizes a slash-separated absolute path. Only repository roots may have one optional trailing separator.</summary>
    private static string NormalizeAbsolutePath(string path, RootKind kind, bool allowTrailingSeparator = false)
    {
        var prefixLength = kind switch
        {
            RootKind.Posix => 1,
            RootKind.Drive => 3,
            RootKind.Unc => 2,
            _ => throw InvalidCoveragePath(),
        };
        var remainder = path[prefixLength..];
        if (allowTrailingSeparator && remainder.EndsWith('/'))
        {
            remainder = remainder[..^1];
        }

        var segments = ParseSegments(remainder);
        if (kind == RootKind.Unc && segments.Length < 2)
        {
            throw InvalidCoveragePath();
        }

        return kind switch
        {
            RootKind.Posix => "/" + string.Join('/', segments),
            RootKind.Drive => path[..3] + string.Join('/', segments),
            RootKind.Unc => "//" + string.Join('/', segments),
            _ => throw InvalidCoveragePath(),
        };
    }

    private static string[] ParseSegments(string path)
    {
        if (path.Length == 0)
        {
            return [];
        }

        var segments = path.Split('/');
        if (segments.Any(segment =>
                segment.Length == 0
                || segment is "." or ".."
                || segment.Contains(':')))
        {
            throw InvalidCoveragePath();
        }

        return segments;
    }

    private static RootKind GetRootKind(string path)
    {
        if (path.StartsWith("//", StringComparison.Ordinal))
        {
            return RootKind.Unc;
        }

        if (path.Length >= 3 && IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '/')
        {
            return RootKind.Drive;
        }

        return path.StartsWith('/') ? RootKind.Posix : RootKind.Relative;
    }

    private static bool IsAsciiLetter(char value)
    {
        return value is >= 'A' and <= 'Z' or >= 'a' and <= 'z';
    }

    internal static InvalidDataException InvalidCoveragePath()
    {
        return new InvalidDataException(InvalidCoveragePathMessage);
    }

    private enum RootKind
    {
        Relative,
        Posix,
        Drive,
        Unc,
    }
}
