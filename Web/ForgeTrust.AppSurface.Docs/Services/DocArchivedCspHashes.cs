using System.Security.Cryptography;
using System.Text;
using AngleSharp.Dom;

namespace ForgeTrust.AppSurface.Docs.Services;

/// <summary>Formats shared CSP directives and hash sources for mounted and static archived documents.</summary>
internal static class DocArchivedCspHashes
{
    /// <summary>The common policy prefix before caller-selected script sources.</summary>
    internal const string DefaultAndScriptDirectives = "default-src 'self'; script-src";

    /// <summary>Restrictions shared by strict mounted and static policies, including the leading separator.</summary>
    internal const string CommonRestrictions = "; connect-src 'none'; object-src 'none'; base-uri 'none'; form-action 'none'; frame-src 'none'; worker-src 'none'";

    /// <summary>Image and font sources, including the leading separator.</summary>
    internal const string ImageAndFontDirectives = "; img-src 'self' data:; font-src 'self'";

    /// <summary>Computes a CSP SHA-256 source from the UTF-8 text of a script or style.</summary>
    /// <param name="value">The exact text to hash.</param>
    /// <returns>The unquoted CSP hash source.</returns>
    internal static string Hash(string value) =>
        "sha256-" + Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    /// <summary>Quotes an unquoted CSP hash source for inclusion in a directive.</summary>
    /// <param name="hash">The source without surrounding quotes.</param>
    /// <returns>The single-quoted source.</returns>
    internal static string QuoteSource(string hash) => "'" + hash + "'";

    /// <summary>Collects distinct hashes for style elements and style attributes in document order by category.</summary>
    /// <param name="document">The archived document to inspect.</param>
    /// <returns>Unquoted hashes, with style elements preceding style attributes.</returns>
    internal static string[] CollectInlineStyles(IDocument document)
    {
        return document.QuerySelectorAll("style")
            .Select(style => Hash(style.TextContent))
            .Concat(document.QuerySelectorAll("[style]").Select(element => Hash(element.GetAttribute("style")!)))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>Formats the strict style directive for the supplied inline style hashes.</summary>
    /// <param name="styleHashes">Unquoted hashes in the order they should appear.</param>
    /// <returns>The style directive, without a separator or trailing semicolon.</returns>
    /// <remarks>Empty input omits the unsafe-hashes keyword.</remarks>
    internal static string FormatStyleDirective(IReadOnlyCollection<string> styleHashes)
    {
        return styleHashes.Count == 0
            ? "style-src 'self'"
            : "style-src 'self' 'unsafe-hashes' " + string.Join(' ', styleHashes.Select(QuoteSource));
    }
}
