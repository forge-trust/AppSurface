namespace ForgeTrust.AppSurface.Cli;

/// <summary>JavaScript expressions evaluated through DevTools during a single card capture.</summary>
internal static class CardCaptureScripts
{
    // Install the override as soon as the root exists, before style resolution. The observer runs at
    // the parser's microtask checkpoint. CSP disables author scripts, including inline event handlers.
    /// <summary>Freezes animation and reports blocked stylesheet loads before author styles apply.</summary>
    internal const string Freeze = """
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

    /// <summary>Waits for fonts, images and layout, then emits a readiness checkpoint.</summary>
    internal const string Ready = """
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
    /// <summary>Checks whether rendered fonts and CSS can be revalidated for cache reuse.</summary>
    internal const string PortableFonts = $$"""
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
    /// <summary>Collects data images from the DOM and computed styles for the image audit.</summary>
    internal const string EmbeddedImages = $$"""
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
    /// <summary>Decodes one supplied image in an isolated browser target.</summary>
    internal const string DecodeImage = """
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

    /// <summary>Marks the end of capture on the same ordered event stream as intercepted requests.</summary>
    internal const string Captured = "window.__appSurfaceCardCheckpoint('captured')";
}
