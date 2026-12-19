# Design: #999 Social cards in `appsurface export`

Repo: forge-trust/AppSurface
Issue: [#999](https://github.com/forge-trust/AppSurface/issues/999)
Status: DRAFT, for review
Base: `origin/main` at 516199df
Surface: [`appsurface export`](../../Cli/ForgeTrust.AppSurface.Cli/README.md) and
[`ForgeTrust.AppSurface.Web`](../../Web/ForgeTrust.AppSurface.Web/README.md). Not
[`razorwire export`](../../Web/ForgeTrust.RazorWire.Cli/README.md).

## Problem Statement

A link to an AppSurface site posted in Slack, iMessage, LinkedIn or X unfurls from the page's Open Graph tags. The
image is what people notice, and every exported site so far has had to invent its own way of making one:

- **atldmg.com** has an unlinked `/social-card` page made only for the image. Its README says to run the site, take a
  screenshot with headless Chrome at 1200 × 630 by hand, and commit the result as `wwwroot/img/social-card.png`.
  Because the exporter does not follow `og:image`, the site also lists `/img/social-card.png` in `export-seeds.txt`.
- **dealer.appsurface.dev** (forge-trust/dealer-surface) writes a `social-card.html` page from a Node script, and its
  Pages build screenshots it with whatever Chrome it can find, ships `og.png`, and deletes the page. Its dealer sites,
  which are AppSurface exports, have no `og:image` at all.

Both get the same parts wrong or leave them out:

1. **The image is a build product, not a source file.** A committed PNG goes stale when its numbers, copy or design
   change, and nothing notices.
2. **`og:image` must be an absolute URL.** Slack and Facebook ignore relative ones. The exporter already rewrites
   `og:url` and `twitter:url` to `--public-origin` (`ExportEngine.ApplyPublicOriginRewrites`), but not `og:image` or
   `twitter:image`.
3. **The exporter does not see the image.** `ExportReferenceProcessor` follows `a`, `link`, `script`, `img`, `srcset`,
   `turbo-frame` and CSS `url()`, not `meta` tags, so an `og:image` path is never crawled or validated.
4. **The card page must not ship.** It exists only to be photographed.
5. **The screenshot has to be repeatable:** an exact size, with fonts loaded, taken after the page has settled.

## Constraints

- **`appsurface export` is the product surface.** `razorwire export` is being retired, and its tool package is already
  `do_not_publish` ([#171](https://github.com/forge-trust/AppSurface/issues/171)). Only `AppSurfaceExportCommand`
  enables image discovery, rewriting and rendering in the shared `ExportEngine` through `ExportContext`.
  The only change for `razorwire export` is a diagnostic rejecting the new marker.
- **The app stays browser-free.** Rendering happens at export time in the CLI. The running app only serves HTML.
- **Keep the tool package small.** `Microsoft.Playwright` is already pinned in `Directory.Packages.props`, but only for
  tests. Its .NET package carries a Node driver per platform, so adding it to the CLI tool is a real size cost.
- **Builds must be repeatable on CI.** GitHub's `ubuntu-latest` has Chrome but none of macOS's fonts.
- **Validation stays strict.** The export already fails on broken references. An `og:image` pointing at nothing should
  fail the same way.

## Approaches Considered

**A. Document the pattern.** A guide that says "make a card page, screenshot it, add the PNG to your seeds." This is
what atldmg does today. It costs nothing to build, and every site keeps all five problems.

**B. A deployment-extras entry.** Let the `--publish-root-extras` YAML say "render route X to file Y." It reuses an
existing manifest, but the card is then declared in deploy config rather than next to the page that uses it, and it
cannot grow into one card per page.

**C. Declared in the page, rendered by the exporter (recommended).** The page's `<head>` says what its card is. The
exporter finds that while crawling, renders the card route to the image path, absolutizes the URL, validates it, and
leaves the card page out of the output. One card for the whole site and one card per page work the same way.

## Recommended Approach

### 1. Declaring a card (`ForgeTrust.AppSurface.Web`)

A tag helper in the layout's `<head>`, modeled on
[`AppSurfacePwaHeadTagHelper`](../../Web/ForgeTrust.AppSurface.Web/TagHelpers/AppSurfacePwaHeadTagHelper.cs):

```cshtml
<appsurface-social-card source="/social-card" image="/og.png"
                        alt="Performance is standard. 672 requests down to 70." />
```

It marks the image with its source route and marks the helper's `twitter:card` so the exporter can
distinguish it from a hand-written tag. Both markers are removed on export.

```html
<meta property="og:image" content="/og.png" data-appsurface-card-source="/social-card">
<meta property="og:image:width" content="1200">
<meta property="og:image:height" content="630">
<meta property="og:image:alt" content="Performance is standard. 672 requests down to 70.">
<meta name="twitter:card" content="summary_large_image" data-appsurface-card>
<meta name="twitter:image" content="/og.png">
```

- `source` and `image` are required app-relative paths. After route substitution, reject external URLs,
  traversal and image paths that include a query or fragment or lack a `.png` extension. Validate the
  rendered markup too, since a page can declare the marker without the helper.
- The exporter reads `width` and `height` from `og:image:width` and `og:image:height`. Both the helper and
  exporter default missing values to 1200 and 630 respectively. Reject conflicting values and dimensions
  that aren't positive integers in CSS pixels.
- A card page is an ordinary MVC view or Razor page that the app owns. It should set `<meta name="robots"
  content="noindex">`. The tag helper does not create the page.
- **One card per page** uses route values. For example, on the vehicle page:
  `source="/inventory/{slug}/card" image="/inventory/{slug}/og.png"`. The tag helper fills in the values from the
  current route. See [Phase 3](#phases).
- **In development**, `/social-card` is a normal page you design against. `/og.png` does not exist until export.
  `appsurface export` is the only renderer. A separate preview command is listed under Open Questions.

### 2. Processing the page head during the crawl

Inspect the original `<head>` on ordinary pages and the conventional `404.html` page. If it contains the
source marker, `razorwire export` fails immediately with "Social cards need `appsurface export`."

`appsurface export` uses the same sequence in CDN and hybrid mode. Hybrid mode writes HTML during the
crawl, so waiting until the PNG exists would be too late to update the page.

Match companion tags by normalized image path, even if they precede the marker. For unmarked absolute
URLs under the crawl base or `--public-origin`, use the corresponding local path. Leave other unmarked
external URLs alone.

1. **Apply the opt-out.** With `--skip-social-cards`, remove the marked card's `og:image`, its properties
   (including `og:image:secure_url`), the matching `twitter:image` and the marked `twitter:card`. Log a warning.
   The skipped card creates no job and triggers no browser lookup or cache access. Continue processing
   unrelated static images.
2. **Record card jobs.** Each remaining marked `og:image` supplies a source route, image path and size.
   Fail with a diagnostic if two pages specify different sources or sizes for the same path. Export the
   source page only if independently linked or seeded.
3. **Collect image references.** In
   [`ExportReferenceProcessor`](../../Web/ForgeTrust.RazorWire.Cli/ExportReferenceProcessor.cs), use
   `ExportReferenceKind.MetaImage` with the [static asset role](../../Web/ForgeTrust.RazorWire.Cli/ExportReference.cs)
   for `meta[property="og:image"]`, `meta[property="og:image:secure_url"]` and `meta[name="twitter:image"]`.
   Keep references to declared images for validation without queuing a fetch. Crawl other local images from
   the app like an `img src`.
4. **Prepare the HTML.** Once local paths are recorded, use
   [`ApplyPublicOriginRewrites`](../../Web/ForgeTrust.RazorWire.Cli/ExportEngine.cs) to rewrite all three image tags.
   Without `--public-origin`, keep local URLs relative and log `RWEXPORT-CARD-002` because link previews may
   omit the image. Strip `data-appsurface-card-source` and `data-appsurface-card` before writing HTML.

### 3. Rendering (`AppSurface.Cli`, behind an engine hook)

`AppSurfaceExportCommand` supplies the engine's `IExportCardRenderer`, a Chrome DevTools Protocol (CDP)
client that uses a WebSocket and adds no packages. After the crawl and before validation, process each
unique job once. Starting in [Phase 3](#phases), a verified cache hit can supply the PNG.

**Once per export.** Skip browser setup if no jobs remain after opt-out. Otherwise check
`--browser-path`, the `APPSURFACE_BROWSER` environment variable, the usual install locations for Chrome,
Chromium and Edge on the current platform, then `PATH`. If none is found, fail with `RWEXPORT-CARD-001`,
which names those options.

For the first capture, launch a browser with `--headless=new --remote-debugging-port=0` and a temporary
`--user-data-dir`. Reuse the process across captures. Close it and remove its temporary profile on success,
failure or cancellation.

**For each capture.** Resolve the source against the crawl base URL, including its app path. Apply the
[export boundary](../../Cli/ForgeTrust.AppSurface.Cli/README.md#appsurface-export) to navigation, redirects
and asset requests. Reject requests outside that origin or app path before sending them.

1. Create a fresh browser context and set the viewport to the card size at device scale 1.
2. Block page-authored scripts while allowing the renderer's own readiness checks. Suppress CSS animations
   and transitions before the first paint, including on pseudo-elements. Navigate to the card page and
   use the underlying static styles.
3. Wait for `load`, image decoding, `document.fonts.ready` and two animation frames for layout to settle.
   Check for failed font and image loads explicitly. Fail on a missing page, failed asset or timeout.
4. Run `Page.captureScreenshot` with a clip of exactly the card size. Dispose the context even if capture fails.

Authors must supply static content. Replace animated media with stills and supply fixed values for clocks,
random data and other time-dependent content.

### 4. Registering the PNG (`ExportEngine`)

Apply path and collision checks before writing. Fail if another artifact owns the image path. For both fresh
renders and cache hits, verify the PNG and its dimensions, then write it at the declared path. A failed render
or write fails the export.

Before `ValidateExport`, register the PNG's URL in `ArtifactUrls` and its success in `RouteOutcomes`, replacing
any earlier miss (for example, a seed fetched `/og.png` and got a 404). All references now validate against
the generated file in both CDN and hybrid mode.

## Success Criteria

- **atldmg.com:** delete `wwwroot/img/social-card.png` and the `/img/social-card.png` seed, add the tag helper, and
  get the same image on every export.
- **DealerSurface:** each dealer site gets a home-page card from `dealer.json`. When the comparison hub moves into the
  app, the screenshot step in `scripts/build-pages.mjs` goes away.
- With `--public-origin`, the card's image URLs are absolute and point to the exported PNG.
- The card's HTML stays out of the output unless independently linked or seeded.
- Two uncached exports with identical static inputs, browser and fonts on the same machine produce byte-identical PNGs.
- With a declared card and no browser, the export fails with `RWEXPORT-CARD-001` unless `--skip-social-cards` is set.
  The crawl may already have written assets or hybrid pages. Leave the output directory in place on failure.
  Use a fresh directory for each export and publish it only after a successful exit.

## Test Plan

- **Unit tests:**
  - `ExportReferenceProcessor`: `MetaImage` references, card-job extraction, conflicting jobs, marker removal.
  - `ApplyPublicOriginRewrites` handles all three image tags and warns when no origin is given.
  - Resolve a public-origin image locally, leave an external image untouched and verify that
    `razorwire export` ignores unmarked image metadata.
  - Check missing, invalid and conflicting dimensions in hand-written markup.
  - Reject an external image or escaped path in both helper inputs and hand-written markers.
  - Tag helper output, including route-value substitution in Phase 3.
- **Engine tests with a fake renderer:**
  - Check rewritten image URLs and marker removal on both an ordinary page and `404.html` in CDN and hybrid mode.
  - Render each unique job once, even when `twitter:image` precedes the marker.
  - In CDN and hybrid mode, seed `/og.png` to return 404. With `--public-origin`, assert that both absolute
    image URLs resolve to the generated PNG. A failed render, invalid PNG or conflicting static file must fail.
  - With no browser, check `RWEXPORT-CARD-001`. Repeat with `--skip-social-cards` and assert no job, PNG, marker,
    helper metadata or dangling reference. Preserve a hand-written `twitter:card`. A missing unrelated static
    image must still fail validation.
  - Exclude the card page unless linked or seeded separately.
  - Reject the source marker under `razorwire export` before writing the page.
  - **Phase 3 cache.** Reuse an unchanged card and validate its PNG. Change only a stylesheet, font or image
    at the same URL in separate runs and assert a new render each time. A dependency that cannot be
    fingerprinted also forces a render.
- **Integration test with real Chrome**, matching the existing Playwright-gated tests' skip rules:
  - Export the [brochure starter](../../examples/razorwire-brochure-starter/README.md) with a card.
  - Assert the PNG is 1200 × 630.
  - Animate a block's color and add a script that changes its text on a timer. Export twice without the cache.
    Assert the static color, unchanged text and byte-identical PNGs.
  - Reject an off-origin redirect and a missing font instead of capturing a fallback page or layout.
  - Capture two cards in one browser and verify that the second starts with a clean context.
- **CI:** run the integration test on `ubuntu-latest` to prove browser discovery and font settling there.

## Phases

1. **Fix `og:image` handling.** Crawl and validate `og:image`, and absolutize it against `--public-origin`. Small, and
   useful even to sites that keep a committed image.
2. **One card for the whole site.** The tag helper, card jobs, the CDP renderer, browser discovery, diagnostics, docs.
3. **One card per page.** Add route-value templates and a render cache under `artifacts/`. Key each PNG by
   source route, HTML bytes, dimensions, browser and renderer versions, and the URLs and content hashes of every
   rendering dependency. Record the resources used during capture, including imported stylesheets, web fonts and
   CSS background images. Before reuse, recheck those dependencies against the current app. If any input changed
   or the complete set cannot be verified (for example, a system font has no known fingerprint), render again.
   Avoid per-request values in card markup. Even a new nonce changes the HTML and forces a render.

## Decisions for Review

1. **CDP client or Playwright?**
   - CDP: no added package size, and needs an installed Chrome.
   - Playwright: steadier API and can download a pinned Chromium (`appsurface browsers install`), but brings its Node
     driver into the tool.
   - Recommendation: CDP now. Revisit if the first CI runs show the results drift between machines.
2. **Should the engine move?** If `razorwire export` is retiring, should `ExportEngine` move out of
   `ForgeTrust.RazorWire.Cli` as part of that, with the renderer then living beside it? Is the hook interface only a
   stopgap?
3. **Fonts.** Recommend that card pages use web fonts the app ships, and document that system fonts render differently
   on Linux CI. An alternative is a warning when the computed font differs from the first font in the declared
   `font-family`. That is more work and may be noisy.
4. **Failure default.** The design and tests assume a declared card must render successfully. Should the
   exporter ever warn and drop the tags instead, beyond the explicit `--skip-social-cards` opt-out?

## Not in Scope

- Rendering images in the running app (`/og.png` served live). It would put a browser in production.
- Image formats other than PNG, and multiple images per page.
- A card designer or templates shipped by AppSurface. The app owns its card page.
- [`appsurface docs export`](../../Cli/ForgeTrust.AppSurface.Cli/README.md#appsurface-docs-export).
  Exact docs archives have their own file manifest.

## Open Questions

- Should `appsurface social-card render --url http://localhost:5100/social-card -o og.png` exist, for designing a
  card without a full export?
- Should a declared card also set `og:title` and `og:description` from the page's `<title>` and meta description, or
  stay limited to the image?
