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
  screenshot with headless Chrome at 1200 × 630 by hand, and commit the result as `wwwroot/img/social-card.png`. Because
  the exporter does not follow `og:image`, `/img/social-card.png` also has to be added to `export-seeds.txt` by hand.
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
  `do_not_publish` ([#171](https://github.com/forge-trust/AppSurface/issues/171)). New options and behavior go on `appsurface export` only. The shared engine still lives in
  `Web/ForgeTrust.RazorWire.Cli` (`ExportEngine`, `ExportContext`), which `AppSurfaceExportCommand` calls.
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

It writes ordinary tags plus one marker the exporter reads and then removes:

```html
<meta property="og:image" content="/og.png" data-appsurface-card-source="/social-card">
<meta property="og:image:width" content="1200">
<meta property="og:image:height" content="630">
<meta property="og:image:alt" content="Performance is standard. 672 requests down to 70.">
<meta name="twitter:card" content="summary_large_image">
<meta name="twitter:image" content="/og.png">
```

- `width` and `height` default to 1200 and 630.
- A card page is an ordinary MVC view or Razor page that the app owns. It should set `<meta name="robots"
  content="noindex">`. The tag helper does not create the page.
- **One card per page** uses route values. For example, on the vehicle page:
  `source="/inventory/{slug}/card" image="/inventory/{slug}/og.png"`. The tag helper fills in the values from the
  current route. Phase 2 (see below).
- **In development**, `/social-card` is a normal page you design against. `/og.png` does not exist until export.
  `appsurface export` is the only renderer. A separate preview command is listed under Open Questions.

### 2. Finding cards (`ExportReferenceProcessor`)

- Add `ExportReferenceKind.MetaImage` for `meta[property=og:image]`, `meta[name=twitter:image]` and
  `meta[property=og:image:secure_url]`. This alone fixes atldmg's hand-added seed: a plain `og:image` pointing at a
  static file is now crawled and validated like an `img src`.
- When the tag carries `data-appsurface-card-source`, record a **card job**: source route → image path, size. Do not
  enqueue the source route as a page artifact. If the same source route is also linked normally from a page, it is
  exported as a page as usual.
- If two pages name the same image path with different sources or sizes, the export fails with a diagnostic.

### 3. Rendering (`AppSurface.Cli`, behind an engine hook)

- The engine defines `IExportCardRenderer` and calls it after the crawl, before validation, for each unique card job.
  Each job renders against the same loopback base URL the crawl used.
- `AppSurfaceExportCommand` provides the implementation. `razorwire export` provides none: a card job there fails
  with "Social cards need `appsurface export`."
- **The renderer: a small client for the Chrome DevTools Protocol (CDP) over a WebSocket.** No new packages. The steps:
  1. Launch Chrome or Chromium with `--headless=new --remote-debugging-port=0`.
  2. Set the viewport to the card size at device scale 1.
  3. Navigate to the card page.
  4. Wait for `load`, then for `document.fonts.ready`, then for two animation frames.
  5. Run `Page.captureScreenshot` with a clip of exactly the card size.

  It reuses one browser and one tab across jobs. The alternative is Playwright; see the decision below.
- **Finding a browser**, in order: `--browser-path`, the `APPSURFACE_BROWSER` environment variable, the usual install
  locations for Chrome, Chromium and Edge on each platform, then `PATH`. If no browser is found and a card is
  declared, the export fails with diagnostic `RWEXPORT-CARD-001`, which names those options.
- **Opting out:** `--skip-social-cards` skips rendering, removes the card's `og:image` tags from the output, and logs a
  warning. Useful for quick local exports.

### 4. Writing the output (`ExportEngine`)

- Write each PNG to its image path in the artifact graph, so the existing collision and path checks apply.
- Extend `ApplyPublicOriginRewrites` to `og:image`, `og:image:secure_url` and `twitter:image`. If a page has a card or
  `og:image` and no `--public-origin` is given, log warning `RWEXPORT-CARD-002`: link previews will not show the image.
- Remove the `data-appsurface-card-source` attribute from the written HTML.
- In hybrid mode, cards render the same way. Cards are static output.
- `appsurface docs export` is out of scope at first. Exact docs archives have their own file manifest.

## Success Criteria

- **atldmg.com:** delete `wwwroot/img/social-card.png` and the `/img/social-card.png` seed, add the tag helper, and
  get the same image on every export.
- **DealerSurface:** each dealer site gets a home-page card from `dealer.json`. When the comparison hub moves into the
  app, the screenshot step in `scripts/build-pages.mjs` goes away.
- An exported page's `og:image` is an absolute URL under `--public-origin`, and the file exists in the output.
- The card's HTML is not in the output unless something links to it.
- Two exports of the same app on the same machine produce byte-identical PNGs.
- With no browser and a declared card, the export fails with `RWEXPORT-CARD-001` before writing anything.

## Test Plan

- **Unit tests:**
  - `ExportReferenceProcessor`: `MetaImage` references, card-job extraction, conflicting jobs, marker removal.
  - `ApplyPublicOriginRewrites`: `og:image`, `twitter:image`, the warning when no origin is given.
  - Tag helper output, including route-value substitution.
- **Engine tests with a fake renderer:**
  - Card jobs reach the renderer once each.
  - PNG artifacts are validated.
  - The card page is excluded.
  - A missing renderer fails under `razorwire export`.
- **Integration test with real Chrome**, matching the existing Playwright-gated tests' skip rules:
  - Export the [brochure starter](../../examples/razorwire-brochure-starter/README.md) with a card.
  - Assert the PNG is 1200 × 630.
  - Assert a pixel known to sit in a fixed region of the design.
- **CI:** run the integration test on `ubuntu-latest` to prove browser discovery and font settling there.

## Phases

1. **Fix `og:image` handling.** Crawl and validate `og:image`, and absolutize it against `--public-origin`. Small, and
   useful even to sites that keep a committed image.
2. **One card for the whole site.** The tag helper, card jobs, the CDP renderer, browser discovery, diagnostics, docs.
3. **One card per page.** Route-value templates. A cache keyed by the card page's HTML bytes and size, so an export of
   1,679 dealer pages only re-renders cards whose HTML changed. The cache lives under `artifacts/`.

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
4. **Failure default.** Fail when a card is declared and cannot be rendered (recommended), or warn and drop the tags?

## Not in Scope

- Rendering images in the running app (`/og.png` served live). It would put a browser in production.
- Image formats other than PNG, and multiple images per page.
- A card designer or templates shipped by AppSurface. The app owns its card page.
- `appsurface docs export`.

## Open Questions

- Should `appsurface social-card render --url http://localhost:5100/social-card -o og.png` exist, for designing a
  card without a full export?
- Should a declared card also set `og:title` and `og:description` from the page's `<title>` and meta description, or
  stay limited to the image?
