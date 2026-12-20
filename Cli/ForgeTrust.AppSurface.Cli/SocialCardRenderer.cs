using System.Net;
using System.Text.Json;
using ForgeTrust.AppSurface.Core;
using ForgeTrust.RazorWire.Cli;
using Microsoft.Extensions.Logging;

namespace ForgeTrust.AppSurface.Cli;

/// <summary>
/// Lazily owns a single CDP browser for an export. A capture gets a fresh context and an isolated,
/// cookie-free view of the public app. No browser or disk lookup occurs for an empty job list.
/// </summary>
internal sealed class SocialCardRenderer(
    string baseUrl,
    string? browserPath,
    string outputPath,
    ILogger logger,
    string? cacheDirectory = null,
    HttpMessageHandler? handler = null) : IExportCardRenderer, IAsyncDisposable
{
    private readonly HttpClient _client = new(handler ?? new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.All
    });

    private CardBrowser? _browser;

    /// <inheritdoc />
    public async Task<byte[]> RenderAsync(ExportCardJob job, CancellationToken cancellationToken)
    {
        // Bound the uncompressed raster before allocating a Chrome surface or looking up a cache entry.
        if (job.Width > 16384 || job.Height > 16384 || (long)job.Width * job.Height > 16_777_216)
        {
            throw new InvalidOperationException("A social card may contain up to 16 megapixels with at most 16384 pixels per side.");
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        var token = deadline.Token;
        try
        {
            try
            {
                _browser ??= await CardBrowser.LaunchAsync(CardBrowser.Discover(browserPath), token, logger);
            }
            catch (InvalidOperationException ex)
            {
                throw new ExportValidationException([new ExportDiagnostic(CardBrowser.DiagnosticCode,
                    ex.Message.Replace(CardBrowser.DiagnosticCode + ": ", "", StringComparison.Ordinal), job.Image)]);
            }
            var version = await _browser.SendAsync("Browser.getVersion", new { }, null, token);
            var resources = new CardResources(new Uri(baseUrl), _client);
            var capture = new CardCapture(_browser, resources, job, logger);
            var directory = cacheDirectory ?? PathUtils.PathUnder(Environment.CurrentDirectory, "artifacts", "social-cards");
            if (CacheIsPublished(outputPath, directory))
            {
                // Never publish cache manifests alongside the exported assets.
                return (await capture.RunAsync([], token)).Png;
            }

            var cache = new SocialCardCache(directory, resources, logger);
            return await cache.GetOrCaptureAsync(job, version.GetRawText(), inputs => capture.RunAsync(inputs, token), token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Social card did not finish loading and rendering within 60 seconds.");
        }
    }

    /// <summary>
    /// Checks for a cache at or below the publish root. The output guards reject symlinks except
    /// for macOS system aliases. Normalize those and err on the side of bypassing a case-only match.
    /// </summary>
    internal static bool CacheIsPublished(string output, string cache)
    {
        static string DirectoryPrefix(string path)
        {
            var full = Path.GetFullPath(path).Normalize();
            if (!Path.EndsInDirectorySeparator(full))
            {
                full += Path.DirectorySeparatorChar;
            }

            if (OperatingSystem.IsMacOS() && (full.StartsWith("/tmp/", StringComparison.OrdinalIgnoreCase)
                || full.StartsWith("/var/", StringComparison.OrdinalIgnoreCase)))
            {
                return "/private" + full;
            }

            return full;
        }

        return DirectoryPrefix(cache).StartsWith(DirectoryPrefix(output), StringComparison.OrdinalIgnoreCase);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        if (_browser is not null)
        {
            await _browser.DisposeAsync();
        }
    }
}

/// <summary>Captures one static HTML document. All HTTP responses are supplied through CDP Fetch.</summary>
internal sealed class CardCapture(CardBrowser browser, CardResources resources, ExportCardJob job, ILogger logger)
{
    // Install the override as soon as the root exists, before style resolution. The observer runs at
    // the parser's microtask checkpoint. CSP disables author scripts, including inline event handlers.
    private const string Freeze = """
        document.addEventListener('securitypolicyviolation', event => {
          if (event.effectiveDirective.startsWith('style-src') && event.blockedURI === 'data')
            window.__appSurfaceCardCheckpoint('blocked-style');
        });
        const observer = new MutationObserver(() => {
          if (!document.documentElement) return;
          observer.disconnect();
          const style = document.createElement('style');
          // Important declarations in the first cascade layer outrank later author styles.
          style.textContent = '@layer { *, *::before, *::after, *::marker, *::first-letter, *::first-line { animation: none !important; transition: none !important; } }';
          document.documentElement.appendChild(style);
        });
        observer.observe(document, {childList: true});
        """;

    private const string Ready = """
        (async () => {
          // Inline !important animations outrank even the first stylesheet layer.
          for (const animation of document.getAnimations()) animation.cancel();
          await Promise.all(Array.from(document.images, img => {
            img.loading = 'eager';
            return img.decode();
          }));
          await document.fonts.ready;
          if (Array.from(document.fonts).some(f => f.status === 'error')) throw Error('Font failed to load');
          await new Promise(done => requestAnimationFrame(() => requestAnimationFrame(done)));
          // Promoting lazy images to eager can trigger attribute-dependent transitions.
          for (const animation of document.getAnimations()) animation.cancel();
          // Deliver a checkpoint through the same ordered CDP stream as intercepted requests.
          window.__appSurfaceCardCheckpoint('ready');
          return document.readyState === 'complete';
        })()
        """;

    // SVG href.baseVal is the attribute value, whereas the browser parses it as a URL.
    // In particular, URL parsing removes ASCII tabs and newlines from the scheme.
    private const string NormalizeUrl = """
        (value, base) => {
          if (!value) return '';
          try { return new URL(value, base).href; }
          catch { return ''; }
        }
        """;

    // A local() source may look like a custom font to CDP, yet loading it leaves no HTTP
    // fingerprint. Check parsed declarations including imports, even if fallback won this time.
    private const string PortableFonts = $$"""
        (() => {
          const normalizeUrl = {{NormalizeUrl}};
          if (document.querySelector('input,select,textarea,button,audio,video,progress,meter,details')) return false;
          // Embedded SVG can render system fonts outside the inspected DOM and bypass Fetch.
          if (Array.from(document.images).some(img => /^data:/i.test(normalizeUrl(img.currentSrc, img.baseURI)))) return false;
          for (const node of document.querySelectorAll('[style],svg image,svg feImage,svg use')) {
            if (/data:/i.test(node.style.cssText) || /^data:/i.test(normalizeUrl(node.href?.baseVal, node.baseURI))) return false;
          }
          const portable = rules => Array.from(rules).every(rule => {
            if (/data:/i.test(rule.cssText)) return false;
            if (rule instanceof CSSFontFaceRule) return !/local\(/i.test(rule.style.getPropertyValue('src'));
            if (rule instanceof CSSImportRule) return rule.styleSheet && portable(rule.styleSheet.cssRules);
            return !rule.cssRules || portable(rule.cssRules);
          });
          try { return Array.from(document.styleSheets).every(sheet => portable(sheet.cssRules)); }
          catch { return false; }
        })()
        """;

    // Data URLs bypass Fetch. Inspect the URLs Chrome actually resolves, including CSS on
    // pseudo-elements. Unknown CSS serialization fails closed when it contains a data URL.
    private const string EmbeddedImages = $$"""
        (() => {
          const normalizeUrl = {{NormalizeUrl}};
          const imageProperties = [
            'background-image', 'border-image-source', 'list-style-image', 'list-style-type',
            'mask-image', '-webkit-mask-image', '-webkit-mask-box-image-source', '-webkit-box-reflect',
            'content', 'cursor', 'shape-outside', 'clip-path', 'filter', 'fill', 'stroke',
            'marker-start', 'marker-mid', 'marker-end', 'offset-path'
          ];
          const urls = new Set();
          let length = 0;
          const add = (url, base = document.baseURI) => {
            url = normalizeUrl(url, base);
            if (!/^data:/i.test(url) || urls.has(url)) return;
            length += url.length;
            if (urls.size >= 256 || length > 48 * 1024 * 1024) throw Error('Embedded images exceed audit limit');
            urls.add(url);
          };
          const css = value => {
            if (!/url\(|data:/i.test(value)) return;
            const rest = value.replace(/url\("((?:\\[\s\S]|[^"\\])*)"\)/gi, (_, raw) => {
              const url = raw.replace(/\\([0-9a-fA-F]{1,6}[ \t\r\n\f]?|[\s\S])/g, (_, escape) => {
                if (!/^[0-9a-fA-F]/.test(escape)) return escape;
                const point = parseInt(escape.trim(), 16);
                return point && point <= 0x10ffff && !(point >= 0xd800 && point <= 0xdfff)
                  ? String.fromCodePoint(point) : '\ufffd';
              });
              add(url);
              return '';
            });
            if (/data:/i.test(rest)) throw Error('Unverified CSS data URL');
          };
          const elements = document.querySelectorAll('*');
          if (elements.length > 65536) throw Error('Document exceeds image audit limit');
          for (const element of elements) {
            if (element instanceof HTMLImageElement) add(element.currentSrc || element.src, element.baseURI);
            else if (element instanceof HTMLInputElement && element.type === 'image') add(element.src, element.baseURI);
            else if (element instanceof HTMLVideoElement) add(element.poster, element.baseURI);
            else if (element.namespaceURI === 'http://www.w3.org/2000/svg'
              && ['image', 'feImage', 'use'].includes(element.localName)) add(element.href?.baseVal, element.baseURI);
            for (const pseudo of [null, '::before', '::after', '::marker', '::first-letter', '::first-line', '::placeholder', '::file-selector-button']) {
              const style = getComputedStyle(element, pseudo);
              for (const property of imageProperties) css(style.getPropertyValue(property));
            }
          }
          return Array.from(urls);
        })()
        """;

    // Decode bytes in a separate about:blank target in the same restricted browser context.
    // The page's CSP and author DOM cannot affect this target, and it performs no HTTP requests.
    private const string DecodeImage = """
        (async (data, type) => {
          const raw = atob(data);
          const bytes = new Uint8Array(raw.length);
          for (let i = 0; i < raw.length; i++) bytes[i] = raw.charCodeAt(i);
          const blob = new Blob([bytes], {type});
          // A background target may suspend HTML image decoding until its next paint.
          // Bitmap decoding needs no visible frame. SVGs can omit intrinsic dimensions.
          if (!/^image\/svg\+xml/i.test(type)) {
            const bitmap = await createImageBitmap(blob);
            try { return bitmap.width > 0 && bitmap.height > 0; }
            finally { bitmap.close(); }
          }
          const url = URL.createObjectURL(blob);
          try {
            const image = new Image();
            image.src = url;
            await image.decode();
            return image.naturalWidth > 0 && image.naturalHeight > 0;
          } catch { return false; }
          finally { URL.revokeObjectURL(url); }
        })
        """;

    private string? _session;
    private string? _contextId;
    private string? _decoderSession;
    private readonly SemaphoreSlim _decoderGate = new(1);
    private readonly HashSet<string> _decodedImages = new(StringComparer.Ordinal);
    private bool _cacheable = true;
    private readonly TaskCompletionSource<(string Frame, string Loader)> _loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _settled = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Disposes the context independently of the caller's deadline even if navigation fails.</summary>
    internal async Task<(byte[] Png, bool Cacheable)> RunAsync(Dictionary<string, string> inputs, CancellationToken token)
    {
        // Fail closed if a browser feature attempts to use a network channel outside Fetch interception.
        var context = await browser.SendAsync("Target.createBrowserContext",
            new { proxyServer = "http://127.0.0.1:0", proxyBypassList = "<-loopback>", disposeOnDetach = true }, null, token);
        var browserContextId = context.GetProperty("browserContextId").GetString();
        _contextId = browserContextId;
        var captured = false;
        try
        {
            var target = await browser.SendAsync("Target.createTarget", new { url = "about:blank", browserContextId }, null, token);
            var attached = await browser.SendAsync("Target.attachToTarget",
                new { targetId = target.GetProperty("targetId"), flatten = true }, null, token);
            _session = attached.GetProperty("sessionId").GetString();
            await SendAsync("Page.enable", new { }, token);
            await SendAsync("Page.setLifecycleEventsEnabled", new { enabled = true }, token);
            await SendAsync("Runtime.enable", new { }, token);
            await SendAsync("Runtime.addBinding", new { name = "__appSurfaceCardCheckpoint" }, token);
            await SendAsync("Network.enable", new { }, token);
            await SendAsync("Fetch.enable", new { }, token);
            await SendAsync("Emulation.setDeviceMetricsOverride",
                new { width = job.Width, height = job.Height, deviceScaleFactor = 1, mobile = false }, token);
            await SendAsync("Emulation.setEmulatedMedia", new
            {
                media = "screen",
                features = new[]
                {
                    new { name = "prefers-color-scheme", value = "light" },
                    new { name = "prefers-reduced-motion", value = "reduce" },
                    new { name = "prefers-contrast", value = "no-preference" },
                    new { name = "forced-colors", value = "none" }
                }
            }, token);
            await SendAsync("Page.addScriptToEvaluateOnNewDocument", new { source = Freeze }, token);

            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            var events = HandleEventsAsync(inputs, stop.Token, token);
            var render = ScreenshotAsync(stop.Token);
            try
            {
                await await Task.WhenAny(events, render);
                var png = await render;
                // Do not publish until all events through the screenshot have been processed.
                await events;
                captured = true;
                return (png, _cacheable);
            }
            finally
            {
                await stop.CancelAsync();
                await Task.WhenAll(events, render).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                await browser.SendAsync("Target.disposeBrowserContext", new { browserContextId }, null, cleanup.Token);
            }
            catch (Exception ex) when (!captured && ex is (OperationCanceledException or InvalidOperationException or IOException or System.Net.WebSockets.WebSocketException))
            {
                // Preserve the original capture error. On success, fail the export instead of reusing
                // a browser with an unconfirmed context. disposeOnDetach remains the final fallback.
                logger.LogWarning(ex, "Could not confirm disposal of the social card browser context.");
            }
        }
    }

    /// <summary>Drives the page while the event loop supplies the document and its subresources.</summary>
    private async Task<byte[]> ScreenshotAsync(CancellationToken token)
    {
        var navigation = await SendAsync("Page.navigate", new { url = resources.Resolve(job.Source).AbsoluteUri }, token);
        if (navigation.TryGetProperty("errorText", out var error))
        {
            throw new InvalidOperationException($"Card navigation failed: {error}");
        }

        // Events can arrive before the command response. Check both identities once both
        // sides have completed, without blocking the event loop that fulfills HTTP requests.
        if (await _loaded.Task.WaitAsync(token) != DocumentId(navigation))
        {
            throw new InvalidOperationException("Card navigation loaded a different document.");
        }

        var ready = await SendAsync("Runtime.evaluate", new { expression = Ready, awaitPromise = true, returnByValue = true }, token);
        if (ready.TryGetProperty("exceptionDetails", out _) || !ready.GetProperty("result").GetProperty("value").GetBoolean())
        {
            throw new InvalidOperationException("Card readiness failed. Check for broken images and fonts.");
        }

        await _settled.Task.WaitAsync(token);
        await AuditEmbeddedImagesAsync(token);
        var portable = await FontsArePortableAsync(token);
        var result = await SendAsync("Page.captureScreenshot", new
        {
            format = "png",
            clip = new { x = 0, y = 0, width = job.Width, height = job.Height, scale = 1 }
        }, token);
        await SendAsync("Runtime.evaluate", new { expression = "window.__appSurfaceCardCheckpoint('captured')" }, token);
        if (!portable)
        {
            _cacheable = false;
        }

        return result.GetProperty("data").GetBytesFromBase64();
    }

    /// <summary>Audits data images that bypass Fetch, including URLs resolved from CSS.</summary>
    private async Task AuditEmbeddedImagesAsync(CancellationToken token)
    {
        // The flattened snapshot also includes closed declarative roots, which are invisible
        // to page JavaScript. Only browser-owned shadow trees may bypass the DOM walk.
        var snapshot = await SendAsync("DOMSnapshot.captureSnapshot", new { computedStyles = Array.Empty<string>() }, token);
        var nodes = snapshot.GetProperty("documents")[0].GetProperty("nodes");
        if (nodes.TryGetProperty("shadowRootType", out var roots))
        {
            var strings = snapshot.GetProperty("strings");
            foreach (var value in roots.GetProperty("value").EnumerateArray())
            {
                if (strings[value.GetInt32()].GetString() is "open" or "closed")
                {
                    throw new InvalidOperationException("Social cards cannot audit images in author shadow trees.");
                }
            }
        }

        var result = await SendAsync("Runtime.evaluate", new { expression = EmbeddedImages, returnByValue = true }, token);
        if (result.TryGetProperty("exceptionDetails", out _) ||
            !result.GetProperty("result").TryGetProperty("value", out var urls) || urls.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException("Could not audit embedded card images.");
        }

        foreach (var url in urls.EnumerateArray())
        {
            _cacheable = false;
            var resource = CardResource.FromDataImage(url.GetString()!);
            resource.AuditImage("embedded image", token);
            await DecodeImageAsync(resource, "embedded image", token);
        }
    }

    /// <summary>
    /// Uses Chrome's image decoder on the exact bytes being served. CSS backgrounds have no
    /// HTMLImageElement to decode, and a successful HTTP response alone does not imply a usable image.
    /// </summary>
    private async Task DecodeImageAsync(CardResource resource, string route, CancellationToken token)
    {
        await _decoderGate.WaitAsync(token);
        try
        {
            var fingerprint = resource.Fingerprint;
            if (_decodedImages.Contains(fingerprint))
            {
                return;
            }

            if (_decoderSession is null)
            {
                var target = await browser.SendAsync("Target.createTarget",
                    new { url = "about:blank", browserContextId = _contextId, background = true }, null, token);
                var attached = await browser.SendAsync("Target.attachToTarget",
                    new { targetId = target.GetProperty("targetId"), flatten = true }, null, token);
                _decoderSession = attached.GetProperty("sessionId").GetString();
            }

            var expression = DecodeImage + "(" + JsonSerializer.Serialize(Convert.ToBase64String(resource.Body))
                + "," + JsonSerializer.Serialize(resource.ContentType) + ")";
            var result = await browser.SendAsync("Runtime.evaluate",
                new { expression, awaitPromise = true, returnByValue = true }, _decoderSession, token);
            if (result.TryGetProperty("exceptionDetails", out _) ||
                !result.GetProperty("result").TryGetProperty("value", out var decoded) || decoded.ValueKind != JsonValueKind.True)
            {
                throw new InvalidOperationException($"Card image failed to decode: {route}.");
            }

            _decodedImages.Add(fingerprint);
        }
        finally
        {
            _decoderGate.Release();
        }
    }

    /// <summary>Rejects reuse if any rendered glyph depends on an untracked local font, including fallback glyphs.</summary>
    private async Task<bool> FontsArePortableAsync(CancellationToken token)
    {
        var check = await SendAsync("Runtime.evaluate", new { expression = PortableFonts, returnByValue = true }, token);
        if (!check.GetProperty("result").TryGetProperty("value", out var portable) || portable.ValueKind != JsonValueKind.True)
        {
            return false;
        }

        await SendAsync("DOM.enable", new { }, token);
        await SendAsync("CSS.enable", new { }, token);
        // Each level adds a children array and a node object to the CDP reply. Stay below
        // the JSON reader's depth limit. A partial tree cannot establish font portability.
        var document = await SendAsync("DOM.getDocument", new { depth = 20 }, token);
        return await CheckNodeAsync(document.GetProperty("root"));

        async Task<bool> CheckNodeAsync(JsonElement node)
        {
            if (node.TryGetProperty("pseudoElements", out _) || node.TryGetProperty("shadowRoots", out _))
            {
                return false;
            }

            if (node.TryGetProperty("childNodeCount", out var count) && count.GetInt32() > 0
                && !node.TryGetProperty("children", out _))
            {
                return false;
            }

            if (node.TryGetProperty("children", out var children))
            {
                foreach (var child in children.EnumerateArray())
                {
                    if (child.GetProperty("nodeType").GetInt32() == 3)
                    {
                        var fonts = await SendAsync("CSS.getPlatformFontsForNode", new { nodeId = node.GetProperty("nodeId") }, token);
                        if (fonts.GetProperty("fonts").EnumerateArray().Any(f => !f.GetProperty("isCustomFont").GetBoolean()))
                        {
                            return false;
                        }
                    }
                    else if (!await CheckNodeAsync(child))
                    {
                        return false;
                    }
                }
            }

            return true;
        }
    }

    private static (string Frame, string Loader) DocumentId(JsonElement data)
        => (data.GetProperty("frameId").GetString()!, data.GetProperty("loaderId").GetString()!);

    /// <summary>Handles paused requests concurrently with navigation. Any failure aborts the entire capture.</summary>
    private async Task HandleEventsAsync(Dictionary<string, string> inputs, CancellationToken stop, CancellationToken deadline)
    {
        var pending = new HashSet<string>(StringComparer.Ordinal);
        (string Frame, string Loader)? document = null;
        var ready = false;
        await foreach (var message in browser.Events.ReadAllAsync(stop))
        {
            if (!message.TryGetProperty("sessionId", out var session) || session.GetString() != _session)
            {
                continue;
            }

            message.TryGetProperty("params", out var data);
            switch (message.GetProperty("method").GetString())
            {
                case "Fetch.requestPaused":
                    // Stopping this event loop after a screenshot must not cancel an in-flight socket
                    // write and abort the shared CDP connection. The original render deadline still applies.
                    stop.ThrowIfCancellationRequested();
                    await FulfillAsync(data, inputs, deadline);
                    break;
                case "Page.lifecycleEvent" when data.GetProperty("name").GetString() == "load":
                    // Ignore the initial about:blank document. Redirects keep the same loader.
                    if (document is { } current && DocumentId(data) == current)
                    {
                        _loaded.TrySetResult(current);
                    }
                    break;
                case "Runtime.bindingCalled" when data.GetProperty("name").GetString() == "__appSurfaceCardCheckpoint":
                    if (data.GetProperty("payload").GetString() == "blocked-style")
                    {
                        throw new InvalidOperationException("Embedded data stylesheets cannot be audited. Serve CSS from the app.");
                    }

                    if (data.GetProperty("payload").GetString() == "captured")
                    {
                        return;
                    }

                    ready = true;
                    break;
                case "Network.requestWillBeSent":
                    var kind = data.TryGetProperty("type", out var type) ? type.GetString() : null;
                    if (kind == "Document")
                    {
                        var requested = DocumentId(data);
                        if (document is not null && document != requested)
                        {
                            throw new InvalidOperationException("Card navigation changed during capture.");
                        }

                        document = requested;
                    }
                    else if (kind is "Font" or "Image" or "Stylesheet")
                    {
                        if (_settled.Task.IsCompleted)
                        {
                            throw new InvalidOperationException("A card asset started loading after layout settled.");
                        }

                        pending.Add(data.GetProperty("requestId").GetString()!);
                    }

                    break;
                case "Network.loadingFinished":
                    pending.Remove(data.GetProperty("requestId").GetString()!);
                    break;
                case "Network.loadingFailed" when data.GetProperty("type").GetString() is "Font" or "Image" or "Stylesheet":
                    throw new InvalidOperationException($"Card asset failed to load: {data.GetProperty("errorText")}");
            }

            if (ready && pending.Count == 0)
            {
                _settled.TrySetResult();
            }
        }

        throw new InvalidOperationException("Browser closed before capture completed.");
    }

    /// <summary>Fulfills a browser request locally without forwarding cookies, script execution or speculative headers.</summary>
    private async Task FulfillAsync(JsonElement data, Dictionary<string, string> inputs, CancellationToken token)
    {
        var requestId = data.GetProperty("requestId");
        var url = new Uri(data.GetProperty("request").GetProperty("url").GetString()!);
        var kind = data.GetProperty("resourceType").GetString();
        if (kind == "Other" && url.AbsolutePath == "/favicon.ico")
        {
            await SendAsync("Fetch.fulfillRequest", new { requestId, responseCode = 204 }, token);
            return;
        }

        var route = resources.Route(url);
        var resource = await resources.ReadAsync(url, token);
        // A redirect is checked when its final response is fulfilled. Reject HTML fallbacks
        // even when Chrome would ignore them. The cache key includes this module's version ID.
        if (resource.Location is null && kind == "Stylesheet"
            && !resource.ContentType.Split(';')[0].Trim().Equals("text/css", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Card stylesheet must return text/css: {url.AbsolutePath}.");
        }

        var image = kind == "Image" || resource.ContentType.TrimStart().StartsWith("image/", StringComparison.OrdinalIgnoreCase)
            || url.AbsolutePath.EndsWith(".svg", StringComparison.OrdinalIgnoreCase);
        if (resource.Location is null && image)
        {
            resource.AuditImage(url.AbsolutePath, token);
            await DecodeImageAsync(resource, url.AbsolutePath, token);
        }

        if (resource.NoStore || (resource.Location is null && !resource.HasPortableImageContent(image)))
        {
            _cacheable = false;
        }
        if (inputs.TryGetValue(route, out var previous) && previous != resource.Fingerprint)
        {
            _cacheable = false;
        }

        inputs[route] = resource.Fingerprint;
        var headers = new Dictionary<string, string> { ["Content-Type"] = resource.ContentType };
        if (resource.Location != null)
        {
            headers["Location"] = resource.Location;
        }
        else if (kind == "Document")
        {
            if (!resource.ContentType.Split(';')[0].Trim().Equals("text/html", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("The social card source must return HTML.");
            }

            // A comma-separated list enforces each policy independently. In particular an
            // application policy cannot enable scripts or unaudited data: stylesheets.
            const string restrictions = "script-src 'none'; style-src 'self' 'unsafe-inline'; object-src 'none'; frame-src 'none'; connect-src 'none'; worker-src 'none'; form-action 'none'";
            headers["Content-Security-Policy"] = resource.ContentSecurityPolicy is { Length: > 0 } policy
                ? policy + ", " + restrictions
                : restrictions;
        }

        await SendAsync("Fetch.fulfillRequest", new
        {
            requestId,
            responseCode = resource.Status,
            responseHeaders = headers.Select(pair => new { name = pair.Key, value = pair.Value }),
            body = resource.Body
        }, token);
    }

    private Task<JsonElement> SendAsync(string method, object parameters, CancellationToken token)
        => browser.SendAsync(method, parameters, _session, token);
}
