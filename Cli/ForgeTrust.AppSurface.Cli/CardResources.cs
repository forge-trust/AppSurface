using System.Security.Cryptography;
using ForgeTrust.RazorWire;
using ForgeTrust.RazorWire.Cli;

namespace ForgeTrust.AppSurface.Cli;

/// <summary>
/// The exact response served to Chrome. Redirects are fulfilled one hop at a time so relative links
/// use the final document URL and the browser never follows an unchecked redirect on the network.
/// </summary>
internal sealed record CardResource(int Status, string ContentType, string? Location, byte[] Body)
{
    /// <summary>Includes all response attributes passed through to the renderer.</summary>
    internal string Fingerprint => $"{Status}\n{ContentType}\n{Location}\n{Convert.ToHexString(SHA256.HashData(Body))}";
}

/// <summary>
/// Fetches public static-export representations without cookies. Both capture and cache verification use
/// the same request policy. The supplied client must have automatic redirects disabled.
/// </summary>
internal sealed class CardResources(Uri app, HttpClient client)
{
    /// <summary>Maps a route to the configured application, including a non-root mount.</summary>
    internal Uri Resolve(string route) => new(app.AbsoluteUri.TrimEnd('/') + route);

    /// <summary>Rejects foreign, credential-bearing and escaped requests before any HTTP exchange.</summary>
    internal string Route(Uri url)
    {
        if (!ExportEngine.IsWithinExportBoundary(url, app) || url.UserInfo.Length != 0)
        {
            throw new InvalidOperationException("Social card request outside the configured export origin and app path.");
        }

        ExportEngine.TryGetAppRelativeRoute(url, app, out var route);
        return route;
    }

    /// <summary>Reads and audits one bounded response. Failed assets are fatal even when CSS has a fallback.</summary>
    internal async Task<CardResource> ReadAsync(Uri url, CancellationToken token)
    {
        var route = Route(url);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add(RazorWireStaticExportRequest.HeaderName, RazorWireStaticExportRequest.HeaderValue);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        var status = (int)response.StatusCode;
        if (status is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location)
        {
            var target = new Uri(url, location);
            Route(target);
            return new(status, "", target.AbsoluteUri, []);
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Social card resource '{url.AbsolutePath}' returned HTTP {status}.");
        }

        var body = await BoundedHttpBodyReader.ReadAsync(response.Content, 32 * 1024 * 1024, token);
        var type = response.Content.Headers.ContentType;
        if (body.Truncated)
        {
            throw new InvalidOperationException($"Social card resource '{url.AbsolutePath}' exceeds 32 MiB.");
        }

        if (ExportAuthArtifactAuditor.IsTextArtifact(type?.MediaType, url.AbsolutePath))
        {
            ExportAuthArtifactAuditor.ValidateTextArtifactBytes(body.Bytes, "social card", route,
                declaredEncoding: ExportAuthArtifactAuditor.ResolveDeclaredEncoding(type?.CharSet));
        }

        return new(status, type?.ToString() ?? "application/octet-stream", null, body.Bytes);
    }
}
