namespace ForgeTrust.AppSurface.Web;

/// <summary>Validates app-relative routes and image paths used by social-card metadata.</summary>
/// <remarks>Both paths omit the application's path base. Source routes may include a query string.</remarks>
public static class SocialCardPaths
{
    private static readonly char[] InvalidImageFileNameChars = ['<', '>', ':', '"', '|', '?', '*'];
    private static readonly HashSet<string> ReservedImageDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$"
    };

    /// <summary>Validates a rendered social-card source route and its PNG image path.</summary>
    /// <param name="source">A concrete app-relative route, optionally with a query string.</param>
    /// <param name="image">A concrete app-relative PNG path without a query string, using portable file names.</param>
    /// <exception cref="ArgumentException">Either value is not a safe app-relative path.</exception>
    /// <remarks>Image segments must be valid Windows file names after decoding percent escapes.</remarks>
    public static void Validate(string source, string image)
    {
        ValidatePath(source, nameof(source), isImage: false);
        ValidatePath(image, nameof(image), isImage: true);
    }

    private static void ValidatePath(string value, string parameterName, bool isImage)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, parameterName);
        if (value.Contains('#') || value.Contains('{') || value.Contains('}') || value.Any(char.IsControl))
        {
            throw new ArgumentException("Fragments, unresolved route values, and control characters are not allowed.", parameterName);
        }

        var queryIndex = value.IndexOf('?');
        if (isImage && queryIndex >= 0)
        {
            throw new ArgumentException("Queries are not allowed in social-card image paths.", parameterName);
        }

        var path = queryIndex < 0 ? value : value[..queryIndex];
        if (!path.StartsWith("/", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
        {
            throw new ArgumentException("Social-card paths must be app-relative and start with one slash.", parameterName);
        }

        if (isImage)
        {
            ValidateTraversal(path, parameterName, requirePortableImagePath: true);
            if (!path.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("Social-card image paths must end in .png.", parameterName);
            }
        }
        else
        {
            ValidateTraversal(path, parameterName);
        }
    }

    /// <summary>Rejects path separators and traversal at every level of escaping, including in fetched assets.</summary>
    internal static void ValidateTraversal(string path, string parameterName)
        => ValidateTraversal(path, parameterName, requirePortableImagePath: false);

    private static void ValidateTraversal(string path, string parameterName, bool requirePortableImagePath)
    {
        ValidatePercentEscapes(path, parameterName);
        var current = path;
        // Route substitutions can contain user input. Bound repeated decoding even for a long chain of %25 escapes.
        for (var depth = 0; depth <= 4; depth++)
        {
            var segments = current.Split('/');
            if (current.Contains('\\') || current.Any(char.IsControl) ||
                segments.Any(segment => segment is "." or ".."))
            {
                throw new ArgumentException("Backslashes, control characters, and path traversal are not allowed.", parameterName);
            }

            if (current.Contains("%2f", StringComparison.OrdinalIgnoreCase)
                || current.Contains("%5c", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("Encoded path separators are not allowed.", parameterName);
            }

            if (requirePortableImagePath && segments.Any(segment => segment.Length > 0 && !IsPortableImageSegment(segment)))
            {
                throw new ArgumentException(
                    "Social-card image paths must use portable file names without Windows reserved names, invalid characters, or trailing spaces or dots.",
                    parameterName);
            }

            var decoded = Uri.UnescapeDataString(current);
            if (decoded.Equals(current, StringComparison.Ordinal))
            {
                return;
            }

            current = decoded;
        }

        throw new ArgumentException("Social-card paths cannot have more than four levels of escaping.", parameterName);
    }

    private static bool IsPortableImageSegment(string segment)
    {
        if (segment.EndsWith(' ') || segment.EndsWith('.') || segment.IndexOfAny(InvalidImageFileNameChars) >= 0)
        {
            return false;
        }

        // Windows also reserves device names with extensions or spaces before the extension.
        var stem = segment.Split('.')[0].TrimEnd(' ');
        return !ReservedImageDeviceNames.Contains(stem)
            && !(stem.Length == 4
                && (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase))
                && stem[3] is >= '1' and <= '9' or '¹' or '²' or '³');
    }

    private static void ValidatePercentEscapes(string value, string parameterName)
    {
        for (var index = value.IndexOf('%'); index >= 0; index = value.IndexOf('%', index + 3))
        {
            if (index + 2 >= value.Length || !char.IsAsciiHexDigit(value[index + 1]) || !char.IsAsciiHexDigit(value[index + 2]))
            {
                throw new ArgumentException("Percent escapes must contain two hexadecimal digits.", parameterName);
            }
        }
    }
}
