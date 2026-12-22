namespace ForgeTrust.AppSurface.ReleaseContracts;

/// <summary>Handles the URL portion of an HTML refresh directive for Docs rewriters.</summary>
internal static class DocHtmlRefreshUrl
{
    /// <summary>Rewrites a refresh URL while retaining its optional matching quotes.</summary>
    /// <param name="value">The portion after <c>url=</c>, with optional surrounding whitespace and quotes.</param>
    /// <param name="rewriteUrl">Rewrites the unquoted URL according to the caller's mount and URL rules.</param>
    /// <returns>The rewritten URL with its original matching quotes, if present.</returns>
    /// <remarks>
    /// Callers identify the directive and supply the decoded HTML attribute value. Unmatched quotes
    /// are passed through to the callback as part of the URL.
    /// </remarks>
    internal static string Rewrite(string value, Func<string, string> rewriteUrl)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(rewriteUrl);

        var url = value.Trim();
        if (url.Length >= 2 && url[0] is '\'' or '"' && url[^1] == url[0])
        {
            var quote = url[0];
            return quote + rewriteUrl(url[1..^1]) + quote;
        }

        return rewriteUrl(url);
    }
}
