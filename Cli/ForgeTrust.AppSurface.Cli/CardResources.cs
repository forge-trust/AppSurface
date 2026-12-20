using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using ForgeTrust.AppSurface.Web;
using ForgeTrust.RazorWire;
using ForgeTrust.RazorWire.Cli;

namespace ForgeTrust.AppSurface.Cli;

/// <summary>
/// The exact response served to Chrome. Redirects are fulfilled one hop at a time so relative links
/// use the final document URL and the browser never follows an unchecked redirect on the network.
/// </summary>
internal sealed record CardResource(int Status, string ContentType, string? Location, byte[] Body)
{
    /// <summary>Do not persist a capture if any response in the chain prohibits storage.</summary>
    internal bool NoStore { get; init; }

    /// <summary>All enforced policies, combined as a CSP policy list. The renderer adds its own restrictions.</summary>
    internal string? ContentSecurityPolicy { get; init; }

    /// <summary>Includes all response attributes passed through to the renderer.</summary>
    internal string Fingerprint => $"{Status}\n{ContentType}\n{Location}\n{NoStore}\n"
        + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ContentSecurityPolicy ?? "")))
        + "\n" + Convert.ToHexString(SHA256.HashData(Body));

    /// <summary>
    /// Chrome's font inventory for the parent document cannot see text or nested images
    /// in an SVG image. Keep simple vector artwork cacheable, and decline ambiguous SVGs.
    /// </summary>
    internal bool HasPortableImageContent(bool image = false)
    {
        if (!IsSvg && (!image || StaticSocialImage.RasterMediaType(Body) is not null))
        {
            return true;
        }

        try
        {
            using var stream = new MemoryStream(Body, writable: false);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
            while (reader.Read())
            {
                if (reader.NodeType is XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.ProcessingInstruction
                    || (reader.NodeType == XmlNodeType.Element && reader.LocalName is "text" or "image" or "use" or "foreignObject"
                        or "feImage" or "style" or "animate" or "animateMotion" or "animateTransform" or "set" or "script"))
                {
                    return false;
                }
            }

            return true;
        }
        catch (XmlException)
        {
            return false;
        }
    }

    /// <summary>Compares the media type without changing the original header and its parameters sent to Chrome.</summary>
    internal bool HasMediaType(string expected)
        => ContentType.Split(';')[0].Trim().Equals(expected, StringComparison.OrdinalIgnoreCase);

    private bool IsSvg => HasMediaType("image/svg+xml");

    /// <summary>Audits SVG even when the server omitted or mislabelled its media type.</summary>
    internal void AuditImage(string route, CancellationToken token = default)
    {
        if (!IsSvg && StaticSocialImage.RasterMediaType(Body) is { } rasterType)
        {
            // Bound decoded dimensions before sending a compressed raster to the browser.
            if (!StaticSocialImage.Matches(rasterType, Body))
            {
                throw new InvalidOperationException($"Card image failed to decode: {route}.");
            }

            return;
        }

        AuditSvg(route, token);
    }

    private void AuditSvg(string route, CancellationToken token)
    {
        MediaTypeHeaderValue.TryParse(ContentType, out var type);
        var encoding = ExportAuthArtifactAuditor.ResolveDeclaredEncoding(type?.CharSet);
        ExportAuthArtifactAuditor.ValidateBoundedTextArtifactBytes(Body, "social card image", route, token,
            declaredEncoding: encoding);

        // Nested data URLs can carry another unaudited SVG. CSS escapes can conceal the
        // scheme, so reject them in SVG attributes and styles as well.
        try
        {
            using var stream = new MemoryStream(Body, writable: false);
            var settings = new XmlReaderSettings
            {
                // Standard SVGs often declare an external DTD. Never resolve it or allow
                // an internal subset to hide content from the audit.
                DtdProcessing = DtdProcessing.Parse,
                XmlResolver = null,
                MaxCharactersFromEntities = 1024,
                MaxCharactersInDocument = 32 * 1024 * 1024
            };
            using var text = encoding is null ? null : new StreamReader(stream, encoding, true, 1024, leaveOpen: true);
            using var reader = text is null ? XmlReader.Create(stream, settings) : XmlReader.Create(text, settings);
            AuditSvgNodes(reader, token);
        }
        catch (XmlException ex)
        {
            throw new InvalidOperationException($"Card image failed to decode or audit: {route}.", ex);
        }
    }

    private static void AuditSvgNodes(XmlReader reader, CancellationToken token)
    {
        var root = false;
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            if (reader.NodeType == XmlNodeType.ProcessingInstruction)
            {
                throw new XmlException("SVG processing instructions cannot be audited.");
            }

            if (reader.NodeType == XmlNodeType.DocumentType && reader.Value.Length != 0)
            {
                throw new XmlException("SVG internal DTD subsets cannot be audited.");
            }

            if (reader.NodeType != XmlNodeType.Element)
            {
                continue;
            }

            if (!root)
            {
                if (reader.LocalName != "svg" || reader.NamespaceURI != "http://www.w3.org/2000/svg")
                {
                    throw new XmlException("Expected an SVG image.");
                }

                root = true;
            }

            var styleElement = reader.LocalName == "style" && !reader.IsEmptyElement;
            while (reader.MoveToNextAttribute())
            {
                CheckValue(reader.Value);
            }

            reader.MoveToElement();
            if (styleElement)
            {
                using var style = reader.ReadSubtree();
                style.Read();
                CheckValue(style.ReadElementContentAsString());
            }
        }

        static void CheckValue(string value)
        {
            // XML character references can preserve whitespace inside a URL scheme. Browsers
            // remove tabs and newlines when parsing URLs. Also reject spaces conservatively.
            if (value.Contains('\\') || Regex.IsMatch(value, @"d[ \t\r\n]*a[ \t\r\n]*t[ \t\r\n]*a[ \t\r\n]*:",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking))
            {
                throw new XmlException("Nested or escaped SVG URLs cannot be audited.");
            }
        }
    }

    /// <summary>Decodes a bounded data URL without making a network request.</summary>
    internal static CardResource FromDataImage(string url)
    {
        if (!url.StartsWith("data:", StringComparison.OrdinalIgnoreCase) || url.Length > 48 * 1024 * 1024)
        {
            throw new InvalidOperationException("Invalid or oversized embedded card image.");
        }

        var fragment = url.IndexOf('#');
        var end = fragment < 0 ? url.Length : fragment;
        var comma = url.IndexOf(',', 5, end - 5);
        if (comma < 0)
        {
            throw new InvalidOperationException("Invalid embedded card image data URL.");
        }

        var metadata = url[5..comma];
        var base64 = metadata.EndsWith(";base64", StringComparison.OrdinalIgnoreCase);
        var contentType = base64 ? metadata[..^7] : metadata;
        if (contentType.Length == 0 || contentType[0] == ';')
        {
            contentType = "text/plain" + contentType;
        }

        // Percent escapes represent bytes, including for base64 data. URL serialization has
        // already escaped non-ASCII characters, but UTF-8 also handles literal Unicode here.
        var encoded = Encoding.UTF8.GetBytes(url[(comma + 1)..end]);
        var length = 0;
        for (var i = 0; i < encoded.Length; i++)
        {
            if (encoded[i] == '%' && i + 2 < encoded.Length
                && Hex(encoded[i + 1]) is var high && high >= 0 && Hex(encoded[i + 2]) is var low && low >= 0)
            {
                encoded[length++] = (byte)((high << 4) | low);
                i += 2;
            }
            else
            {
                encoded[length++] = encoded[i];
            }
        }

        try
        {
            var bytes = base64 ? DecodeBase64(encoded.AsSpan(0, length)) : encoded[..length];
            if (bytes.Length > SocialImageLimits.MaxImageBytes)
            {
                throw new InvalidOperationException("Embedded card image exceeds 32 MiB.");
            }

            return new(200, contentType, null, bytes);
        }
        catch (FormatException ex)
        {
            throw new InvalidOperationException("Invalid embedded card image base64.", ex);
        }

        static int Hex(byte value) => value switch
        {
            >= (byte)'0' and <= (byte)'9' => value - '0',
            >= (byte)'a' and <= (byte)'f' => value - 'a' + 10,
            >= (byte)'A' and <= (byte)'F' => value - 'A' + 10,
            _ => -1
        };
    }

    // Browser data URLs allow ASCII whitespace and omitted padding. Preserve malformed
    // partial padding so that the standard decoder rejects it.
    private static byte[] DecodeBase64(Span<byte> data)
    {
        var count = 0;
        foreach (var value in data)
        {
            if (value is not (9 or 10 or 12 or 13 or 32))
            {
                data[count++] = value;
            }
        }

        var text = Encoding.ASCII.GetString(data[..count]);
        if (count % 4 is 2 or 3 && !text.EndsWith('='))
        {
            text += count % 4 == 2 ? "==" : "=";
        }

        return Convert.FromBase64String(text);
    }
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
        var mount = app.AbsolutePath.TrimEnd('/');
        if (!ExportEngine.IsWithinExportBoundary(url, app) || url.UserInfo.Length != 0
            || (url.AbsolutePath != mount && !url.AbsolutePath.StartsWith(mount + "/", StringComparison.Ordinal)))
        {
            throw new InvalidOperationException("Social card request outside the configured export origin and app path.");
        }

        try
        {
            SocialCardPaths.ValidateTraversal(url.AbsolutePath, nameof(url));
        }
        catch (ArgumentException ex)
        {
            throw new InvalidOperationException("Unsafe path in a social card resource URL.", ex);
        }

        ExportEngine.TryGetAppRelativeRoute(url, app, out var route);
        return route;
    }

    /// <summary>Reads and audits one bounded response. Failed assets are fatal even when CSS has a fallback.</summary>
    internal async Task<CardResource> ReadAsync(Uri url, CancellationToken token)
    {
        Route(url);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add(RazorWireStaticExportRequest.HeaderName, RazorWireStaticExportRequest.HeaderValue);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        var status = (int)response.StatusCode;
        var noStore = response.Headers.CacheControl?.NoStore == true;
        if (status is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location)
        {
            var target = new Uri(url, location);
            Route(target);
            return new(status, "", target.AbsoluteUri, []) { NoStore = noStore };
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Social card resource '{url.AbsolutePath}' returned HTTP {status}.");
        }

        var body = await BoundedHttpBodyReader.ReadAsync(response.Content, SocialImageLimits.MaxImageBytes, token);
        var type = response.Content.Headers.ContentType;
        if (body.Truncated)
        {
            throw new InvalidOperationException($"Social card resource '{url.AbsolutePath}' exceeds 32 MiB.");
        }

        if (ExportAuthArtifactAuditor.IsTextArtifact(type?.MediaType, url.AbsolutePath))
        {
            ExportAuthArtifactAuditor.ValidateBoundedTextArtifactBytes(body.Bytes, "social card", url.AbsolutePath, token,
                declaredEncoding: ExportAuthArtifactAuditor.ResolveDeclaredEncoding(type?.CharSet));
        }

        return new(status, type?.ToString() ?? "application/octet-stream", null, body.Bytes)
        {
            NoStore = noStore,
            ContentSecurityPolicy = response.Headers.TryGetValues("Content-Security-Policy", out var policies)
                ? string.Join(", ", policies)
                : null
        };
    }
}
