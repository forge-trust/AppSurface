namespace ForgeTrust.AppSurface.Docs.Services;

/// <summary>Reads compact Markdown directive delimiters for the built-in and optional fence renderers.</summary>
/// <remarks>Callers recognize their own directives, track nesting, and ignore delimiters inside code fences.</remarks>
internal static class AppSurfaceDocsMarkdownDirectiveSyntax
{
    /// <summary>The compact delimiter that opens or closes a directive.</summary>
    internal const string Delimiter = ":::";

    /// <summary>Reads a compact opening with a name immediately after the delimiter and optional arguments.</summary>
    /// <param name="line">The original Markdown line.</param>
    /// <param name="indentLength">The number of leading spaces or tabs before the delimiter.</param>
    /// <param name="directive">The directive name in lowercase.</param>
    /// <param name="arguments">The trimmed text following the directive name.</param>
    /// <returns>Whether the line has opening syntax. The caller decides whether the name is recognized.</returns>
    internal static bool TryParseOpening(string line, out int indentLength, out string directive, out string arguments)
    {
        indentLength = 0;
        directive = string.Empty;
        arguments = string.Empty;
        var nameStart = FindContentStart(line);
        if (nameStart < 0)
        {
            return false;
        }

        var cursor = nameStart;
        while (cursor < line.Length && (char.IsAsciiLetterOrDigit(line[cursor]) || line[cursor] is '-' or '_'))
        {
            cursor++;
        }

        if (cursor == nameStart || (cursor < line.Length && !char.IsWhiteSpace(line[cursor])))
        {
            return false;
        }

        indentLength = nameStart - Delimiter.Length;
        directive = line[nameStart..cursor].ToLowerInvariant();
        arguments = line[cursor..].Trim();
        return true;
    }

    /// <summary>Reads a closing delimiter followed only by whitespace.</summary>
    /// <param name="line">The original Markdown line.</param>
    /// <param name="indentLength">The number of leading spaces or tabs before the delimiter.</param>
    /// <returns>Whether the line has closing syntax.</returns>
    internal static bool TryParseClosing(string line, out int indentLength)
    {
        indentLength = 0;
        var contentStart = FindContentStart(line);
        if (contentStart < 0 || !line.AsSpan(contentStart).Trim().IsEmpty)
        {
            return false;
        }

        indentLength = contentStart - Delimiter.Length;
        return true;
    }

    private static int FindContentStart(string line)
    {
        var indentLength = 0;
        while (indentLength < line.Length && indentLength < 3 && line[indentLength] is ' ' or '\t')
        {
            indentLength++;
        }

        return line.AsSpan(indentLength).StartsWith(Delimiter, StringComparison.Ordinal)
            ? indentLength + Delimiter.Length
            : -1;
    }
}
