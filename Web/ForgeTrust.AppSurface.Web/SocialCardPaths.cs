namespace ForgeTrust.AppSurface.Web;

/// <summary>Validates app-relative routes and image paths used by social-card metadata.</summary>
/// <remarks>Both paths omit the application's path base. Source routes may include a query string.</remarks>
public static class SocialCardPaths
{
    /// <summary>Validates a rendered social-card source route and its PNG image path.</summary>
    /// <param name="source">A concrete app-relative route, optionally with a query string.</param>
    /// <param name="image">A concrete app-relative PNG path without a query string.</param>
    /// <exception cref="ArgumentException">Either value is not a safe app-relative path.</exception>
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

        ValidateTraversal(path, parameterName);
        if (isImage && !path.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Social-card image paths must end in .png.", parameterName);
        }
    }

    /// <summary>Rejects path separators and traversal at every level of escaping, including in fetched assets.</summary>
    internal static void ValidateTraversal(string path, string parameterName)
    {
        ValidatePercentEscapes(path, parameterName);
        var current = path;
        // Route substitutions can contain user input. Bound repeated decoding even for a long chain of %25 escapes.
        for (var depth = 0; depth <= 4; depth++)
        {
            if (current.Contains('\\') || current.Any(char.IsControl) ||
                current.Split('/').Any(segment => segment is "." or ".."))
            {
                throw new ArgumentException("Backslashes, control characters, and path traversal are not allowed.", parameterName);
            }

            if (current.Contains("%2f", StringComparison.OrdinalIgnoreCase)
                || current.Contains("%5c", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("Encoded path separators are not allowed.", parameterName);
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
