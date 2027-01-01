# ForgeTrust.AppSurface.Docs

Documentation site generation and hosting for AppSurface web applications.

## Overview

`ForgeTrust.AppSurface.Docs` is the reusable Razor Class Library package behind the AppSurface Docs experience. It aggregates Markdown and C# API documentation into a browsable docs UI, supports an optional version archive for published releases, and is intended to be embedded into AppSurface web applications or used by the standalone AppSurface Docs host.

If you are evaluating AppSurface Docs for your own repository, start with [Use AppSurface Docs in your repository](./use-appsurface-docs.md). That page explains the consumer model, host shape, authoring metadata, and adoption checklist before you drill into this package reference.

For a full cross-release concept-switching setup, start with the [version-switching guide](../../guides/version-switching.md); this reference records the package and catalog contract below.

## Named multi-instance hosting

The named `AddAppSurfaceDocs` overload hosts multiple independent Docs products in one ASP.NET Core application. Each
registration receives a complete configuration section and returns an `AppSurfaceDocsInstance` handle. Use this when
products have separate source repositories, identities, route families, harvest state, or reader audiences—for example,
public documentation at `/docs` and internal contributor documentation at `/internal/docs`:

```json
{
  "AppSurfaceDocs": {
    "Public": {
      "Source": { "RepositoryRoot": "/srv/public-product" },
      "Routing": { "RouteRootPath": "/docs" }
    },
    "Internal": {
      "Source": { "RepositoryRoot": "/srv/internal-product" },
      "Routing": { "RouteRootPath": "/internal/docs" }
    }
  }
}
```

```csharp
var publicDocs = builder.Services.AddAppSurfaceDocs(
    "public",
    builder.Configuration.GetSection("AppSurfaceDocs:Public"));
var internalDocs = builder.Services.AddAppSurfaceDocs(
    "internal",
    builder.Configuration.GetSection("AppSurfaceDocs:Internal"));

var app = builder.Build();
app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();

app.UseEndpoints(endpoints =>
{
    // One shared RazorWire transport serves the isolated Docs progress channels.
    endpoints.MapRazorWire();
    publicDocs.MapEndpoints(endpoints).AllowAnonymous();
    internalDocs.MapEndpoints(endpoints)
        .RequireAuthorization("InternalDocs");
    endpoints.FinalizeAppSurfaceDocsInstances();
});
```

The public handle explicitly uses `AllowAnonymous` so the Docs product remains public when its host configures a fallback
authorization policy. The internal handle uses a host-owned ASP.NET Core policy; register `InternalDocs` and the host's
authentication middleware yourself. `MapEndpoints` returns a deferred convention builder, so each convention applies to
every endpoint owned by that Docs product, including its operational endpoints. AppSurface Docs does not create
identities, authentication handlers, or authorization policies. See the [ASP.NET Core authorization guidance](https://learn.microsoft.com/aspnet/core/security/authorization/introduction)
and the [consumer setup and authorization example](./use-appsurface-docs.md#run-multiple-independent-docs-products).

Named registration adds RazorWire services for the live harvest observatory, but the host still maps its one shared
transport with `endpoints.MapRazorWire()` (from `ForgeTrust.RazorWire`) as shown above. Its stream authorization
remains host-owned; named Docs filters then enforce each product's diagnostics visibility/read policy and the complete
authorization requirements attached to that product's handle, including default, role, authentication-scheme, and
multiple named policies.

Call `FinalizeAppSurfaceDocsInstances` once, after mapping every handle. It validates the named configuration,
constructs the isolated runtimes, applies endpoint conventions, and publishes the route families. Each handle must be
mapped exactly once on the same endpoint route builder; mapping after finalization, finalizing twice, or leaving a
registered handle unmapped is a startup error. During host startup, each finalized runtime also receives the same
Markdown-policy validation, diagnostics warning, and harvest warmup/preflight behavior as a legacy single-instance
Docs host; a failure identifies the owning instance.

### Request-time runtime selection

Named endpoint groups carry an `AppSurfaceDocsEndpointMetadata` record containing the normalized instance name.
Request-time package code and host-owned extensions that need the active product should resolve the
`IAppSurfaceDocsRequestRuntimeAccessor` service and call `GetRequiredRuntime()`; the accessor reads the selected
endpoint metadata and never guesses from the request path. The returned `AppSurfaceDocsRuntime` exposes the
instance's `Name`, immutable `Options` snapshot, and `DocsUrlBuilder`. Use those properties when adding
instance-aware views or integrations so URLs and configuration remain inside the selected product boundary:

```csharp
public sealed class DocsNavigationViewComponent(
    IAppSurfaceDocsRequestRuntimeAccessor runtimeAccessor) : ViewComponent
{
    public IViewComponentResult Invoke()
    {
        var runtime = runtimeAccessor.GetRequiredRuntime();
        return View(new
        {
            runtime.Name,
            SearchUrl = runtime.DocsUrlBuilder.BuildSearchUrl()
        });
    }
}
```

`AppSurfaceDocsRuntime` is created from the configuration snapshot during finalization and implements idempotent
`Dispose`; hosts should not construct or dispose runtimes themselves. Do not resolve unkeyed Docs services or infer
an instance from a route prefix when named composition is enabled, because either approach can select the wrong
product after a route rewrite or custom endpoint mapping.

Named composition has strict coexistence and collision rules:

- Do not combine it with parameterless `AddAppSurfaceDocs()` or `AppSurfaceDocsWebModule`; choose one legacy/default
  surface or named composition for the host.
- Names are case-insensitive, must be unique, must be 1–64 characters, and may contain only ASCII letters, digits,
  hyphens, and underscores. At most eight named instances may be registered.
- Route families cannot overlap, including equal roots and ancestor/descendant roots. Use sibling roots such as
  `/docs` and `/internal/docs`.
- Every named product must explicitly configure `Source:RepositoryRoot`; repository-root discovery is intentionally
  unavailable because it could cause two products to join the same source boundary. Roots must be distinct. A
  configured branding asset request prefix must be disjoint from every other product's route family and from every
  other configured branding prefix, including ancestor/descendant pairs.
- Each instance is built from its own configuration snapshot; its source boundary, identity, routing, cache, search
  state, and version catalog are not an ambient default shared with another instance.

Named instances host both the live product routes and their configured published version archives. Static export itself
remains a one-product-at-a-time operation: export each instance from a host configured for that instance, then point
its named runtime at that product's catalog and trusted release root. Do not attempt to produce one combined static
tree from a multi-instance host.

## Protected Markdown download

AppSurface Docs can expose the exact source bytes for explicitly opted-in Markdown pages as a browser attachment. This v1 feature is disabled by default:

```json
{
  "AppSurfaceDocs": {
    "MarkdownDownload": {
      "Enabled": false,
      "AuthorizationPolicy": "DocsMarkdownReader",
      "MaxSnapshotBytes": 8388608
    }
  }
}
```

When enabled, `AuthorizationPolicy` is required and must name a host-owned ASP.NET Core reader policy with at least one requirement, such as `RequireAuthenticatedUser()`. The package does not create an identity system, authentication handler, or authorization policy. Hosts must register authentication and place `UseAuthentication()` before `UseAuthorization()` in endpoint-aware middleware. `MaxSnapshotBytes` defaults to `8,388,608`, accepts values from `1` through `33,554,432`, and bounds the aggregate retained source snapshot for all opted-in Markdown pages.

Pages opt in only with this exact top-level inline front-matter value:

```markdown
---
download_markdown: true
---
```

Paired `.md.yml` and `.md.yaml` sidecars never grant this capability. Quoted truthy strings, `True`, `1`, nested or duplicate values, and malformed front matter do not opt a page in. This deliberately keeps the permission close to the source bytes that will be disclosed; use the [source-boundary guidance](./use-appsurface-docs.md#define-the-public-source-boundary) and [Markdown authoring guidance](./use-appsurface-docs.md#author-the-first-useful-page-set) when deciding what belongs in a public repository.

For an opted-in canonical Markdown page, browser `GET` and `HEAD` requests use `{DocsRootPath}/_markdown/{canonical path}`. `_markdown` is a package-reserved route namespace and cannot be used for a document or alias. Successful responses are `text/markdown` attachments with `Cache-Control: private, no-store`: `GET` returns the exact original valid UTF-8 byte sequence, including BOM, front matter, comments, line endings, and relative links, while `HEAD` returns matching attachment metadata without a body. Unsupported methods return `405` with `Allow: GET, HEAD`. Disabled or unavailable features, noncanonical and alias paths, generated pages, archive paths, missing snapshots, and sources rejected for invalid UTF-8 return `404`. Enabled anonymous or forbidden requests use the normal host policy challenge/forbid behavior.

This is a browser attachment primitive only. It has no API, batch, vendor, or automatic “second-brain” synchronization integration. Treat the endpoint as a source-disclosure boundary: do not opt in secrets, credentials, private notes, generated output, or any other source that is not intentionally public. `MaxSnapshotBytes` limits the returned source snapshot; it is not a substitute for a deliberate harvest boundary.

| Status | Meaning |
| --- | --- |
| `404` | The feature is disabled/unavailable, the request is not canonical, the page is not exactly opted in, the target is an alias, generated page, or archive, or its valid UTF-8 snapshot is missing. |
| `405` | The request method is not `GET` or `HEAD`; the response includes `Allow: GET, HEAD`. |
| `401`/`403` | The feature is enabled and the host's normal reader policy challenged or forbade the request. |
| Policy startup error | `AuthorizationPolicy` is blank, does not resolve to a host-registered policy, or has no reader requirements. |
| Snapshot-size rejection | The aggregate opted-in source snapshot exceeds `MaxSnapshotBytes`; use a value in the documented range only for intentional published source. |

See the [five-minute setup path](./use-appsurface-docs.md#five-minute-protected-markdown-download) for a copyable policy, middleware order, fixture, and verification flow.

### Older archives and root-level links

Release archives exported before the frozen route manifest recorded `htmlUrlBase: export-root` assume the docs root is `/docs` and that the archive's other files sit at the site root. Their pages link `/docs.html` (the static form of `/docs`) and root files such as `/css/site.gen.css?v=...` and `/branding/...`. When the host mounts one of these archives, AppSurface Docs rebases those links into the mount:

| Archive link | Served at `/docs/v/1.2.3` | Served at the `/docs` alias |
| --- | --- | --- |
| `/docs/guide.html` | `/docs/v/1.2.3/guide.html` | `/docs/guide.html` |
| `/docs.html` | `/docs/v/1.2.3` | `/docs` |
| `/css/site.gen.css?v=abc` | `/docs/v/1.2.3/css/site.gen.css?v=abc` | `/docs/css/site.gen.css?v=abc` |
| `/_content/ForgeTrust.RazorWire/...` | unchanged | unchanged |

A root link is rebased only when it names a file in that release's verified archive that the mount serves: an ordinary serveable asset or a verified stylesheet. Other root links, including host-owned `/_content/...` scripts and `/`, are left alone, because rebasing them would point at a mounted path that returns `404`. Unverified archives keep their links unchanged. The request `PathBase` is applied to rebased links, and the `/docs` alias stays byte-for-byte unchanged when a page has none of these links.

Use this when an AppSurface Web app that is not the standalone Docs host mounts published releases, or when you statically export such a host with [`appsurface export`](../../Cli/ForgeTrust.AppSurface.Cli/README.md#appsurface-export). Each release then renders with the stylesheet frozen in its own archive, not the host's current stylesheet. The export resolves every mounted release page instead of failing with `RWEXPORT003` for the root stylesheet and `RWEXPORT004` for `/docs.html`.

The brand (logo and wordmark) link in a mounted release is rewritten too. With [`AppSurfaceDocs:Identity:HomeHref`](#option-reference) set, it points at the host's home link. Without it, the brand link goes to the mounted version's docs root. Only links carrying the layout's `docs-brand` class change.

Mobile navigation in a mounted release depends on how the host is deployed. A live host sends archived pages a content security policy that blocks their inline navigation script, so below 768px the sidebar appears in page flow above the guide. A static export has no response headers, so the script runs and the page uses its normal menu button and drawer. The version-switch stylesheet detects which case applies from the drawer state the script sets, so you do not need to configure anything.

Pitfall: archives that record `htmlUrlBase: export-root` already resolve every root link inside the mount and are unaffected. Do not hand-edit older archives to change their links. The release manifest pins their bytes, so edits make the archive fail verification.

## Preview and Export Commands

Use the AppSurface CLI when working with this repository's AppSurface Docs surface:

```bash
appsurface docs --repo . --port 5189
appsurface docs preview --repo . --port 5189
appsurface docs export --repo . --output ./dist/docs --mode cdn --strict
appsurface docs verify-archive --catalog ./docs-versions.json --version 1.2.3
appsurface docs verify-archive --catalog ./docs-versions.json --version 1.2.3 --trusted-release-root ./published-docs
```

`appsurface docs` and `appsurface docs preview` run the standalone host for local inspection. `appsurface docs export` starts that same host in-process, binds an internal `http://127.0.0.1:0` listener, resolves the actual Kestrel address, and exports through RazorWire's static export engine.

Preview `--port` values bind localhost only. Add `--all-hosts` to a `--port` preview only when LAN, container, or other non-loopback access is intentional; the all-hosts wildcard can expose the preview host beyond the local machine.

Export defaults to `Production`, writes to `dist/docs` when `--output` is omitted, rejects existing files passed to `--output`, and seeds `/` plus the resolved docs root, `/docs` by default. Pass `--seeds <file>` for deterministic crawl roots in CI. `--seeds` has no short alias because `-r` means `--repo` for AppSurface docs commands. After final files are materialized, export writes `.appsurface-docs-release-manifest.json` and prints the `releaseManifestSha256` catalog snippet to copy into the published version catalog. Use `appsurface docs verify-archive --catalog <path> --version <version>` to check a pinned archive locally before deploy. Pass `--trusted-release-root <path>` when the runtime catalog resolves root-relative `exactTreePath` values through `AppSurfaceDocs:Versioning:TrustedReleaseRootPath`; this keeps local verification on the same trusted-root contract as production.

Generated exact-archive files must stay in a regular physical output tree. The RazorWire exporter rejects symlinks, junctions, reparse points, and lexical escapes for HTML, CSS, assets, docs partials, redirect alias HTML, `_redirects`, `.appsurface-docs-route-manifest.json`, and `.appsurface-docs-release-manifest.json` with `RWEXPORT009` before directory creation, final writes, release manifest enumeration, metadata reads, or hashing. `RWEXPORT009` is separate from `RWEXPORT008`, which protects unsafe HTTP redirects while fetching artifacts, and from `ASDOCSARCHIVE005`, which remains the archive content-contract diagnostic for unsupported manifest paths such as hidden deployment files.

`appsurface docs export` does not expose `--publish-root-extras`. Exact docs exports must remain clean release archive artifacts: `.appsurface-docs-route-manifest.json` and `.appsurface-docs-release-manifest.json` cover the archive-owned files, while deployment-owned publish-root extras such as `CNAME`, `.nojekyll`, and `/.well-known/security.txt` belong outside the exact release tree in the surrounding upload root. Use `appsurface export` or `razorwire export --publish-root-extras ./deploy/export-extras.yml` for arbitrary app exports that need explicit single-file extras; keep AppSurface Docs exact archives immutable.

Redirect aliases default to HTML fallback materialization. Omit `--redirects`, or pass `--redirects html`, for GitHub Pages and generic static hosts. Pass `--mode cdn --redirects netlify` for Netlify-compatible CDN publishing; export writes one root `_redirects` file with exact site-local `301!` rules and does not write alias HTML files. Netlify export validates the encoded provider rule paths, so self-redirects and same-source aliases that point at different canonical routes fail before files are written. Do not hand-author `_redirects` in the export output because the exporter reserves that file for validated redirect rules.

`--strict` and `--mode cdn` check different things. `--strict` fails host startup when every active harvester fails. `--mode cdn` validates the emitted static artifact and preserves RazorWire `RWEXPORT00x` diagnostics for missing or unrewritable managed URLs.

Use `razorwire export` for arbitrary RazorWire applications that need `--url`, `--project`, or `--dll`. Use `appsurface docs export` when AppSurface owns the AppSurface Docs repository host.

## What It Provides

- `AppSurfaceDocsWebModule` for wiring the docs UI into an AppSurface web host
- `AddAppSurfaceDocs()` for typed options binding and core service registration
- `DocAggregator` plus the built-in Markdown, C# API, annotation-first JavaScript public API, and opt-in static Python docstring harvesters, including structured harvest health diagnostics
- A live harvest observatory that starts the first source-backed harvest during startup, streams real-time RazorWire progress, and keeps first navigation informative instead of appearing hung
- Search UI assets, page-local outline behavior, and the `/docs` MVC surface used by AppSurface Docs consumers
- `DocsUrlBuilder` plus the MVC surface used by AppSurface Docs consumers so the live docs root, search shell, and archive routes stay in one shared contract
- Opt-in search-quality metrics for static and hosted docs: the browser collector forwards only safe product-event names and low-cardinality properties, while hosted collection validates through `ForgeTrust.AppSurface.Intelligence` and exposes bounded process-local “Search Quality” diagnostics
- `AppSurfaceDocsVersionCatalog` plus `AppSurfaceDocsVersionCatalogService` for mounting exact published release trees and surfacing release-level status in the public archive
- Structured trust metadata plus a built-in trust bar for release notes, upgrade guides, and other pages that need status and provenance near the top
- A source-backed localization foundation with typed locale options, locale metadata, translation-set inference, and diagnostics for serious multi-language docs systems
- Contributor provenance rendering with a `Source of truth` strip for source links, edit links, and relative `Last updated` timestamps on details pages
- Precompiled Tailwind-powered styling with layout-time path resolution for root-module and embedded hosts

## Search Quality Metrics

AppSurface Docs metrics are disabled by default. Enable them only when the host has reviewed its analytics endpoint,
retention, and access controls. The metrics surface is docs-specific: enabling it does not enable unrelated RazorWire or
AppSurface experimental product-intelligence events.

```json
{
  "AppSurfaceDocs": {
    "Metrics": {
      "Enabled": true,
      "BrowserCollector": {
        "Enabled": true,
        "EndpointUrl": "https://metrics.example.com/appsurface/docs"
      }
    }
  }
}
```

Static exports use the same browser collector. `EndpointUrl` may be an HTTPS absolute URL for a host-owned collector or a
same-origin app-root path. AppSurface Docs rejects protocol-relative URLs, non-HTTP schemes, credentials, query strings,
fragments, and secret-like endpoint values. The browser collector sends `fetch` requests with `keepalive: true` and
`credentials: "omit"` and quietly drops failures so metrics cannot affect readers.

Hosted docs can use the package-owned collector endpoint and bounded search-quality review:

```json
{
  "AppSurfaceDocs": {
    "Metrics": {
      "Enabled": true,
      "BrowserCollector": { "Enabled": true },
      "HostedCollection": { "Enabled": true },
      "HostedReview": {
        "Enabled": true,
        "Exposure": "DevelopmentOnly"
      }
    }
  }
}
```

When hosted collection is enabled and no browser endpoint is configured, the layout renders
`{DocsRootPath}/_metrics/collect` as the collector endpoint. That route accepts only narrow JSON event DTOs, revalidates
against `AppSurfaceProductEventRegistry`, updates a bounded in-memory read model, forwards accepted docs events to
host-owned product-intelligence sinks when configured, and never echoes submitted values. The review page at
`{DocsRootPath}/_search-quality` is process-local and non-durable; use it to spot recent no-results, recovery, filter, and
feedback buckets, not as a historical analytics store.

Metrics never capture raw search text, full URLs, reader identity, cookies, request bodies, stack traces, or free-form
comments. Reader feedback appears only in search no-results/recovery states and emits low-cardinality usefulness values.

## Styling Boundary

When choosing where a new AppSurface Docs style should live, use this order:

1. If the surface needs a reusable component contract or a selector shared across CSS and JavaScript, use a semantic class.
2. Otherwise, if AppSurface Docs does not fully control the nested content markup, use wrapper-scoped semantic CSS.
3. Otherwise, for one-off package chrome that AppSurface Docs owns directly, prefer Tailwind utility classes in markup.

This section is the normative source of truth for the boundary. `DESIGN.md` explains why the rule exists and how to review edge cases. `ROADMAP.md` only points future work back to this contract.

### Decision Matrix

| Surface | Default | Why | Real examples | Exception / note |
| --- | --- | --- | --- | --- |
| One-off owned package chrome in Razor views | Prefer Tailwind utility classes in markup | AppSurface Docs fully owns the markup, so local utility classes keep intent obvious where the change happens | docs landing shell in `Views/Docs/Index.cshtml`, sidebar shell and layout framing in `Views/Shared/_AppSurfaceDocsLayout.cshtml`, one-off page header spacing in `Views/Docs/Details.cshtml` | If the same styling contract repeats across package surfaces, promote it to a semantic component class instead of copying long utility strings |
| Reusable owned package components or stable cross-file UI selectors | Use semantic component classes in the shared package stylesheet | Shared selectors keep repeated UI stable across Razor, CSS, and sometimes JavaScript | `docs-page-badge`, `docs-metadata-chip`, `docs-page-meta`, `docs-provenance-strip`, `docs-trust-bar`, and `docs-outline-*` in `wwwroot/css/app.css` | Utilities can still handle surrounding layout and one-off placement |
| Harvested or generated document bodies that AppSurface Docs does not fully author element by element | Use wrapper-scoped semantic CSS such as `.docs-content ...` in the shared package stylesheet | AppSurface Docs cannot safely push utility classes into nested harvested HTML | headings, paragraphs, code blocks, overload groups, and namespace sections inside `.docs-content` in `Views/Docs/Details.cshtml` and `wwwroot/css/app.css` | Do not rewrite harvested nested HTML just to satisfy utility-class purity |
| JavaScript-generated or stateful UI that needs CSS and JavaScript to share stable hooks | Use semantic hook classes, then style them in CSS | Runtime UI needs stable names both the stylesheet and script can rely on | search result rows, filter chips, active-filter pills, and state containers in `wwwroot/docs/search.css` and `wwwroot/docs/search-client.js` | Use `id` values where uniqueness or ARIA wiring require them, but keep reusable styling and state contracts on semantic classes |

### Common Calls

- New one-off page header spacing or typography in owned Razor markup: use Tailwind utilities in the view.
- New reusable badge, metadata chip, page metadata row, trust/provenance surface, or page-local outline state: add or extend a semantic component class in `wwwroot/css/app.css`, then use utilities around it only when they are purely local.
- For `Views/Docs/Search.cshtml`, keep the stateful search container or interactive hook semantic, but use local utilities for one-off header copy, helper layout, and fallback-link chrome inside that view.
- JavaScript-rendered search result rows should expose one block-level anchor for the whole result, not a JavaScript-only click handler or nested links. Give that anchor a concise `aria-label` such as `Open AppSurface Docs Roadmap in How-to Guides` so screen reader link lists do not read every breadcrumb, badge, path, and snippet. This keeps mobile taps, keyboard focus, copy-link, and open-in-new-tab behavior aligned with normal browser expectations.
- Restyling paragraphs, headings, or code blocks inside `.docs-content`: update wrapper-scoped CSS instead of pushing utility classes into harvested HTML.
- Markdown pages with long-form prose use `.docs-content--markdown` for prose measure, paragraph rhythm, list spacing, links, blockquotes, and inline code. Generated non-Markdown docs and docs marked with `page_type: api` or `page_type: api-reference` use `.docs-content--api` so signatures and reference tables keep the wider base content measure.
- New search filter pill, active-filter surface, or other stateful search UI: use a semantic hook class because CSS and JavaScript both need to recognize it.

### Stylesheet Responsibilities

- `wwwroot/css/app.css` is the Tailwind entry point for the generated package stylesheet (`site.gen.css`). It owns shared AppSurface Docs component primitives and wrapper-scoped document body styling because the generated stylesheet is loaded on every docs page before any search-specific assets.
- `wwwroot/docs/search.css` owns the search shell, interactive search controls, JavaScript-rendered result states, empty/failure states, and search skeletons. It should not define shared page badges, metadata chips, provenance strips, trust bars, or other primitives required by non-search docs pages.
- `assets/src/search-client.ts` is the authored source for the Docs search browser runtime. `pnpm --dir Web run assets:build` bundles and minifies it into `wwwroot/docs/search-client.js`.
- `wwwroot/docs/minisearch.min.js` is generated from the pinned `minisearch` package's distributed UMD browser bundle. The exact version, source path, license, and update procedure live in `THIRD-PARTY-NOTICES.md`.

### Internal Style Tokens

`wwwroot/css/app.css` declares AppSurface Docs' shared dark-slate style tokens on `:root` with `--docs-*` custom properties. These tokens describe the current flagship visual system: slate surfaces, muted borders, readable text, cyan accents, focus rings, active fills, code chrome, table chrome, and skeleton treatments.

The tokens are internal package implementation details. They ship in browser CSS because AppSurface Docs CSS ships to the browser, but hosts should customize the supported theme roles through `AppSurfaceDocs:Theme` instead of overriding the full token set. Token names can change when package-owned CSS changes; the public contract is the strongly typed theme options, validation behavior, and resolved output across live docs, search, static export, and published archives.

Use tokens when a value is either:

- repeated across two or more unrelated selector groups
- part of a documented repeated state such as focus, active selection, muted text, default border, raised surface, code chrome, table chrome, or skeleton loading

Leave a raw literal local when naming it would lie about its scope. Allowed local categories are:

- syntax-highlight token colors such as keyword, string, comment, number, type, member, operator, inserted, and deleted spans
- API signature token colors used only to distinguish return values, parameters, modifiers, literals, and similar generated reference fragments
- one-off semantic page-type badge variants such as example, API/reference, glossary, FAQ, internals, and troubleshooting
- browser or generated-content details that do not represent a reusable design primitive

Do not add broad fallbacks such as `var(--docs-color-text-default, #e2e8f0)` unless a generated asset, load-order, or host-embedding test proves the fallback is needed. The package-owned shared stylesheet should consume the internal tokens directly. `wwwroot/docs/search.css` is the exception: exact published release trees are allowed to carry only `search.css` as their required CSS asset, so it defines `--docs-search-*` fallback aliases that read the shared `--docs-*` tokens when available and preserve a self-contained search UI when the generated package stylesheet is absent.

### Terms

- **Package chrome**: one-off layout and presentation markup that AppSurface Docs owns directly, such as page shells, spacing, and framing.
- **Harvested content**: nested documentation HTML that AppSurface Docs renders but does not fully author element by element, such as the body inside `.docs-content`.
- **Markdown prose surface**: authored Markdown rendered with `.docs-content--markdown`; it optimizes for reading dense release notes, guides, and README-style pages rather than for wide API signatures in generated reference docs.
- **Stable selector / hook**: a semantic class or required unique `id` that Razor, CSS, accessibility wiring, and sometimes JavaScript rely on consistently across files.

### Pitfalls

- Do not refactor between utilities and semantic CSS for purity alone. Follow the surface contract unless a real usability or maintainability problem exists.
- Do not treat required `id` values, such as `docs-search-page-input` or `docs-search-page-filters-panel`, as the reusable styling contract. They exist for uniqueness, targeting, and ARIA relationships.
- Do not assume every child inside a semantic search container needs its own semantic class; local typography and spacing inside one view can still stay inline.
- Do not add semantic classes to static package chrome when plain utilities are clearer and the styling is truly local.
- Do not place non-search primitives in `wwwroot/docs/search.css` just because the layout loads search assets globally today. Use `wwwroot/css/app.css` for shared components so future theming can target one stable package layer.
- Do not introduce new hardcoded slate/cyan literals inside shared selector groups. Add or reuse a `--docs-*` token instead.
- Do not move syntax-highlight colors into the shared token layer until AppSurface Docs has a public code-theme story. Code block chrome can use shared tokens; syntax spans stay local.
- Do not make search result rows feel tappable by adding a row-level `click` listener while the real anchor stays only on the title. That makes touch behavior work while breaking native link affordances.
- Do not rely on the full wrapped row text as the accessible name for a full-row search result link. The row can be visually rich while the link name stays short.
- Do not edit generated `wwwroot/docs/search-client.js` or `wwwroot/docs/minisearch.min.js` by hand. Edit `assets/src/search-client.ts` or the pinned `minisearch` dependency, run `pnpm --dir Web run assets:build`, and then run `pnpm --dir Web run assets:verify`.

## C# API rendering architecture and testing

The built-in C# API harvester now separates source extraction from request-time markup. This is an internal implementation boundary: applications continue to configure and host AppSurface Docs exactly as before, and custom `IDocHarvester` implementations continue to provide their established `DocNode.Content` HTML contract.

For the exact built-in `CSharpDocHarvester` inside `DocAggregator`, source is read once during the cached harvest snapshot and becomes an immutable `CSharpNamespaceDocument`. [CSharpDocHarvester](./Services/CSharpDocHarvester.cs) owns Roslyn extraction and the public legacy-HTML compatibility adapter; [CSharpDocModels](./Models/CSharpDocModels.cs) owns the internal semantic records; [DocAggregator](./Services/DocAggregator.cs) owns snapshot-time composition, search text, and safe source URLs; and [the C# Razor partial suite](./Views/Docs/CSharp/_Namespace.cshtml) owns typed markup. `Details.cshtml` remains the shell and always owns the single page H1.

`CSharpNamespaceDocument`, `CSharpRenderKind`, and the Razor partials are internal on purpose. Do not create a renderer registry or teach custom harvesters to populate this shape. If a source needs custom output, use the existing `IDocHarvester`/`DocNode.Content` seam; it remains sanitized and link-rewritten by the standard aggregation path. The public positional `DocNode` constructor and deconstructor are unchanged.

### Supported XML documentation semantics

The typed path models and encodes the following XML documentation shapes: `summary`, `typeparam`, `param`, `returns`, `exception`, `remarks`, `example`, `see`, `paramref`, `typeparamref`, `c`, `code`, `para`, and ordered or unordered `list` items. `see` retains its source target separately from its display value, but this release deliberately renders it as encoded code text rather than introducing a new cross-reference resolver.

Comments with no supported non-empty sections (including `///`, `<summary/>`, and an unexpanded `<inheritdoc/>`) do not publish a declaration or member. If no documented C# symbol remains, the built-in harvester returns no namespace pages, including no synthetic `Namespaces` root. Malformed or over-depth comments are different: the typed path retains their declaration anchors and reports the diagnostic described below. [Namespace README introductions](#namespace-intros) contribute normalized reader/search text; generated [rich-authoring](#rich-authoring) callout labels and tab baselines are omitted, and successfully rendered directives do not leak raw `:::` fences into [search summaries](#search-payload-contract).

All source-derived text is emitted by Razor and encoded. The one deliberate raw-markup boundary is a namespace intro produced by the existing Markdown sanitizer before `DocAggregator` attaches it to the typed snapshot. Do not add per-page raw-HTML escapes to C# XML rendering; extend the semantic model and constrained partials instead.

Malformed XML emits `DocHarvestDiagnosticCodes.CSharpXmlCommentMalformed` (`appsurfacedocs.csharp.xml_comment_malformed`) as a warning, omits only the malformed documentation fields, and keeps the declaration anchor. Both typed and legacy compatibility projections support at most 32 XML element levels within a comment, including its top-level section; deeper comments emit `DocHarvestDiagnosticCodes.CSharpXmlCommentDepthExceeded` (`appsurfacedocs.csharp.xml_comment_depth_exceeded`) as a warning. Typed namespace pages retain the declaration anchor, while the public legacy compatibility serializer omits the unsafe documentation subtree. A syntax or typed-projection failure emits `DocHarvestDiagnosticCodes.CSharpParseFailed` (`appsurfacedocs.csharp.parse_failed`) as an error and omits that source file atomically while unrelated files remain available. All diagnostics use repository-relative identity plus an actionable repair hint; inspect `{DocsRootPath}/_health.json` rather than relying on parser log output.

### Maintainer verification path

Use the checked-in [Issue 164 fixture](https://github.com/forge-trust/AppSurface/blob/efb90cb3de4595323fc63dd6dc4ad41431b6c90c/Web/ForgeTrust.AppSurface.Docs.Tests/TestData/Issue164CSharpApi/ApiFixtures.cs) to distinguish extraction, snapshot, and markup regressions. The fixture's [compatibility manifest](https://github.com/forge-trust/AppSurface/blob/efb90cb3de4595323fc63dd6dc4ad41431b6c90c/Web/ForgeTrust.AppSurface.Docs.Tests/TestData/Issue164CSharpApi/compatibility-manifest.json) is read-only test input for the stable path, DOM, reader-text, and search contracts; it is not generated by a repository command.

```bash
# Semantic tree and public-compatibility boundary.
dotnet test Web/ForgeTrust.AppSurface.Docs.Tests/ForgeTrust.AppSurface.Docs.Tests.csproj --filter FullyQualifiedName~Issue164CSharpSemanticContractTests

# Issue 164 aggregation, routes, source links, and search projection.
dotnet test Web/ForgeTrust.AppSurface.Docs.Tests/ForgeTrust.AppSurface.Docs.Tests.csproj --filter FullyQualifiedName~Issue164CSharpAggregationContractTests

# Issue 164 Razor markup and encoding assertions through RenderDocsViewAsync + AngleSharp.
dotnet test Web/ForgeTrust.AppSurface.Docs.Tests/ForgeTrust.AppSurface.Docs.Tests.csproj --filter FullyQualifiedName~Issue164CSharpDetailsRenderingTests

# Live Details response, real export artifact, and verified exact-version archive mount.
dotnet test Web/ForgeTrust.RazorWire.IntegrationTests/ForgeTrust.RazorWire.IntegrationTests.csproj --filter FullyQualifiedName~Issue164CSharpCompatibilityTests

# Required repository coverage gate before shipping changes.
./scripts/coverage-solution.sh
```

The semantic test owns the internal Roslyn-to-model contract and validates the checked-in manifest values. The aggregation test owns snapshot composition, intro and entry-point merging, outline/search text, and unresolved-entry-point diagnostics. The rendering test owns the Details shell, typed partial DOM, overload disclosure, and Razor encoding. The integration test starts a real source-backed standalone host, exports its generated namespace page and release manifest, pins that manifest in a version catalog, and then serves the verified tree at its exact-version route. It compares semantic elements, fragments, reader order, hostile-text encoding, source links, child-namespace links, and entry-point fragments without hand-writing archive HTML or manifest data. The first and third commands use the internal test friend assembly deliberately; external consumers do not receive internals visibility.

### Timing evidence and repeatability

The live `Issue164CSharpCompatibilityTests` export-and-archive command is the timing fixture for this migration because it exercises snapshot preparation, one typed Details response, static export, and a versioned archive mount without a rendered-page cache. It is a verification fixture, not a microbenchmark: use it to detect a bounded end-to-end regression only on a quiescent development host.

On 2026-09-07, one `--no-build --no-restore` timing attempt was stopped after 147 seconds while unrelated solution-level test hosts were running in another worktree. That contention prevented a useful result, so it is deliberately **not** recorded as a page-performance baseline and no benchmark harness or cache was added for Issue #164. The structural tests above establish the remaining performance invariant: Roslyn extraction, source-link normalization, `ReaderText`, anchors, and namespace composition happen during the cached aggregate snapshot; the request-time partial only consumes the immutable typed model.

Before using this fixture as a regression baseline, run it at least three times on the same otherwise-idle host and record the completed durations, commit, command, fixture revision, and whether build/restore were skipped. Treat materially divergent results as host noise rather than a renderer claim; investigate with a profiler before adding a representative benchmark under `benchmarks/AppSurfaceBenchmarks`. Do not add a second rendered-output cache or per-page timing workaround merely to improve this measurement.

## Details Page Heading Ownership

AppSurface Docs details pages render the page title in the package-owned shell for authored Markdown pages. The title comes from `DocDetailsViewModel.Title`, which resolves metadata `title` first, then a leading Markdown H1, then the harvested file or folder fallback.

Because the shell already owns the semantic page H1, `Views/Docs/Details.cshtml` suppresses only a leading rendered Markdown `<h1>` from the harvested body before writing `.docs-content`. This keeps source Markdown portable for GitHub and editor previews, where a top `# Title` is still useful, without showing duplicate page headings in AppSurface Docs.

The suppression is intentionally narrow:

- It runs whenever the details shell owns the page H1. Typed built-in C# namespace pages use the same shell title and render only H2-and-below API sections; legacy custom/generated content retains its established body-content path.
- It removes only the first body element when that element is an H1. Later H1 elements remain visible because they are body structure, not duplicated chrome.
- Namespace intros apply the same rule before the intro HTML is wrapped in `.doc-namespace-intro`, so `# Namespace` stays useful in source while the generated namespace shell remains the only page H1.
- For ordinary Markdown pages, suppression happens at render time. `DocNode.Content`, search extraction, and outline generation still see the harvested document as produced by the harvester.
- A leading Markdown H1 still participates in title resolution when explicit metadata `title` is absent, so README-style pages keep their authored title in the shell after the body H1 is suppressed.

Pitfall: do not work around duplicate headings by removing the source `# Title` from README-style pages. That makes the file worse outside AppSurface Docs. Let the AppSurface Docs shell suppress the rendered duplicate instead.

## Generated API language tags

Generated code documentation carries programming-language metadata through `DocMetadata.CodeLanguage`. The built-in C# API harvester marks generated namespace pages and symbol stubs as `csharp`; the optional JavaScript public API harvester marks generated group pages and doclet stubs as `javascript`; and the opt-in Python harvester marks accepted module pages and symbol stubs as `python`.

AppSurface Docs normalizes these values for reader chrome and search. `csharp`, `c-sharp`, and `cs` display as `C#`; `javascript`, `java-script`, and `js` display as `JavaScript`; and `python` and `py` display as `Python`. Unknown nonblank values fall back to safe title-cased labels. Details pages render the language as a metadata chip, and the built-in search workspace exposes it as a `Language` facet using `?language=` query state. The search index also includes language search terms so queries such as `javascript`, `js`, `python`, `py`, `csharp`, `CSharp`, `C-Sharp`, and `C#` can find generated API docs.

This language tag describes the source language of extracted API documentation. It is not a locale signal and it is not the same as the `data-doc-code-language` badge used by Markdown code fences.

## Syntax-highlighted code blocks

AppSurface Docs renders fenced Markdown code blocks during Markdown harvest. Supported languages are highlighted server-side, so normal docs pages and exported docs do not need client-side Prism, highlight.js, or Shiki initialization after navigation.

The v1 contract is AppSurface Docs-owned HTML:

```html
<pre class="doc-code doc-code--highlighted doc-code--language-csharp language-csharp" data-doc-code-language="C#"><code>...</code></pre>
```

Plain fallback uses the same shape with `doc-code--plain`. `data-doc-code-language` is renderer chrome: the package stylesheet may display it as a code-block badge, but AppSurface Docs does not insert the language label as text inside `<pre>` or `<code>`. Search indexing, copied code, and plain-text extraction should therefore see the code content without a leading language token. Token spans, when present, use `doc-token` plus semantic modifiers such as `doc-token--keyword`, `doc-token--string`, `doc-token--comment`, `doc-token--number`, `doc-token--type`, `doc-token--member`, `doc-token--operator`, and `doc-token--punctuation`. These classes are internal AppSurface Docs output in v1. They are stable enough for the package stylesheet and tests, but they are not a public custom highlighter API.

### Language aliases

AppSurface Docs uses the first whitespace-delimited code-fence info token as the language. Metadata after the language is ignored in v1, so ` ```csharp {2}` is treated as `csharp` without activating line markers.

| Authored token | Normalized language |
| --- | --- |
| `cs`, `c#`, `csharp` | `csharp` |
| `razor`, `cshtml` | `razor` |
| `xml` | `xml` |
| `json` | `json` |
| `yaml`, `yml` | `yaml` |
| `bash`, `sh`, `shell` | `bash` |
| `html` | `html` |
| `css` | `css` |
| `js`, `javascript` | `javascript` |
| `md`, `markdown` | `markdown` |
| `diff` | `diff` |
| `txt`, `text`, `plain`, `text/plain`, `plaintext` | `plaintext` |

Supported normalized languages render highlighted output when the bundled TextMateSharp grammar loads successfully. `plaintext`, unsupported languages, unknown languages, grammar failures, tokenization failures, and blocks above AppSurface Docs' internal size threshold render as escaped plaintext with the same quiet code-block treatment. A correct plain block is preferred over fake highlighting.

### Authoring pitfalls

- Do not paste raw HTML token spans into Markdown code fences. AppSurface Docs owns token markup.
- Do not rely on automatic language detection. Add the language token explicitly when highlighting matters.
- Do not assume every language alias supports custom semantics beyond normalization.
- Do not use Shiki or Expressive Code line-marker syntax yet. V1 ignores code-fence metadata after the language.
- Do not style highlighter output outside the AppSurface Docs package stylesheet. Code block styling belongs under `.docs-content` in `wwwroot/css/app.css`.

## Rich authoring

AppSurface Docs also supports two deliberately bounded Markdown primitives for content that benefits from a semantic
signal rather than a custom HTML component: callouts for a risk or decision, and tabs for two to four mutually
exclusive reader paths. Both render complete server HTML. A page stays readable in static export, with JavaScript
disabled, and if the optional tabs enhancement cannot load.

Start with a callout:

```markdown
:::callout danger
Application startup must never apply database DDL.
:::
```

The supported kinds are `note`, `tip`, `warning`, and `danger`. A callout can contain ordinary Markdown, lists, links,
and fenced code blocks. It is a short signpost, not a replacement for a troubleshooting or operations section.

Use tabs only when the reader must choose one genuine alternative. The opening line has a required contextual prompt;
each panel has a required, unique quoted label, and the group has two through four panels:

```markdown
:::tabs "Which environment are you preparing?"
:::tab "Local proof"
Run the disposable local transcript.
:::
:::tab "Production"
Follow the reviewed deployment workflow.
:::
:::
```

The server renders the prompt and every panel in source order with the honest baseline text “All paths are available
below.” When the package-owned `rich-authoring-client.js` loads, it atomically replaces that baseline with manual
[WAI-ARIA tabs](https://www.w3.org/WAI/ARIA/apg/patterns/tabs/): arrow keys move focus, while Enter, Space, or a pointer selects a panel. A direct fragment inside a panel opens
its owner panel before scrolling. Tabs are not outline headings, and search indexes the authored prompt, labels, and
panel bodies once; it excludes generated labels and progressive-enhancement status chrome.

The client enhances only tabs emitted by this Markdown grammar. Hand-authored HTML that resembles a tabs component
remains ordinary visible content, so raw markup cannot hide authored documentation or impersonate package output.

### Choose the smallest primitive

| Reader need | Use | Avoid |
| --- | --- | --- |
| A sequence where every step matters | Normal Markdown headings and lists | Tabs; hiding sequential work makes recovery harder. |
| A compact risk, limit, or decision | `:::callout` | A callout for ordinary emphasis. |
| One of a small number of distinct environments or paths | `:::tabs` | Tabs for long tutorials, chronological operations, or five-plus choices. |

Keep the closing `:::` fences exact. `tabs` cannot be nested; labels and prompts must be non-empty quoted text,
labels are limited to 80 Unicode characters, and prompts to 160. Invalid rich directives do not disappear or become
best-effort UI: AppSurface Docs renders their source markers and body visibly, then reports one of
`appsurfacedocs.rich_authoring.invalid_callout`, `appsurfacedocs.rich_authoring.invalid_tabs`, or
`appsurfacedocs.rich_authoring.invalid_tab` in harvest health with a problem, cause, and fix. This makes mixed package
versions and copy-paste mistakes recoverable without a migration. To keep malformed source bounded, deeply unclosed
directive runs remain literal source after the 16-level parser nesting limit rather than creating ever-longer internal
fences.

### Optional Markdown fences

Install the [LikeC4 package](../ForgeTrust.AppSurface.Docs.LikeC4/README.md) to embed architecture diagrams and animated sequence views. Markdown remains the source of the surrounding explanation and the diagram caption.

A package can supply its own fence with `IAppSurfaceDocsMarkdownFenceProvider`. Register providers for the default Docs runtime with `AddAppSurfaceDocsMarkdownFenceProvider<TProvider>()`. A named Docs product uses `AddMarkdownFenceProvider<TProvider>()` on its instance handle before endpoint finalization and also needs the provider implementation registered in the host service collection. Service registration makes the implementation resolvable, while the instance call opts that provider into only the selected Docs product.

```csharp
services.AddSingleton<ArchitectureFenceProvider>();
var architectureDocs = services.AddAppSurfaceDocs("architecture", configuration.GetSection("ArchitectureDocs"));
architectureDocs.AddMarkdownFenceProvider<ArchitectureFenceProvider>();
```

This allows the same directive to resolve different data per instance. Each directive name has one owner within an instance. Directive names are case-insensitive. The built-in [rich-authoring](#rich-authoring) directives `callout`, `tabs`, and `tab` are reserved. Registering a provider that claims one of these names fails during Docs setup.

A provider validates the opening line's operands and returns an optional [`AppSurfaceDocsMarkdownFenceViewer`](AppSurfaceDocsMarkdownFences.cs) and any source diagnostics. The viewer requires an opaque `Payload` of at most 1,048,576 characters and an `AssetId` of 1–128 ASCII letters, digits, hyphens, or underscores. Docs validates these values, parses and sanitizes the caption, renders the trusted mount, and serves the module through the selected instance's asset route. Keep provider render calls stateless and resolve assets using the supplied server-side instance context. A null viewer leaves the caption visible. Supply a source diagnostic when the fence or its generated assets require a correction.

Return a JavaScript module from [`GetAssetAsync`](AppSurfaceDocsMarkdownFences.cs) with `text/javascript`, `application/javascript`, `text/ecmascript`, or `application/ecmascript`. Docs preserves the supplied media type in the live response and export receipt. An unsupported media type makes the asset unavailable in live Docs and blocks project-backed export. Live Docs accepts exact module references from the current and immediately preceding published snapshot of the same instance. This gives browsers one refresh to fetch a module after receiving its page. The route still enforces authorization and asks the provider to verify the file. Project-backed exports accept only the pinned snapshot's references.

For modules that change across rebuilds, a viewer can set `OpenAssetAsync` to a server-side reader for the exact bytes referenced by that render. Docs retains the reader only with the published reference and calls it after authorizing the route. Return a fresh stream on every call. If the original file is missing or has changed, return null. Docs uses `GetAssetAsync` when the viewer omits the reader.

Match mounts and module scripts using the provider and asset data attributes defined by `AppSurfaceDocsMarkdownFenceProtocol`. A module needs its declared dependencies from the same captured generation. Script URLs can move when an exact archive mounts under a prefix. Stable data attributes let the bundled viewer find the right mount after that rewrite. Registering a provider adds no viewer request to pages without a valid fence.

## Harvest Health

### Harvest and host lifetime

Standard legacy and named Docs hosts own their harvest work through shutdown. Stop closes each runtime to new work,
cancels active producers, drops queued rebuilds, and joins harvest, snapshot refresh and progress publishing work within
the host's shutdown budget. Dispose uses the same deadline when waiting for release of the runtime's owned resources,
including named caches and providers mounted for published trees or branding. Release continues after the deadline
if a resource is still disposing. Warnings from failed background work and shutdown run independently of resource cleanup.
Direct host disposal after aborted startup uses the same cleanup path.
Legacy hosts that register a custom `DocAggregator` by type or factory dispose its private harvest lifetime through
dependency injection, including before startup. Use the DI-configured `AppSurfaceDocsOptions` when constructing an
aggregator in a factory so it shares the host's shutdown budget. When supplying an already constructed aggregator as a
singleton instance, its creator owns disposal. In custom legacy hosts, mounted file providers follow the host's
`ApplicationStopping` signal. Call `StopAsync` before disposing a host that mounts these providers.

A request can cancel its own wait while the shared harvest continues for other requests. If the initial harvest faults
while a page is waiting, Docs returns a retry page with HTTP 503 and logs the exception on the host. A custom harvester
should observe its supplied cancellation token during I/O and long loops. If a harvester or custom progress publisher stays
active beyond the host deadline, Docs queues a best-effort incomplete-drain warning and releases its exclusively owned
resources when the work exits. The host can dispose DI-owned harvest dependencies after the deadline, so custom
harvesters should exit promptly when canceled. Docs borrows an application-supplied `IMemo`. For registrations by type or factory,
the DI container disposes the service according to its registered lifetime. For a preconstructed singleton instance,
its creator owns disposal. The custom implementation and its owner are responsible for work it starts privately.
The `IMemo` contract returns a value, so Docs waits for the first read after expiry to build the replacement in the
foreground. Docs tracks those factories and closes publication admission during shutdown.

The built-in [Memo cache](../../Caching/ForgeTrust.AppSurface.Caching/README.md) groups refreshes per Docs runtime.
Each standard runtime uses its own `MemoRefreshScope` for snapshot reads and drainage. The runtime joins the
refreshes registered to its scope, including when the application disposes a borrowed Memo before Docs drains it. Successful
completion and download-source metadata follow a confirmed cache write and the runtime's publication check. If a run
is still current when its snapshot is superseded, progress ends in `Failed` with an
`appsurfacedocs.harvest.aggregate_failed` diagnostic and a superseded message. This can occur during a rebuild. The
next run replaces that progress. Requesting a rebuild while the host runs coalesces requests into at most one pending
rebuild.

`DocAggregator.GetHarvestHealthAsync(CancellationToken)` returns structured health for the same cached harvest snapshot used by docs pages, public sections, and the search index. Hosts should use this API when they need to report whether source-backed docs are healthy, empty by configuration, partially degraded, or unavailable because every harvester failed.

```csharp
var health = await docAggregator.GetHarvestHealthAsync(ct);

foreach (var diagnostic in health.Diagnostics)
{
    var logLevel = diagnostic.Severity switch
    {
        DocHarvestDiagnosticSeverity.Information => LogLevel.Information,
        DocHarvestDiagnosticSeverity.Warning => LogLevel.Warning,
        DocHarvestDiagnosticSeverity.Error => LogLevel.Error,
        DocHarvestDiagnosticSeverity.Critical => LogLevel.Critical,
        _ => LogLevel.Warning
    };

    logger.Log(
        logLevel,
        "AppSurface Docs harvest diagnostic {Code}: {Problem} {Fix}",
        diagnostic.Code,
        diagnostic.Problem,
        diagnostic.Fix);
}
```

The returned `DocHarvestHealthSnapshot` includes:

- `Status`: the aggregate `DocHarvestHealthStatus`.
- `GeneratedUtc`: the timestamp for the cached snapshot generation.
- `RepositoryRoot`: the resolved source root passed to harvesters. Treat this as server-only operational data; redact or omit it before forwarding harvest health to client-visible UI or public APIs.
- `TotalHarvesters`, `SuccessfulHarvesters`, and `FailedHarvesters`: counts for active harvesters that participated in strict aggregate health. Disabled optional harvesters, such as the JavaScript harvester when `AppSurfaceDocs:Harvest:JavaScript:Enabled=false`, are omitted. Default broad JavaScript discovery can still appear in `Harvesters` and diagnostics while staying out of these strict totals unless `StrictHealth=true` or JavaScript `IncludeGlobs` are configured.
- `TotalDocs`: the number of documentation nodes in the final cached docs snapshot after AppSurface Docs post-processing.
- `Harvesters`: one `DocHarvesterHealth` entry per active harvester, including its concrete type name, `DocHarvesterHealthStatus`, raw returned doc count, and optional diagnostic.
- `Diagnostics`: structured `DocHarvestDiagnostic` entries for harvester-level, warning, and aggregate states. AppSurface Docs-created snapshots never expose raw exception messages in diagnostics; exception details stay in host logs.

### Status Contract

`DocHarvestHealthStatus` is intentionally distinct from HTTP or process health:

- `Healthy`: at least one active harvester returned documentation and no harvester failed.
- `Empty`: harvesting completed without failures, but the final docs corpus is empty. This can be valid for an empty repository, a disabled source set, or a host with no registered harvesters.
- `Degraded`: at least one harvester succeeded or returned a valid empty result while another failed, timed out, or canceled. Docs remain usable, but the corpus may be incomplete.
- `Failed`: every active harvester failed, timed out, or canceled. AppSurface Docs returns an empty corpus for compatibility, but the snapshot should be treated as an operational failure.

`DocHarvesterHealthStatus` describes each source contribution:

- `Succeeded`: the harvester returned one or more docs.
- `ReturnedEmpty`: the harvester completed without error and returned no docs.
- `Failed`: the harvester threw while scanning.
- `TimedOut`: the harvester exceeded AppSurface Docs' per-harvester timeout budget.
- `Canceled`: the harvester observed cancellation outside AppSurface Docs' timeout budget.

The public enum numeric values are stable compatibility contracts for consumers that persist, serialize, bind, or compare them. New members may be added later, but existing values must not be reordered or renumbered.

`Healthy` means the strict harvesters completed; it does not mean the snapshot has no warnings. For example, oversized Markdown files and oversized Markdown metadata sidecars emit warning diagnostics while `/docs/_health.json` still returns HTTP `200` with `verification.ok=true` when the remaining docs corpus is otherwise healthy. Consumers that require warning-free docs should inspect `Diagnostics` in addition to the aggregate status.

### Diagnostics

Each `DocHarvestDiagnostic` has a stable `Code`, `Severity`, optional `HarvesterType`, operator-facing `Problem`, likely `Cause`, and suggested `Fix`. Use diagnostic codes for tests, dashboards, and host UI branching instead of parsing log messages.

AppSurface Docs currently emits these codes:

- `DocHarvestDiagnosticCodes.HarvesterTimedOut` (`appsurfacedocs.harvest.harvester_timed_out`)
- `DocHarvestDiagnosticCodes.HarvesterCanceled` (`appsurfacedocs.harvest.harvester_canceled`)
- `DocHarvestDiagnosticCodes.HarvesterFailed` (`appsurfacedocs.harvest.harvester_failed`)
- `DocHarvestDiagnosticCodes.NoHarvesters` (`appsurfacedocs.harvest.no_harvesters`)
- `DocHarvestDiagnosticCodes.AllFailed` (`appsurfacedocs.harvest.all_failed`)
- `DocHarvestDiagnosticCodes.MetadataUnsafeTrustMigrationHref` (`appsurfacedocs.metadata.unsafe_trust_migration_href`)
- `DocHarvestDiagnosticCodes.MarkdownFileTooLarge` (`appsurfacedocs.markdown.file_too_large`)
- `DocHarvestDiagnosticCodes.MarkdownMetadataFileTooLarge` (`appsurfacedocs.markdown.metadata_file_too_large`)
- `DocHarvestDiagnosticCodes.DocReservedRouteCollision` (`appsurfacedocs.routes.reserved_collision`)
- `DocHarvestDiagnosticCodes.DocRouteCollision` (`appsurfacedocs.routes.doc_collision`)
- `DocHarvestDiagnosticCodes.DocRedirectAliasCollision` (`appsurfacedocs.routes.redirect_alias_collision`)
- `DocHarvestDiagnosticCodes.DocImplicitRecoveryAliasCollision` (`appsurfacedocs.routes.implicit_recovery_alias_collision`)
- `DocHarvestDiagnosticCodes.DocInvalidCanonicalSlug` (`appsurfacedocs.routes.invalid_canonical_slug`)
- `DocHarvestDiagnosticCodes.DocInvalidRedirectAlias` (`appsurfacedocs.routes.invalid_redirect_alias`)
- `DocHarvestDiagnosticCodes.DocLossySlugNormalization` (`appsurfacedocs.routes.lossy_slug_normalization`)
- `DocHarvestDiagnosticCodes.LocalizationUnsupportedLocale` (`appsurfacedocs.localization.unsupported_locale`)
- `DocHarvestDiagnosticCodes.LocalizationMissingBase` (`appsurfacedocs.localization.missing_base`)
- `DocHarvestDiagnosticCodes.LocalizationDuplicateVariant` (`appsurfacedocs.localization.duplicate_variant`)
- `DocHarvestDiagnosticCodes.LocalizationLocaleFolderConflict` (`appsurfacedocs.localization.locale_folder_conflict`)
- `DocHarvestDiagnosticCodes.LocalizationFallbackDisabledMissingVariant` (`appsurfacedocs.localization.fallback_disabled_missing_variant`)
- `DocHarvestDiagnosticCodes.LocalizationFallbackConflict` (`appsurfacedocs.localization.fallback_conflict`)
- `DocHarvestDiagnosticCodes.CSharpFileTooLarge` (`appsurfacedocs.csharp.file_too_large`)
- `DocHarvestDiagnosticCodes.PythonFileTooLarge` (`appsurfacedocs.python.file_too_large`)
- `DocHarvestDiagnosticCodes.PythonMissingInclude` (`appsurfacedocs.python.missing_include`)
- `DocHarvestDiagnosticCodes.PythonParserUnavailable` (`appsurfacedocs.python.parser_unavailable`)
- `DocHarvestDiagnosticCodes.PythonParseFailed` (`appsurfacedocs.python.parse_failed`)
- `DocHarvestDiagnosticCodes.PythonPublicBoundaryMissing` (`appsurfacedocs.python.public_boundary_missing`)
- `DocHarvestDiagnosticCodes.PythonPublicBoundaryInvalid` (`appsurfacedocs.python.public_boundary_invalid`)
- `DocHarvestDiagnosticCodes.PythonExportNotSupported` (`appsurfacedocs.python.export_not_supported`)
- `DocHarvestDiagnosticCodes.PythonExportNotFound` (`appsurfacedocs.python.export_not_found`)
- `DocHarvestDiagnosticCodes.PythonSlugCollision` (`appsurfacedocs.python.slug_collision`)
- `DocHarvestDiagnosticCodes.PythonOwnershipInvalid` (`appsurfacedocs.python.ownership_invalid`)
- `DocHarvestDiagnosticCodes.CSharpParseFailed` (`appsurfacedocs.csharp.parse_failed`)
- `DocHarvestDiagnosticCodes.CSharpXmlCommentMalformed` (`appsurfacedocs.csharp.xml_comment_malformed`)
- `DocHarvestDiagnosticCodes.CSharpXmlCommentDepthExceeded` (`appsurfacedocs.csharp.xml_comment_depth_exceeded`)
- `DocHarvestDiagnosticCodes.JavaScriptFileTooLarge` (`appsurfacedocs.javascript.file_too_large`)
- `DocHarvestDiagnosticCodes.JavaScriptParseFailed` (`appsurfacedocs.javascript.parse_failed`)
- `DocHarvestDiagnosticCodes.JavaScriptMissingInclude` (`appsurfacedocs.javascript.missing_include`)
- `DocHarvestDiagnosticCodes.JavaScriptReparsePointSkipped` (`appsurfacedocs.javascript.reparse_point_skipped`)
- `DocHarvestDiagnosticCodes.JavaScriptUnsupportedPublicShape` (`appsurfacedocs.javascript.unsupported_public_shape`)
- `DocHarvestDiagnosticCodes.JavaScriptMalformedPublicDoclet` (`appsurfacedocs.javascript.malformed_public_doclet`)
- `DocHarvestDiagnosticCodes.JavaScriptIncompletePublicDoclet` (`appsurfacedocs.javascript.incomplete_public_doclet`)
- `DocHarvestDiagnosticCodes.JavaScriptIncompletePublicEventDoclet` (`appsurfacedocs.javascript.incomplete_public_event_doclet`)
- `DocHarvestDiagnosticCodes.JavaScriptLifecycleConflict` (`appsurfacedocs.javascript.lifecycle_conflict`)
- `DocHarvestDiagnosticCodes.JavaScriptMalformedLifecycle` (`appsurfacedocs.javascript.malformed_lifecycle`)
- `DocHarvestDiagnosticCodes.JavaScriptEventDocletDispatchMissing` (`appsurfacedocs.javascript.event_doclet_dispatch_missing`)
- `DocHarvestDiagnosticCodes.JavaScriptEventDispatchDocletMissing` (`appsurfacedocs.javascript.event_dispatch_doclet_missing`)
- `DocHarvestDiagnosticCodes.JavaScriptDuplicateAnchor` (`appsurfacedocs.javascript.duplicate_anchor`)

### Oversized source diagnostics

The built-in C#, JavaScript, and Python harvesters apply parser-input byte budgets before decoding source text. This protects source-backed docs snapshots from generated files and accidental large bundles without changing the public path policy contract.

`DocHarvestDiagnosticCodes.CSharpFileTooLarge` (`appsurfacedocs.csharp.file_too_large`) means a policy-approved `.cs` file was skipped before Roslyn parsing because the harvester read more bytes than `AppSurfaceDocs:Harvest:CSharp:MaxFileSizeBytes` allows. The default C# limit is `1048576` bytes. It is intentionally larger than the JavaScript default because authored C# API source commonly carries XML documentation and generated JavaScript bundles are noisier in broad discovery.

Recovery order:

1. Prefer excluding generated C# with `AppSurfaceDocs:Harvest:CSharp:ExcludeGlobs`, or by tightening global `AppSurfaceDocs:Harvest:Paths`.
2. Raise `AppSurfaceDocs:Harvest:CSharp:MaxFileSizeBytes` only for authored source that should become API reference.
3. In CI, read `{DocsRootPath}/_health.json` and branch on diagnostic codes. Block release output when `diagnostics[].code` contains `appsurfacedocs.csharp.file_too_large` for a path that should publish, rather than changing aggregate health semantics.

`DocHarvestDiagnosticCodes.JavaScriptFileTooLarge` keeps the existing JavaScript behavior and default `262144` byte limit. JavaScript strictness is still controlled by `AppSurfaceDocs:Harvest:JavaScript:StrictHealth`, nonempty JavaScript `IncludeGlobs`, and the strict public event option.

`DocHarvestDiagnosticCodes.PythonFileTooLarge` (`appsurfacedocs.python.file_too_large`) means a policy-approved `.py` file was skipped before Tree-sitter parsing because it exceeded `AppSurfaceDocs:Harvest:Python:MaxFileSizeBytes`. The default is `262144` bytes. Python reads no files at all until `AppSurfaceDocs:Harvest:Python:IncludeGlobs` contains at least one usable explicit boundary; see [Python docstring harvesting](#python-docstring-harvesting).

An all-failed snapshot logs one critical message when that snapshot is generated. Reusing the cached health snapshot does not log again. Calling `InvalidateCache()` and then reading docs or harvest health can generate a new snapshot and, if every harvester still fails, a new critical log entry.

### Cancellation and Caching

`GetHarvestHealthAsync(cancellationToken)` observes caller cancellation only while the caller waits for the memoized snapshot. Canceling that wait does not cancel, poison, or evict the shared snapshot computation. A later caller can still receive the completed snapshot.

Health and docs are computed from the same cached snapshot. This is deliberate: a host that reads `GetDocsAsync()` and then `GetHarvestHealthAsync()` sees health for the docs it is serving, not a second harvest with different timing or failures. Use `InvalidateCache()` when an operator explicitly asks AppSurface Docs to refresh source-backed docs.

AppSurface Docs uses an absolute freshness window followed by a bounded stale-while-revalidate window of the same length. After `CacheExpirationMinutes` elapses, requests continue to receive the last good snapshot while one background harvest refreshes the cache. If that refresh succeeds, later reads use the new snapshot; if it fails, the stale snapshot remains available until the stale window ends. A cold start with no previous snapshot still waits for the initial harvest or renders the live harvest observatory.

### Live Harvest Observatory

AppSurface Docs starts the initial harvest in the background by default. If a user reaches a docs page before the first cached snapshot is ready, the request waits briefly and then renders a live harvest observatory instead of holding a blank or apparently hung page. The observatory uses RazorWire Server-Sent Events with replay enabled, so late subscribers receive the latest retained harvest state and continue with live updates.

```json
{
  "AppSurfaceDocs": {
    "Harvest": {
      "StartupMode": "Background",
      "InitialRequestWaitBudgetMilliseconds": 350,
      "TestingPreHarvestDelayMilliseconds": 0,
      "TestingDelayPerHarvesterMilliseconds": 0,
      "TestingDelayPerDocumentMilliseconds": 0
    }
  }
}
```

`AppSurfaceDocs:Harvest:StartupMode` accepts:

- `Background`: default. Startup schedules the memoized initial harvest and returns immediately unless strict failure mode is enabled.
- `Blocking`: startup waits for the initial harvest to complete. Requests share that completed warmup, so the first request serves content even when its wait budget is `0`.
- `Disabled`: startup does not pre-warm the docs cache; the first docs request starts harvest work.

`InitialRequestWaitBudgetMilliseconds` controls how long a docs request waits for the initial harvest before showing the observatory. The default is `350`. Set it to `0` when you want the observatory immediately for any pending first harvest. Set it higher when a host usually harvests quickly and you prefer to avoid showing the progress page for sub-second starts.

The `Testing*Delay*Milliseconds` options are local/manual testing knobs. The defaults are `0`. Set `TestingPreHarvestDelayMilliseconds` to pause after the run is published but before any harvester starts, `TestingDelayPerHarvesterMilliseconds` to pause each active harvester after it reports `Running`, and `TestingDelayPerDocumentMilliseconds` to pace each **real positive parser-output report** by its actual document delta. For example, a report that discovers three documents receives three sequential configured delays; a source unit that yields no documents receives no per-document delay. This intentionally affects the observed local rate and makes the observatory visibly unfold. Do not enable these for production traffic.

The observatory reports a bounded, redacted current state rather than a file event log. Package-owned Markdown, C#, and enabled JavaScript harvesters show a `Waiting`, `Discovering`, `Parsing`, `Finalizing`, or terminal phase, plus source units inspected and document nodes found. A source unit is an accepted parser input that has begun inspection; it can produce zero documents. The page never shows source paths, file names, source text, raw exceptions, stack traces, percentages, or an expected source total.

`Built-in docs/s` is a rolling two-second measurement from those package-owned parser reports only. It is `Measuring…` until a 250 ms observation window with real parser evidence exists, and `0` is a valid measured result when parser work produces no nodes. Custom `IDocHarvester` implementations remain status-only and do not contribute to this rate. Ordinary source/output reports update the retained snapshot at most once every 250 ms; phase and terminal changes publish promptly, and late subscribers converge on the newest replayed snapshot rather than receiving a per-file history. Terminal rows retain the last source-unit count while health status and final document count remain authoritative.

When the harvest completes successfully, AppSurface Docs first publishes the completed observatory state with replay enabled, then publishes a live-only RazorWire `rw-visit` command for active subscribers. Replay stays state-only, so late subscribers see the completed state and the plain continuation link without being auto-navigated by an old command. The completion view also renders a normal return link so no-JavaScript users can continue manually.

The harvest progress stream follows the same route-exposure policy as the operator health endpoints. In Development it is exposed by default. In non-development hosts, `AppSurfaceDocs:Harvest:Health:ExposeRoutes=Always` exposes the harvest diagnostics routes, and `AppSurfaceDocs:Diagnostics:OperatorReadPolicy` is the shared host-owned ASP.NET Core policy for `_harvest`, route inspector, and the docs-owned harvest progress stream.

### Production live harvest stream authorization

Production or preview hosts that want users to see live harvest progress should start with `AppSurfaceDocs:Diagnostics:OperatorReadPolicy`; see [Protect diagnostics reads](#protect-diagnostics-reads). A custom `IRazorWireStreamAuthorizer` or legacy `IRazorWireChannelAuthorizer` registered before `AddAppSurfaceDocs()` can still narrow access after that shared policy succeeds. Use `AppSurfaceDocsStreamAuthorization.IsHarvestProgressChannel(context.Channel)` instead of hardcoding the channel name:

```csharp
using ForgeTrust.AppSurface.Auth;
using ForgeTrust.AppSurface.Docs;
using ForgeTrust.AppSurface.Docs.Services;
using ForgeTrust.RazorWire.Streams;

public sealed class DocsHarvestStreamAuthorizer : IRazorWireStreamAuthorizer
{
    public ValueTask<AppSurfaceAuthResult> AuthorizeAsync(RazorWireStreamAuthorizationContext context)
    {
        if (!AppSurfaceDocsStreamAuthorization.IsHarvestProgressChannel(context.Channel))
        {
            return new ValueTask<AppSurfaceAuthResult>(AppSurfaceAuthResult.Forbidden());
        }

        if (context.HttpContext.User.Identity?.IsAuthenticated != true)
        {
            return new ValueTask<AppSurfaceAuthResult>(AppSurfaceAuthResult.Unauthenticated());
        }

        if (!context.HttpContext.User.IsInRole("DocsOperator"))
        {
            return new ValueTask<AppSurfaceAuthResult>(AppSurfaceAuthResult.Forbidden());
        }

        return new ValueTask<AppSurfaceAuthResult>(AppSurfaceAuthResult.Allowed());
    }
}

services.AddSingleton<IRazorWireStreamAuthorizer, DocsHarvestStreamAuthorizer>();
services.AddAppSurfaceDocs();
```

And enable the harvest diagnostics routes plus the shared read policy:

```json
{
  "AppSurfaceDocs": {
    "Harvest": {
      "Health": {
        "ExposeRoutes": "Always"
      }
    },
    "Diagnostics": {
      "OperatorReadPolicy": "DocsOperatorRead"
    }
  }
}
```

The built-in RazorWire `AllowAll` mode is not treated as production authorization for the AppSurface Docs harvest progress stream. Existing `IRazorWireChannelAuthorizer` implementations still work as legacy allow/deny compatibility when registered before `AddAppSurfaceDocs()` and no `OperatorReadPolicy` is configured. Once `OperatorReadPolicy` is configured, custom stream or channel authorizers may narrow access but cannot bypass the shared read policy. Registering `IRazorWireStreamAuthorizer` after `AddAppSurfaceDocs()` replaces the normal Docs stream wrapper, but the docs-owned harvest stream still passes through the hidden-route and shared read-policy gate before the replacement authorizer can narrow access.

Pitfalls:

- Do not put secrets, absolute filesystem paths, or raw exception details in harvester diagnostics. The observatory uses the same redacted diagnostic shape as harvest health.
- Do not rely on file-level progress counts in v1. The current stream reports harvester-level progress and aggregate document counts.
- Do not retain or replay visit commands. Keep replay enabled only for safe progress state; navigation commands are live-only.
- Do not use `StartupMode=Disabled` for hosts where first navigation latency matters; that preserves the old lazy-harvest behavior.
- Do not assume `ExposeRoutes=Always` authorizes the live progress stream in non-development environments. It exposes harvest diagnostics routes; live progress also needs `Diagnostics:OperatorReadPolicy` or an explicit custom authorizer that narrows the already-gated operator audience.

### Operator Diagnostics Routes

AppSurface Docs reserves a redacted operator health page at `{DocsRootPath}/_health`, a live harvest observatory at `{DocsRootPath}/_harvest`, a rebuild form endpoint at `POST {DocsRootPath}/_harvest/rebuild`, and a machine-readable JSON endpoint at `{DocsRootPath}/_health.json` ahead of the docs catch-all route. The read routes return health or observatory responses by default only when the host environment is `Development`; otherwise they return `404`. Non-development hosts must opt in with `AppSurfaceDocs:Harvest:Health:ExposeRoutes=Always`.

The JSON response uses the camelCase wire form of `AppSurfaceDocsHarvestHealthResponse`:

- `status`: `Healthy`, `Empty`, `Degraded`, or `Failed`.
- `verification.ok`: `true` for `Healthy` and `Empty`; `false` for `Degraded` and `Failed`.
- `verification.httpStatusCode`: `200` for `Healthy` and `Empty`; `503` for `Degraded` and `Failed`.
- `generatedUtc`, harvester counts, total docs, per-harvester status, and redacted diagnostics.

The response omits `RepositoryRoot`, raw exception messages, stack traces, and absolute filesystem paths. Diagnostic `Cause` is included only after harvesters redact it to repository-relative, operator-safe evidence. Health routes set `Cache-Control: no-store, no-cache` so local and CI checks do not pass or fail on stale operator data.

The sidebar health entry follows `AppSurfaceDocs:Harvest:Health:ShowChrome`, which is independent from route exposure. This lets a host expose `_health.json` for a script without advertising the health page in the docs chrome, or show status-only chrome while the reserved health endpoints still return `404`. When chrome is visible but `ExposeRoutes` hides responses for the current environment, AppSurface Docs renders a non-clickable status chip instead of a link.

```json
{
  "AppSurfaceDocs": {
    "Harvest": {
      "Health": {
        "ExposeRoutes": "DevelopmentOnly",
        "ShowChrome": "DevelopmentOnly"
      }
    }
  }
}
```

Allowed exposure values are `DevelopmentOnly`, `Always`, and `Never`. If you set `ExposeRoutes=Always`, the reserved health endpoints become an operator surface in that environment. Protect them with host-owned authentication, authorization, or network controls when they are reachable by untrusted users.

Set `AppSurfaceDocs:Harvest:Health:AuthorizationPolicy` when `_health` and `_health.json` should require a host-owned ASP.NET Core authorization policy before the health response is returned. Blank values are normalized to `null`, which preserves the existing exposure-only behavior. This option protects only the two health read routes; it does not protect `_harvest`, `_harvest/rebuild`, `_routes`, `_routes.json`, metrics, search refresh, or public docs pages.

```json
{
  "AppSurfaceDocs": {
    "Harvest": {
      "Health": {
        "ExposeRoutes": "Always",
        "AuthorizationPolicy": "DocsHealthRead"
      }
    }
  }
}
```

The host owns authentication schemes, identities, cookies, challenges, and policy definitions:

```csharp
builder.Services.AddAuthentication(/* host scheme configuration */);
builder.Services.AddAuthorization(options =>
{
    options.AddPolicy(
        "DocsHealthRead",
        policy => policy.RequireAuthenticatedUser()
            .RequireClaim("scope", "docs.health.read"));
});
```

Register authentication before authorization from the root or host integration module's endpoint-aware middleware hook so endpoint metadata has already been selected and the policy runs before endpoint execution:

```csharp
public sealed class HostWebModule : IAppSurfaceWebModule
{
    public void ConfigureEndpointAwareMiddleware(StartupContext context, IApplicationBuilder app)
    {
        app.UseAuthentication();
        app.UseAuthorization();
    }
}
```

#### Protect diagnostics reads

Use `AppSurfaceDocs:Diagnostics:OperatorReadPolicy` when a non-development host exposes diagnostics reads. This one policy protects `_harvest`, `_routes`, `_routes.json`, and the docs-owned harvest progress stream. It also protects `_health` and `_health.json` when `AppSurfaceDocs:Harvest:Health:AuthorizationPolicy` is not set.

Copy this configuration into a protected operator host:

```json
{
  "AppSurfaceDocs": {
    "Harvest": {
      "Health": {
        "ExposeRoutes": "Always"
      }
    },
    "Diagnostics": {
      "ExposeRouteInspector": "Always",
      "OperatorReadPolicy": "DocsOperatorRead",
      "OperatorWritePolicy": "DocsOperatorWrite"
    }
  }
}
```

Register the matching host policies and normal ASP.NET Core auth middleware:

```csharp
builder.Services.AddAuthentication(/* host scheme configuration */);
builder.Services.AddAuthorization(options =>
{
    options.AddPolicy(
        "DocsOperatorRead",
        policy => policy.RequireAuthenticatedUser()
            .RequireClaim("scope", "docs.operator.read"));

    options.AddPolicy(
        "DocsOperatorWrite",
        policy => policy.RequireAuthenticatedUser()
            .RequireClaim("scope", "docs.operator.write"));
});

public sealed class HostWebModule : IAppSurfaceWebModule
{
    public void ConfigureEndpointAwareMiddleware(StartupContext context, IApplicationBuilder app)
    {
        app.UseAuthentication();
        app.UseAuthorization();
    }
}
```

Verify the setup from a non-development host:

```bash
curl -i https://example.com/docs/_routes.json
curl -i -H "Authorization: Bearer <operator-read-token>" https://example.com/docs/_routes.json
curl -i https://example.com/docs/_harvest
curl -i -X POST https://example.com/docs/_harvest/rebuild
```

Expected results:

- Anonymous diagnostics reads challenge or forbid according to the host auth stack.
- Requests with the read policy succeed for `_harvest`, `_routes`, `_routes.json`, and the harvest progress stream.
- Hidden diagnostics routes still return `404` before authorization when exposure is `DevelopmentOnly` in Production or `Never`.
- `POST _harvest/rebuild` still requires `Diagnostics:OperatorWritePolicy` and anti-forgery; the read policy never authorizes writes.

If `AuthorizationPolicy` names an unregistered policy, or the host omits the authorization middleware, ASP.NET Core treats that as host setup failure. The health JSON shape and health HTTP status-code semantics apply after authorization succeeds; challenges and forbids follow the host's normal authentication and authorization behavior.

The built-in `_health` page renders a trusted maintainer action band when an effective docs operator-write policy is configured. Posting `Rebuild docs` starts a full source-backed harvest when the coordinator is idle, queues exactly one rebuild behind a running harvest, or reports the existing queued rebuild by redirecting back to `_harvest`. The observatory shows the live redacted progress stream when the current request may subscribe to the harvest channel and falls back to a manual continue link when live progress is disabled or JavaScript is unavailable.

`AppSurfaceDocs:Harvest:Health:AuthorizationPolicy` remains a health-only compatibility policy. If both health and diagnostics read policies are configured, health routes use the health-only policy and broader diagnostics routes use `Diagnostics:OperatorReadPolicy`. If a host wants one operator audience for every diagnostics read, set both options to the same policy name or omit the health-only policy.

AppSurface Docs also reserves a route inspector at `{DocsRootPath}/_routes` and a machine-readable JSON endpoint at `{DocsRootPath}/_routes.json`. The inspector shows the public route manifest for the current cached docs snapshot: canonical browser URLs, source-shaped Markdown recovery aliases, declared redirect aliases, and route diagnostics. Add `?path=` to either endpoint to probe a source path, public route, or app-relative docs URL and see whether it resolves directly, redirects through an alias, is hidden, is reserved, or is invalid input.

Route inspector exposure is configured separately from harvest health:

```json
{
  "AppSurfaceDocs": {
    "Diagnostics": {
      "ExposeRouteInspector": "DevelopmentOnly",
      "ShowChrome": "DevelopmentOnly"
    }
  }
}
```

`AppSurfaceDocs:Diagnostics:ExposeRouteInspector` and `AppSurfaceDocs:Diagnostics:ShowChrome` accept `DevelopmentOnly`, `Always`, and `Never`. The defaults are `DevelopmentOnly`, which make the inspector available and discoverable from the sidebar for local development hosts without adding maintainer tooling to public reader navigation. Set `ExposeRouteInspector=Always` only for operator-owned environments that have host-level protection. Set it to `Never` when a development or preview host should reserve the route names but return `404`.

The mental model is:

- `ShowChrome` controls whether the sidebar can advertise diagnostics.
- `ExposeRoutes` and `ExposeRouteInspector` control whether HTTP endpoints respond.
- `Diagnostics:OperatorReadPolicy` controls who may read exposed diagnostics.
- `Diagnostics:OperatorWritePolicy` controls who may perform packaged diagnostics writes.
- Chrome never creates a route.
- Route exposure never implies sidebar discovery or authorization.

| Config key | Default | Protected or exposed surface | Environment behavior | Verify |
| --- | --- | --- | --- | --- |
| `AppSurfaceDocs:Harvest:Health:ExposeRoutes` | `DevelopmentOnly` | Exposes `_health`, `_health.json`, `_harvest`, and the harvest progress stream route family | `Always` exposes outside Development; `Never` returns `404` everywhere | `curl -i /docs/_health.json` and `curl -i /docs/_harvest` |
| `AppSurfaceDocs:Harvest:Health:AuthorizationPolicy` | `null` | Protects `_health` and `_health.json` only | Applies only when health routes are exposed; wins over `OperatorReadPolicy` for health when set | `curl -i /docs/_health.json` with and without health credentials |
| `AppSurfaceDocs:Diagnostics:ExposeRouteInspector` | `DevelopmentOnly` | Exposes `_routes` and `_routes.json` | `Always` exposes outside Development; `Never` returns `404` everywhere | `curl -i /docs/_routes.json` |
| `AppSurfaceDocs:Diagnostics:OperatorReadPolicy` | `null` | Protects `_harvest`, `_routes`, `_routes.json`, harvest progress stream, and health when no health-only policy is set | Applies only to routes already exposed for the environment; blank preserves exposure-only compatibility | `curl -i /docs/_routes.json` anonymously and with read credentials |
| `AppSurfaceDocs:Diagnostics:OperatorWritePolicy` | `null` | Protects `POST _harvest/rebuild` and packaged operator writes | Missing policy denies writes; independent from read exposure | `curl -i -X POST /docs/_harvest/rebuild` |

The built-in sidebar renders a compact `Diagnostics` disclosure when at least one diagnostics row is available for the current host. Human pages are primary: `Harvest health` links to `_health`, and `Route inspector` links to `_routes`. JSON actions stay secondary as `Health JSON` and `Routes JSON`. Static exports and published reader artifacts must not contain the diagnostics disclosure or links to `_health`, `_health.json`, `_routes`, or `_routes.json`.

#### See diagnostics locally

Development defaults need no configuration. Start the docs preview and open the configured docs root:

```bash
appsurface docs preview --repo . --port 5189
```

Open `http://localhost:5189/docs`. The sidebar should show `Diagnostics` above the public docs sections. Opening it should show `Harvest health`, `Health JSON`, `Route inspector`, and `Routes JSON` when the default Development routes are enabled. Run the same host with a Production environment to verify the default reader surface: `Diagnostics` should be absent unless you explicitly opt in.

#### Common diagnostics configurations

Development defaults:

```json
{}
```

Production route-only direct access, without sidebar discovery:

```json
{
  "AppSurfaceDocs": {
    "Diagnostics": {
      "ExposeRouteInspector": "Always",
      "ShowChrome": "Never"
    }
  }
}
```

Production chrome plus routes for a protected operator host:

```json
{
  "AppSurfaceDocs": {
    "Harvest": {
      "Health": {
        "ExposeRoutes": "Always",
        "ShowChrome": "Always"
      }
    },
    "Diagnostics": {
      "ExposeRouteInspector": "Always",
      "ShowChrome": "Always",
      "OperatorReadPolicy": "DocsOperatorRead"
    }
  }
}
```

Health chrome only, with no health route links:

```json
{
  "AppSurfaceDocs": {
    "Harvest": {
      "Health": {
        "ExposeRoutes": "Never",
        "ShowChrome": "Always"
      }
    }
  }
}
```

Disable every built-in diagnostics surface explicitly:

```json
{
  "AppSurfaceDocs": {
    "Harvest": {
      "Health": {
        "ExposeRoutes": "Never",
        "ShowChrome": "Never"
      }
    },
    "Diagnostics": {
      "ExposeRouteInspector": "Never",
      "ShowChrome": "Never"
    }
  }
}
```

Production exposure without `Diagnostics:OperatorReadPolicy` logs a startup warning when AppSurface Docs can see that `_harvest`, `_health`, `_health.json`, `_routes`, or `_routes.json` are exposed in a non-development host. That warning is compatibility-preserving: it does not fail startup because some hosts intentionally enforce access at the application, reverse proxy, or network boundary. Verify that boundary before setting any Production exposure value to `Always` without the shared read policy.

Troubleshooting:

| Symptom | Problem | Likely cause | Fix |
| --- | --- | --- | --- |
| `Diagnostics` is absent in Production | Operators cannot discover diagnostics from the sidebar | Chrome defaults to `DevelopmentOnly` | Set the relevant `ShowChrome=Always` only in a protected host |
| `_routes` or `_harvest` returns `404` | The route is hidden before auth runs | Route exposure is `DevelopmentOnly` in Production or `Never` | Set `AppSurfaceDocs:Diagnostics:ExposeRouteInspector=Always` or `AppSurfaceDocs:Harvest:Health:ExposeRoutes=Always` in a protected host |
| Diagnostics read returns `401` | The caller was challenged | Request is anonymous or missing host credentials | Sign in or send the host credentials required by `Diagnostics:OperatorReadPolicy` |
| Diagnostics read returns `403` | The caller was forbidden | The authenticated identity does not satisfy the configured read policy | Grant the required role/claim or use a maintainer identity |
| Diagnostics read returns `500` | Host auth setup failed | Missing policy name, missing `AddAuthorization`, missing `UseAuthorization`, or missing authentication scheme/handler | Register the policy and middleware from [Protect diagnostics reads](#protect-diagnostics-reads) |
| Live harvest progress falls back to manual continue | The stream subscription was denied | Routes are hidden, the read policy challenged/forbade, or a custom stream authorizer narrowed access | Verify `_harvest` exposure, `Diagnostics:OperatorReadPolicy`, and custom authorizer pass/fail cases |
| Startup logs `AppSurfaceDocsDiagnosticsReadPolicyMissing` | Exposed diagnostics have no package read policy | Production exposure is `Always` without `Diagnostics:OperatorReadPolicy` | Configure the shared read policy or verify host/proxy/network protection |
| Health row has no link | Health chrome is visible but health routes are hidden | `ExposeRoutes` hides responses for the environment | Set `AppSurfaceDocs:Harvest:Health:ExposeRoutes=Always`, or keep status-only intentionally |
| JSON action is absent | The corresponding route response is hidden | The route exposure setting hides the JSON endpoint | Expose the route or leave the JSON action hidden |
| Static export contains diagnostics links | Reader artifact leakage | Export rendered operator chrome into reader artifacts | Treat this as a release blocker and fix rendering/export tests before publishing |

The JSON response uses the camelCase wire form of `AppSurfaceDocsRouteInspectorResponse`:

- `probe`: optional resolution details for the requested `path`.
- `entries`: the exposed public route manifest entries.
- `diagnostics`: route diagnostics copied from the manifest.

The probe normalizer accepts repository-style paths such as `packages/README.md`, public docs routes such as `/docs/packages`, and app-relative paths that include the current `PathBase`. It rejects absolute URLs, protocol-relative URLs, paths outside the configured docs root, and `.` or `..` segments before lookup.

### Pitfalls

- Do not parse logs to infer harvest health. Use `GetHarvestHealthAsync()` and diagnostic codes.
- Do not treat `Empty` as a failure. It means AppSurface Docs found no docs without a failed harvester.
- Do not expect raw exception details in public diagnostics. Use host logs for stack traces and exception messages.
- Do not assume the health routes are ASP.NET Core `IHealthCheck` endpoints. They report documentation harvest health, not whole-application liveness.
- Do not set `ExposeRoutes=Always` on a public host without host-owned protection.
- Do not treat the route inspector as reader navigation or export content. It is an operator diagnostic surface and remains hidden outside Development unless explicitly exposed.
- Do not pass untrusted absolute URLs to `?path=`. The inspector rejects them instead of following or normalizing them.

### Strict Startup Failure

Set `AppSurfaceDocs:Harvest:FailOnFailure` to `true` when a host should fail during startup if the cached harvest-health snapshot is `DocHarvestHealthStatus.Failed`.

```json
{
  "AppSurfaceDocs": {
    "Harvest": {
      "FailOnFailure": true
    }
  }
}
```

Strict mode is built for CI and export hosts that publish docs artifacts. It prevents an all-failed harvest from becoming an empty or untrustworthy release tree. Leave it off for general public runtime hosts unless failing the whole application is the right operational posture for that host.

The startup preflight shares the initial harvest task with docs requests through [AppSurfaceDocsHarvestCoordinator](Services/AppSurfaceDocsHarvestCoordinator.cs). Hosts that remove this optional coordinator continue to warm the normal cached snapshot through `DocAggregator.GetHarvestHealthAsync(CancellationToken)`. Neither path runs a second harvester pipeline. `Healthy`, `Empty`, and `Degraded` snapshots continue startup; only aggregate `Failed` throws `AppSurfaceDocsHarvestFailedException`.

Disabled optional harvesters do not count as successful empty harvesters for strict mode. For example, a disabled JavaScript harvester cannot mask Markdown and C# harvesters that both failed.

`AppSurfaceDocsHarvestFailedException` exposes a redacted `DocHarvestFailureSummary` with status, counts, timestamp, and diagnostic code/severity/problem/fix fields. It omits `RepositoryRoot`, raw exception messages, stack traces, and diagnostic `Cause` text. Host logs can still contain lower-level harvester diagnostics because those logs are operator data, not public exception payload.

## Configuration

AppSurface Docs is still source-backed at runtime in this slice. `AppSurfaceDocs:Mode` should stay `Source`, and `AppSurfaceDocs:Bundle` remains reserved for a later reusable runtime-bundle host. Versioning in this slice does **not** change the runtime source mode; it adds a catalog that mounts already-exported release trees beside the live source-backed preview surface.

### Source-backed docs without versioning

Use the default single-surface configuration when you want the live docs experience rooted directly at `/docs`:

```json
{
  "AppSurfaceDocs": {
    "Mode": "Source",
    "CacheExpirationMinutes": 5,
    "Source": {
      "RepositoryRoot": "/path/to/repo"
    }
  }
}
```

If `AppSurfaceDocs:Source:RepositoryRoot` is omitted, the package falls back to repository discovery from the app content root.

### Harvest path policy

AppSurface Docs harvests from source by default, so every host should be intentional about the repository paths it turns into public documentation. `AppSurfaceDocs:Harvest:Paths` defines the global repository-relative boundary shared by the built-in Markdown and C# harvesters. `AppSurfaceDocs:Harvest:Markdown` and `AppSurfaceDocs:Harvest:CSharp` refine that boundary for one source kind.

```json
{
  "AppSurfaceDocs": {
    "Harvest": {
      "Paths": {
        "IncludeGlobs": [
          "README.md",
          "LICENSE",
          "docs/**/*.md",
          "src/**/*.cs"
        ],
        "ExcludeGlobs": [
          "docs/drafts/**",
          "**/generated/**"
        ],
        "DefaultExclusions": {
          "AllowGlobs": {
            "HiddenDirectories": [
              ".github/workflows/README.md"
            ]
          }
        }
      },
      "Markdown": {
        "IncludeGlobs": [
          "README.md",
          "LICENSE",
          "docs/**/*.md"
        ]
      },
      "CSharp": {
        "IncludeGlobs": [
          "src/**/*.cs"
        ],
        "MaxFileSizeBytes": 1048576,
        "DefaultExclusions": {
          "DisabledGroups": [
            "CSharpExampleSource"
          ]
        }
      }
    }
  }
}
```

Glob syntax is provided by `Microsoft.Extensions.FileSystemGlobbing` and always uses normalized repository-relative paths with `/` separators. AppSurface Docs trims configured patterns, converts `\` to `/`, removes blanks, and deduplicates case-insensitively during `AddAppSurfaceDocs()` post-configuration. Patterns must not be rooted (`/docs/**`, `./docs/**`, `C:/repo/**`), URI-shaped, query or fragment shaped, or contain `..` path segments. Invalid configured patterns fail options validation instead of silently changing the public surface.

Empty include arrays mean "use the built-in candidate set." Nonempty global includes are a real boundary: a Markdown or C# source file must match `Harvest:Paths:IncludeGlobs` before a source-specific include can accept it. Source-specific includes narrow that source kind further. Configured excludes are final denials and win after includes and default-exclusion allows.

AppSurface Docs keeps four package-defined default exclusion groups active when no path config is present:

| Group | Default behavior |
| --- | --- |
| `BuildOutput` | Excludes `node_modules`, `bin`, and `obj` subtrees. |
| `HiddenDirectories` | Excludes dot-prefixed directories such as `.github` and `.codex`, while dot-prefixed files such as `.hidden.md` remain candidates. |
| `TestProjects` | Excludes common test directories and project suffixes such as `Tests`, `.Tests`, `.IntegrationTests`, `-Tests`, and `_Tests`. |
| `CSharpExampleSource` | Excludes C# source under `examples` so sample applications do not become API reference by accident. Markdown in `examples` remains eligible. |

Use `DefaultExclusions:DisabledGroups` when an entire default group should stop applying for a scope. Use `DefaultExclusions:AllowGlobs` when only selected files inside a default group should come back. Group IDs are the names above, not enum ordinals; numeric values such as `0` fail validation instead of mapping to a group. Allows are group-aware: if a path matches both `HiddenDirectories` and `BuildOutput`, it needs an allow for both groups, or one of the groups must be disabled. Configured excludes still win after an allow.

AppSurface Docs also reads repository-owned Git `.gitignore` files by default. This keeps legacy package-manager and generated trees such as `bower_components/`, `dist/`, and `build/` from becoming public docs just because they contain Markdown, C#, or JavaScript files. The ignore policy is loaded lazily for each docs snapshot, follows nested `.gitignore` files only when traversal reaches that directory, and prunes obvious ignored subtrees without enumerating all their files.

VCS ignore rules sit after AppSurface include boundaries and default exclusion groups, but before configured AppSurface excludes. Git negation can only neutralize a previous Git ignore rule. `VcsIgnore:AllowGlobs` can also restore selected VCS-ignored candidates, but those allow globs use AppSurface's normal repository-relative glob syntax, not Git-ignore syntax, and cannot override AppSurface default exclusions or configured excludes.

| Git behavior | AppSurface Docs harvest policy |
| --- | --- |
| Repository `.gitignore` files can ignore generated, package-manager, or build output. | Repository-owned `.gitignore` files under the resolved source root are honored during each source snapshot. |
| `.git/info/exclude` and global excludes are developer- or machine-local. | They are never read, so CI, static export, packaged hosts, and developer machines see the same docs source surface. |
| Git tracked files can still match ignore rules. | AppSurface Docs ignores matching files even if they are tracked, because docs harvesting is source-policy driven rather than index driven. |
| Git can vary case behavior through repository and platform settings. | AppSurface Docs uses ordinal, case-sensitive VCS-ignore matching for reproducible Linux, macOS, and Windows harvests. Configured AppSurface globs remain the package's normal case-insensitive repository-relative globs. |
| Git negation can re-include paths only inside the Git ignore rule stack. | Git negation can neutralize earlier Git ignore rules, and `VcsIgnore:AllowGlobs` can restore selected VCS-only exclusions; neither can bypass AppSurface default exclusions or configured excludes. |

```json
{
  "AppSurfaceDocs": {
    "Harvest": {
      "Paths": {
        "VcsIgnore": {
          "AllowGlobs": [
            "docs/generated-public/**"
          ]
        }
      }
    }
  }
}
```

Disable VCS ignore integration only when the host intentionally wants pre-existing AppSurface behavior:

```json
{
  "AppSurfaceDocs": {
    "Harvest": {
      "Paths": {
        "VcsIgnore": {
          "Enabled": false
        }
      }
    }
  }
}
```

AppSurface Docs reads only repository-owned `.gitignore` files under the resolved source root. It does not read `.git/info/exclude`, global Git excludes, or machine-local ignore state, so source-backed docs are reproducible in CI, static export, and packaged hosts. Tracked files that match `.gitignore` are still ignored by AppSurface Docs; use `VcsIgnore:AllowGlobs` for intentional public docs under ignored paths.

If docs disappear after adopting or upgrading AppSurface Docs, diagnose a single path before changing broad policy:

1. Check the nearest repository-owned `.gitignore` files that cover the missing repository-relative path.
2. If the path is intentionally public but lives under an ignored tree, restore only that surface with `AppSurfaceDocs:Harvest:Paths:VcsIgnore:AllowGlobs`.
3. If a host needs the old harvest behavior while migrating, temporarily set `AppSurfaceDocs:Harvest:Paths:VcsIgnore:Enabled=false`.
4. If the path is still missing, check AppSurface default exclusions and configured `ExcludeGlobs`; those policies still win after VCS-ignore allows.
5. Inspect harvest health diagnostics for the VCS-ignore summary and sample paths, then run the focused parity test when debugging package behavior:

```bash
dotnet test Web/ForgeTrust.AppSurface.Docs.Tests/ForgeTrust.AppSurface.Docs.Tests.csproj --filter AppSurfaceDocsHarvestVcsIgnorePolicyTests --logger "console;verbosity=normal"
```

The dedicated `vcs-ignore-parity.yml` workflow runs that parity suite on Linux, macOS, and Windows so case-sensitive ignore behavior and Git oracle traces stay pinned across supported runner families.

Traversal uses the same policy for Markdown, C#, and JavaScript. AppSurface Docs prunes clear default-excluded or configured `/**` subtrees for speed, but it does not prune just because an include glob might miss; includes are evaluated at file level so a narrow include does not accidentally hide a deeper matching file.

File and directory reparse points, including symlinks and junctions, are skipped before the built-in Markdown, C#, and JavaScript harvesters read or descend into them. This keeps the selected repository root as the source boundary even for untrusted repositories that contain links to files outside the root. When global or JavaScript-specific include roots resolve directly to JavaScript reparse points, the JavaScript harvester emits the redacted `appsurfacedocs.javascript.reparse_point_skipped` diagnostic so operators can replace the link with a real source path, point the include at a non-link source, disable JavaScript harvesting, or provide a custom harvester for a host-owned trust model.

The root `LICENSE` file is a Markdown candidate only when it is not a reparse point, and Markdown sidecar metadata files such as `README.md.yml` are ignored when the sidecar itself is a reparse point. When global includes are configured, the root license still needs to match an include such as `LICENSE`.

To host the same live source surface somewhere else, set the route-family root. With versioning disabled, the live docs root defaults to the route root:

```json
{
  "AppSurfaceDocs": {
    "Routing": {
      "RouteRootPath": "/foo/bar"
    }
  }
}
```

That configuration serves the live docs home at `/foo/bar`, search at `/foo/bar/search`, and the live search index at `/foo/bar/search-index.json`.

### Source-backed docs with published-version routing

Enable versioning when you want the host to keep serving the live unreleased snapshot from source while also mounting exact published release trees under stable public routes:

```json
{
  "AppSurfaceDocs": {
    "Mode": "Source",
    "Source": {
      "RepositoryRoot": "/path/to/repo"
    },
    "Routing": {
      "RouteRootPath": "/foo/bar",
      "DocsRootPath": "/foo/bar/next"
    },
    "Versioning": {
      "Enabled": true,
      "CatalogPath": "artifacts/appsurfacedocs/versions.json"
    }
  }
}
```

The simplest release-store layout keeps the catalog beside the published trees:

```text
artifacts/appsurfacedocs/
  versions.json
  releases/
    1.2.3/
      index.html
      search-index.json
```

With that layout, leave `AppSurfaceDocs:Versioning:TrustedReleaseRootPath` unset and use catalog paths such as `./releases/1.2.3`. When the catalog and exported release trees live in different configured locations, point `TrustedReleaseRootPath` at the operator-owned release store and keep each catalog `exactTreePath` relative to that root:

```json
{
  "AppSurfaceDocs": {
    "Versioning": {
      "Enabled": true,
      "CatalogPath": "config/appsurfacedocs/versions.json",
      "TrustedReleaseRootPath": "/srv/appsurface-docs/releases"
    }
  }
}
```

The route-family root owns the stable entry alias, archive, and exact release routes. The docs root owns the live source-backed preview. In the example above, `/foo/bar` is the recommended-release alias, `/foo/bar/versions` is the archive, `/foo/bar/v/{version}` serves immutable release trees, and `/foo/bar/next` remains the live preview.

### Route contract

AppSurface Docs keeps two roots on purpose:

- `AppSurfaceDocs:Routing:RouteRootPath` is the route-family root. It owns the stable entry alias, public archive, and exact-version release routes.
- `AppSurfaceDocs:Routing:DocsRootPath` is the live source-backed docs root. It owns current docs pages, the current search shell, and the current `search-index.json`.

Default routing:

| Configuration | Route root | Live docs root | Archive | Exact versions |
| --- | --- | --- | --- | --- |
| Versioning off, no routing config | `/docs` | `/docs` | `/docs/versions` | `/docs/v/{version}` |
| Versioning on, no routing config | `/docs` | `/docs/next` | `/docs/versions` | `/docs/v/{version}` |
| Versioning off, `RouteRootPath=/foo/bar` | `/foo/bar` | `/foo/bar` | `/foo/bar/versions` | `/foo/bar/v/{version}` |
| Versioning on, `RouteRootPath=/foo/bar` | `/foo/bar` | `/foo/bar/next` | `/foo/bar/versions` | `/foo/bar/v/{version}` |
| Versioning on, `RouteRootPath=/` | `/` | `/next` | `/versions` | `/v/{version}` |

`DocsRootPath` can be configured explicitly, but AppSurface Docs does not infer `RouteRootPath` by stripping `/next` or any other suffix. If you want versioned docs under `/foo/bar`, configure `RouteRootPath=/foo/bar`; setting only `DocsRootPath=/foo/bar/next` keeps the route family at the default `/docs`.

AppSurface Docs registers only the configured docs routes. It does not add a generic `{controller}/{action}` fallback to the host application, so custom docs roots stay isolated from other modules and application routes.

When versioning is enabled and the catalog proves the recommended release points at a healthy public exact tree, the route root is a friendly alias for that same frozen tree. It is not a redirect. Reader navigation, search config, search-index paths, static assets, and frozen-manifest alias redirects stay rooted at the alias, but `<link rel="canonical">` metadata points at the exact-version route. For example, `/docs/guide` serves the recommended tree with canonical `/docs/v/1.2.3/guide`; `/foo/bar/guide` canonicalizes to `/foo/bar/v/1.2.3/guide`; and a root-mounted docs family serves `/guide` with canonical `/v/1.2.3/guide`.

### Public canonical origin

Set `AppSurfaceDocs:Routing:PublicOrigin` when a preview or export host listens on one origin but published metadata should name another origin:

```json
{
  "AppSurfaceDocs": {
    "Routing": {
      "PublicOrigin": "https://docs.example.com"
    }
  }
}
```

`PublicOrigin` affects canonical metadata only. AppSurface Docs still chooses the page route from `RouteRootPath`, `DocsRootPath`, versioning settings, and page metadata before joining that route to the configured origin. For example, `PublicOrigin=https://docs.example.com` and the default docs root render a detail page canonical href such as `https://docs.example.com/docs/guides/intro`.

Mounted published trees follow the same rule. If `PublicOrigin` is set, canonical hrefs for exact archives and recommended aliases are emitted as absolute URLs under that origin and do not receive the current request `PathBase`. If `PublicOrigin` is unset, app-relative exported canonical links remain app-relative and preserve the existing `PathBase` behavior; absolute exported canonical links keep their exported origin while AppSurface Docs rewrites only the path to the active canonical root.

Use `PublicOrigin` for static export, reverse-proxied docs hosts, and CI hosts that crawl an internal loopback URL while publishing to a stable public domain. Leave it unset for local preview, ephemeral review apps, or deployments where AppSurface Docs should keep app-relative canonical links.

Configure only the origin: scheme, host, and optional port. Values such as `https://docs.example.com/docs`, `https://docs.example.com?x=1`, `https://user:pass@docs.example.com`, or `ftp://docs.example.com` are invalid. Put route paths in `RouteRootPath` and `DocsRootPath`, not in `PublicOrigin`.

### Route references

Consumers should resolve `DocsUrlBuilder` and use `DocsUrlBuilder.Routes` instead of hardcoding route strings:

```csharp
var routes = app.Services.GetRequiredService<DocsUrlBuilder>().Routes;
var home = routes.Home;
var search = routes.Search;
var searchIndexRefresh = routes.SearchIndexRefresh;
var searchIndexRefreshMethod = routes.SearchIndexRefreshMethod; // POST
var healthJson = routes.HealthJson;
var routeInspectorJson = routes.RouteInspectorJson;
```

`AppSurfaceDocsRouteReferences` contains `Home`, `Search`, `SearchIndex`, `SearchIndexRefresh`, `SearchIndexRefreshMethod`, `Harvest`, `HarvestRebuild`, `HarvestRebuildMethod`, `Versions`, `Health`, `HealthJson`, `RouteInspector`, and `RouteInspectorJson`. These values are app-relative. Apply `HttpRequest.PathBase`, `Url.PathBaseAware(...)`, or the host's equivalent presentation helper only at browser-facing boundaries.

The built-in search shell uses those route references for both the enhanced search runtime and the server-rendered recovery surface. Starter query chips render as real links to `Routes.Search` with `?q=` state. Search browse recovery is search-only: it can choose representative documents from the harvested snapshot, then fills remaining space with the harvest-free recovery links for Start Here, Packages, and Docs home. Public reader retry should use `Routes.SearchIndex`; operator UI should submit a browser form to `Routes.SearchIndexRefresh` with `Routes.SearchIndexRefreshMethod`.

Embedded hosts decide their own app-wide browser error UX. The reusable `ForgeTrust.AppSurface.Docs` package registers docs routes and route references, but it does not install a docs-aware application `404` page. Hosts that want stale-docs recovery should opt into AppSurface Web conventional browser status pages, add their own `~/Views/Shared/404.cshtml`, use `BrowserStatusPageModel` for status/original-path context, and render a small harvest-free link set from route contracts: Search, Start Here, Packages, and Docs home. Do not derive recovery links from `BrowserStatusPageModel.OriginalPath`, and do not move search's snapshot-derived representative-document fallback into a standalone `404` page. Optional browse links in sparse static exports should be marked `data-rw-export-ignore="true"` unless the export seeds those routes.

### Document route identity

AppSurface Docs assigns each cached snapshot a route identity catalog. The catalog keeps source identity separate from browser-facing route identity, so authors can keep Markdown source links portable while readers see structured URLs.

Default route behavior:

- Markdown files publish without `.md.html`. For example, `start-here/appsurface-evaluator.md` publishes at `{DocsRootPath}/start-here/appsurface-evaluator`.
- `README.md`, `README.markdown`, `index.md`, and `index.markdown` collapse to their containing directory. For example, `packages/README.md` publishes at `{DocsRootPath}/packages`.
- Source-shaped Markdown requests for public pages, including copy-pasted paths such as `{DocsRootPath}/packages/README.md` or `{DocsRootPath}/guides/start.md`, permanently redirect to the clean public route. Collision losers and reserved-route conflicts still stay non-public.
- The repository-root README represents the docs home and appears in search as `{DocsRootPath}`. It is not rendered through `/README.md`.
- Generated API docs and other non-Markdown docs keep the existing `.html` route shape, such as `{DocsRootPath}/Namespaces/ForgeTrust.AppSurface.Web.html`.
- Fragments stay fragments. A harvested source path like `guides/intro.md#setup` publishes as `{DocsRootPath}/guides/intro#setup`.

AppSurface Docs reserves document routes that belong to chrome, diagnostics, health, harvest operations, search, sections, versions, and assets. The reserved set includes the docs home, `search`, `search-index.json`, `_harvest`, `_harvest/rebuild`, `_health`, `_health.json`, `_routes`, `_routes.json`, `search.css`, `search-client.js`, `outline-client.js`, `rich-authoring-client.js`, `minisearch.min.js`, `versions`, and the `sections/`, `_harvest/`, and `v/` route prefixes. Docs that resolve to reserved routes remain internally available for source lookup, but they are not public document winners and emit route diagnostics.

Markdown route segments are normalized deterministically: Unicode is folded where possible, non-spacing marks are removed, ASCII letters are lower-cased, dots are preserved, and unsafe separators become hyphens. When that conversion is lossy, AppSurface Docs emits `DocLossySlugNormalization` so authors can decide whether to set an explicit route.

Use `canonical_slug` when the source path is not the right reader-facing URL:

```yaml
title: Should I Use AppSurface?
canonical_slug: start-here/evaluator
```

Use `redirect_aliases` for deliberate migrations:

```yaml
title: Should I Use AppSurface?
canonical_slug: start-here/evaluator
redirect_aliases:
  - start-here/appsurface-evaluator
  - start-here/appsurface-evaluator.md.html
```

`canonical_slug` and `redirect_aliases` are docs-root-relative route paths. Do not include a query string, fragment, leading docs root, host name, or provider syntax such as Netlify splats, placeholders, query conditions, or forced-status suffixes. Canonical slugs use the same deterministic segment normalization as source-derived Markdown routes. Redirect aliases preserve their literal authored route text after separator cleanup, so legacy URLs such as `Old_Path/Guide.md.html` keep their existing shape instead of being slugified. Aliases redirect permanently to the public canonical route and preserve the request query string. Public Markdown source paths such as `/docs/foo.md` and `/docs/foo.md.html` also redirect to the clean route so GitHub-style copy-pasted links recover automatically. Use `redirect_aliases` for non-source legacy URLs, renamed pages, and old route shapes that are not already implied by the source path. Declared aliases that try to shadow another public Markdown source path are ignored with a `DocRedirectAliasCollision` diagnostic so copy-pasted source URLs keep pointing at their owning page. Use `aliases` metadata for search/discovery terms; use `redirect_aliases` only for old browser URL routes that should redirect. When publishing with `--redirects netlify`, two aliases that differ only by percent encoding must resolve to the same canonical route or export fails.

The cached route identity catalog also exposes a route manifest for exporters. Each manifest entry contains the public canonical live URL, source-shaped Markdown recovery aliases such as `/docs/foo.md` and `/docs/foo.md.html`, declared redirect aliases, and route diagnostics from the final public route catalog. Static AppSurface Docs export consumes that manifest after the snapshot is fully aggregated, so namespace README merging, collision handling, and reserved-route filtering have already selected the same public winners that the live controller serves. When a source-shaped recovery alias would shadow another public route, AppSurface Docs omits that alias from the manifest and emits `DocImplicitRecoveryAliasCollision`. Source-shaped paths under reserved routes, such as `versions/switch/`, are not emitted as aliases even when the document has a valid canonical route elsewhere.

Static export materializes manifest aliases instead of copying page bodies to every legacy path. The default HTML strategy writes alias files that point at the canonical artifact with a canonical link and meta refresh, while the canonical page keeps the real content. The Netlify strategy writes exact `_redirects` rules from the live alias route to the live canonical route. Both strategies preserve recoverability for source-shaped URLs pasted from the repository without creating duplicate SEO surfaces or letting stale alias pages drift away from the clean route.

### Localization foundation

AppSurface Docs has a source-backed localization foundation for hosts that need multilingual docs without changing the current browser-visible contract yet. Localization is disabled by default. When enabled, AppSurface Docs validates configured locales, reads locale metadata from Markdown front matter and sidecars, infers translation sets for colocated files such as `README.fr.md`, builds an internal locale graph, emits stable diagnostics, and reserves a search projection seam. Phase 1 does not add visible language switchers, fallback pages, localized route matching, localized SEO tags, or locale-filtered search results.

Enable it under `AppSurfaceDocs:Localization`:

```json
{
  "AppSurfaceDocs": {
    "Localization": {
      "Enabled": true,
      "DefaultLocale": "en",
      "Locales": [
        {
          "Code": "en",
          "Label": "English",
          "Lang": "en-US",
          "Direction": "Ltr",
          "RoutePrefix": "en"
        },
        {
          "Code": "fr",
          "Label": "Français",
          "Lang": "fr-FR",
          "Direction": "Ltr",
          "RoutePrefix": "fr"
        }
      ],
      "RouteMode": "LocalePrefix",
      "FallbackMode": "DefaultLocaleWithNotice",
      "SearchMode": "ActiveLocale"
    }
  }
}
```

Author localization metadata either as friendly top-level keys or as a nested `localization:` block:

```yaml
---
title: Getting started
locale: fr
translation_key: guides/getting-started
localized_title: Démarrer
locale_fallback: Disabled
---
```

```yaml
---
title: Getting started
localization:
  locale: fr
  translation_key: guides/getting-started
  localized_title: Démarrer
  locale_fallback: Disabled
---
```

The supported metadata shape is:

- `locale`: optional BCP-47 locale code. It must match a configured `Locales[].Code` when localization is enabled.
- `translation_key`: optional stable identity shared by all translations of the same page. Use a route-like value such as `guides/getting-started`.
- `localized_title`: optional title for locale-aware UI surfaces. The current page title still follows the existing `title`, H1, and fallback resolution.
- `locale_fallback`: optional per-page fallback mode. Supported values are `DefaultLocaleWithNotice` and `Disabled`.

Inference behavior:

- A configured suffix such as `README.fr.md` infers locale `fr` and groups with `README.md`.
- A suffix that looks like a culture tag but is not configured emits `LocalizationUnsupportedLocale` and is excluded from the locale graph so it cannot masquerade as default-locale content.
- A locale-prefixed folder such as `fr/guides/start.md` infers locale only when the page also authors `translation_key`; this avoids treating ordinary folders as language roots by accident.
- A locale-prefixed folder that disagrees with authored `locale` emits `LocalizationLocaleFolderConflict`, and authored metadata wins.
- A localized suffix variant without its base/default-locale document emits `LocalizationMissingBase`.
- Two documents with the same `translation_key` and locale emit `LocalizationDuplicateVariant`.
- A translation set with `locale_fallback: Disabled` or global `FallbackMode: Disabled` emits `LocalizationFallbackDisabledMissingVariant` when a configured locale has no variant.

Decision guidance:

- Prefer colocated files such as `README.md` and `README.fr.md` when translations should stay next to the source page and remain readable in GitHub.
- Prefer explicit `translation_key` when translated source paths differ substantially, when locale folders are used, or when the source file name is not stable enough to identify the concept.
- Keep `RoutePrefix` to one safe segment such as `fr` or `pt-br`. AppSurface Docs rejects prefixes that collide with reserved docs routes such as `search`, `versions`, and `v`.
- Keep exact published-version localization out of this contract for now. Localized release exports need their own immutable artifact design.

Pitfalls:

- Do not expect enabling localization to create visible `/fr/...` pages yet. The internal graph can produce route candidates, but request routing and fallback rendering are follow-up work.
- Do not use locale folder inference without `translation_key`. AppSurface Docs deliberately fails closed so a folder named `fr` can still be ordinary content.
- Do not reuse a `translation_key` for unrelated pages. It is the identity that future switchers, fallback routes, and search grouping will depend on.
- Do not parse diagnostic messages. Branch on `DocHarvestDiagnosticCodes.Localization*` constants.

### Option reference

- `AppSurfaceDocs:Mode`
  - Keep this at `Source` in this slice.
  - `Bundle` still validates as unsupported because reusable request-time bundle hosting is deferred.
- `AppSurfaceDocs:Source:RepositoryRoot`
  - Optional absolute or app-relative repository root for source harvesting.
  - When omitted, AppSurface Docs falls back to repository discovery from the content root.
- `AppSurfaceDocs:Identity:DisplayName`
  - Optional visible product name for the document title and docs chrome.
  - Defaults to `Documentation` when omitted or blank so built-in docs chrome starts with a short title.
  - Razor views HTML-encode this as plain text; do not put markup here.
  - Long display names are clipped with an ellipsis inside the built-in sidebar and mobile header instead of expanding the chrome outside its bounds.
- `AppSurfaceDocs:Identity:Wordmark:HighlightText`
  - Optional substring of the resolved display name that the built-in docs chrome highlights.
  - Defaults to no highlight.
  - Use this when the publishing repository wants a specific product wordmark treatment, such as highlighting `Surface` in a shorter `AppSurface` display name.
  - The value must match part of the resolved display name using ordinal comparison. Only the first occurrence is highlighted.
- `AppSurfaceDocs:Identity:Wordmark:HighlightColor`
  - Optional CSS hex color for the highlighted wordmark substring, such as `#3b82f6`.
  - Defaults to the surrounding wordmark text color.
  - Requires `AppSurfaceDocs:Identity:Wordmark:HighlightText`; otherwise AppSurface Docs rejects the configuration because the color has no visible target.
  - CSS color names, functions, custom properties, semicolon-delimited declarations, and non-hex values are rejected.
- `AppSurfaceDocs:Identity:HomeHref`
  - Optional brand-link target for the built-in docs chrome.
  - Defaults to the configured docs home route.
  - Must be an app-root path such as `/docs` or an application-relative path such as `~/docs`.
  - Remote URLs, relative paths, query strings, fragments, protocol-relative URLs, and unsafe schemes are rejected during startup validation.
  - Also applies to [mounted published releases](#older-archives-and-root-level-links). When set, the brand link on every page served from `/docs/v/{version}` or a release alias points here, so a site with its own home page (for example `HomeHref: /`) stays reachable from released docs. When unset, each release's brand link keeps pointing at that release's docs root.
- `AppSurfaceDocs:Identity:Logo:Path`
  - Optional logo image path rendered beside the display name in the built-in docs chrome and as the root landing page hero mark.
  - Must be an app-root path such as `/branding/docs-logo.svg` or an application-relative path such as `~/branding/docs-logo.svg`.
  - This is a browser URL path, not a filesystem path.
  - Remote URLs, relative paths, query strings, fragments, backslashes, and traversal segments are rejected.
- `AppSurfaceDocs:Identity:Logo:AltText`
  - Optional accessible text for logo-only renderers that consume the resolved identity.
  - Defaults to the resolved display name when omitted or blank.
  - The built-in AppSurface Docs chrome renders configured logo images as decorative because the visible display name is rendered in the same brand link.
- `AppSurfaceDocs:Identity:Favicon:SvgPath`
  - Optional SVG favicon path.
  - Uses the same app-root or `~/` path rules as the logo.
  - This is a browser URL path, not a filesystem path.
- `AppSurfaceDocs:Identity:Favicon:IcoPath`
  - Optional ICO favicon path.
  - Uses the same app-root or `~/` path rules as the logo.
  - This is a browser URL path, not a filesystem path.
- `AppSurfaceDocs:Identity:Favicon:PngPath`
  - Optional PNG favicon path.
  - Uses the same app-root or `~/` path rules as the logo.
  - This is a browser URL path, not a filesystem path.
- `AppSurfaceDocs:Identity:BrandingAssets:DirectoryPath`
  - Optional filesystem directory that AppSurface Docs serves for consumer-owned logos, favicons, and related brand assets.
  - May be absolute, relative to `AppSurfaceDocs:Source:RepositoryRoot` when configured, or relative to the host content root otherwise.
  - This is a server filesystem path, not a browser URL path.
  - Serves only common web image and icon extensions by default: `.avif`, `.gif`, `.ico`, `.jpg`, `.jpeg`, `.png`, and `.webp`.
  - Keep this as a dedicated public branding directory, not a broad repository or deployment root.
  - Leave this blank when the owning application serves `Logo:Path` and `Favicon:*Path` itself.
- `AppSurfaceDocs:Identity:BrandingAssets:RequestPath`
  - Optional URL prefix for the configured branding asset directory.
  - Defaults to `/branding`.
  - Uses the same app-root or `~/` path rules as the logo and must not be the application root.
  - Override this only when `/branding` conflicts with an owning application route.
- `AppSurfaceDocs:Identity:BrandingAssets:AllowSvgAssets`
  - Optional trust opt-in for serving `.svg` files from the configured branding asset directory.
  - Defaults to `false`.
  - Enable this only when the SVG files are operator-owned, reviewed, and trusted to run under the docs application origin.
  - Standard SVG optimization does not make arbitrary SVG safe; optimization is not sanitization.

Use `Identity:BrandingAssets` when AppSurface Docs should serve brand files from a repository-owned or mounted directory.
For example, with `DirectoryPath` set to `branding` and the default `RequestPath` of `/branding`, the file
`branding/docs-logo.png` is rendered with `Logo:Path` set to `/branding/docs-logo.png`. AppSurface Docs does not join
`Logo:Path` or `Favicon:*Path` with `DirectoryPath`; those path options are the browser URLs that users and crawlers
request.

To serve trusted SVG branding assets through AppSurface Docs, opt in explicitly:

```json
{
  "AppSurfaceDocs": {
    "Identity": {
      "Logo": {
        "Path": "/branding/docs-logo.svg"
      },
      "BrandingAssets": {
        "DirectoryPath": "branding",
        "AllowSvgAssets": true
      }
    }
  }
}
```

Leave `AllowSvgAssets` disabled for tenant-managed, package-provided, user-uploaded, or otherwise less-trusted branding
directories. If a deployment needs sanitized SVG, sanitize and review those files before they are copied into the branding
directory; AppSurface Docs does not run an SVG sanitizer in this slice.

Leave `Identity:BrandingAssets:DirectoryPath` blank when the owning application already serves the logo or favicon URL.
For example, a host that serves `/assets/docs-logo.svg` itself can set `Logo:Path` to `/assets/docs-logo.svg` without
mounting a branding directory through AppSurface Docs.

When no favicon paths are configured, AppSurface Docs renders the packaged AppSurface Docs document-layers SVG mark as
the default favicon. Standalone AppSurface Docs hosts also serve that same SVG mark at `/favicon.ico` so the browser's
conventional root favicon probe succeeds before or alongside the rendered `<link rel="icon">` metadata. When
`AppSurfaceDocs:Identity:Favicon:SvgPath` is configured in a standalone host, `/favicon.ico` redirects to that SVG path so
the conventional browser probe matches the configured favicon. Embedded hosts do not claim `/favicon.ico`; the owning
application keeps control of its app-wide favicon. If you configure any custom favicon path, the built-in layout renders
only the configured entries, and the host is responsible for serving those files. Use `Identity:BrandingAssets` when those
files should come from a repository-owned or deployment-mounted directory instead of the owning application's normal
static web assets.

- `AppSurfaceDocs:Theme:Preset`
  - Optional compatibility preset for package-owned docs chrome.
  - Defaults to `AppSurfaceDark`.
  - Supported values are `AppSurfaceDark`, `GraphiteDark`, and `AppSurfaceLight`.
  - Unknown enum values fail startup validation and list the supported values.
- `AppSurfaceDocs:Theme:Colors:AccentColor`
  - Optional CSS hex color for primary accent text, active states, and highlights.
  - Blank values use the selected preset default.
  - Must meet text contrast checks against the selected preset's package-owned shell backgrounds.
- `AppSurfaceDocs:Theme:Colors:AccentStrongColor`
  - Optional CSS hex color for focus rings, selected-state fills, and high-emphasis borders.
  - Blank values use the selected preset default.
  - Must meet UI contrast checks against the selected preset's package-owned shell backgrounds.
- `AppSurfaceDocs:Theme:Colors:LinkColor`
  - Optional CSS hex color for standard prose and chrome links.
  - Blank values use the selected preset default.
  - Must meet text contrast checks against the selected preset's package-owned shell backgrounds.
- `AppSurfaceDocs:Theme:Colors:VisitedLinkColor`
  - Optional CSS hex color for visited prose links.
  - Blank values use the selected preset default.
  - Must meet text contrast checks against the selected preset's package-owned shell backgrounds.
- `AppSurfaceDocs:Theme:Layout:Density`
  - Optional repeated-chrome density.
  - Defaults to `Comfortable`.
  - `Compact` reduces repeated sidebar, search, metadata, and adjacent chrome spacing without reducing Markdown prose line height or mobile touch-target floors.
- `AppSurfaceDocs:Theme:Layout:Chrome`
  - Optional brand/sidebar/header chrome compactness.
  - Defaults to `Standard`.
  - `Compact` reduces package-owned brand, sidebar, and header spacing while preserving search visibility, keyboard order, and mobile navigation hierarchy.

Minimal theme configuration:

```json
{
  "AppSurfaceDocs": {
    "Theme": {
      "Preset": "GraphiteDark"
    }
  }
}
```

Full v1 theme configuration:

```json
{
  "AppSurfaceDocs": {
    "Theme": {
      "Preset": "GraphiteDark",
      "Colors": {
        "AccentColor": "#38bdf8",
        "AccentStrongColor": "#a5b4fc",
        "LinkColor": "#93c5fd",
        "VisitedLinkColor": "#c4b5fd"
      },
      "Layout": {
        "Density": "Compact",
        "Chrome": "Compact"
      }
    }
  }
}
```

Environment variable spelling follows the normal double-underscore configuration convention, such as `AppSurfaceDocs__Theme__Preset=GraphiteDark`, `AppSurfaceDocs__Theme__Colors__AccentColor=#38bdf8`, and `AppSurfaceDocs__Theme__Layout__Density=Compact`. A complete fixed-light configuration uses `AppSurfaceDocs__Theme__Preset=AppSurfaceLight`, `AppSurfaceDocs__Theme__Colors__AccentColor=#1e3a8a`, `AppSurfaceDocs__Theme__Colors__AccentStrongColor=#1e40af`, `AppSurfaceDocs__Theme__Colors__LinkColor=#1e3a8a`, and `AppSurfaceDocs__Theme__Colors__VisitedLinkColor=#5b21b6`.

Theme validation is part of the public contract. `Theme`, `Theme:Colors`, and `Theme:Layout` must not be null. Color values must be CSS hex colors, not CSS functions, variables, color names, or style declarations. Contrast failures name the config path, configured value, required ratio, tested preset background, and a fix hint so maintainers can correct the value without inspecting generated CSS.

Use theme options when the host wants branded docs without owning views. `AppSurfaceDark` is the default Docs-local preset and also the bridge to a registered shared AppSurface theme pair; see [Theme pairs migration](#theme-pairs-migration). `GraphiteDark` remains a separate Docs-local fixed-dark preset. `AppSurfaceLight` is an additive fixed light preset with the same four validated color roles and no visitor-controlled appearance behavior. Do not use these options for arbitrary text or surface overrides, selector-level CSS compatibility, external theme packages, or a bespoke documentation template. Static exports and published release archives freeze the resolved theme variables in exported HTML, so host config changes do not rewrite already-exported archives.

### Fixed AppSurfaceLight configuration

Use this contrast-validated light recipe when a host needs a fixed light Docs surface without replacing package views or CSS:

```json
{
  "AppSurfaceDocs": {
    "Theme": {
      "Preset": "AppSurfaceLight",
      "Colors": {
        "AccentColor": "#1e3a8a",
        "AccentStrongColor": "#1e40af",
        "LinkColor": "#1e3a8a",
        "VisitedLinkColor": "#5b21b6"
      }
    }
  }
}
```

Docs resolves the selected preset into its complete package-owned token graph, applies only the four supported direct roles, and then regenerates dependent fills, borders, and focus treatment. `AppSurfaceLight` is fixed: it does not enable a visitor switcher, a cookie, local storage, a preference bootstrap script, or an additional stylesheet. It serializes `color-scheme: light` and the resolved package variables before `site.gen.css` and `search.css`, so live pages and static exports freeze the same configuration. The preset name, role coverage, validation behavior, and deterministic output are stable; exact package-owned palette values may evolve intentionally with release notes and visual verification. Do not treat raw `--docs-*` variables as an external override surface. Choose the [theme-pairs migration](#theme-pairs-migration) for host-owned System/Light/Dark preferences, or the [deliberate whole-layout override boundary](#default-razor-layout-and-deliberate-host-overrides) when a host needs broader surface or syntax control.

### Theme pairs migration

Docs is a first-class theme-pairs surface. Keep `AppSurfaceDark` as the Docs preset (it remains the default); do not configure the Docs-local `GraphiteDark` preset for this bridge. Register the evidence-gated shared Graphite pair, then the Web adapter, before `AddAppSurfaceDocs()` runs:

```csharp
using ForgeTrust.AppSurface.Docs;
using ForgeTrust.AppSurface.Web;
using ForgeTrust.AppSurface.Theming;

services.AddAppSurfaceTheming(options =>
{
    options.DefaultTheme = new AppSurfaceThemeId("graphite");
    options.DefaultMode = AppSurfaceThemeMode.System;
    options.Pairs.Add(AppSurfaceThemePair.Graphite());
});
services.AddAppSurfaceWebTheming();
services.AddAppSurfaceDocs();
```

The shared Graphite pair supplies Light/Dark semantic tokens to the bridge; the Docs package keeps its `--docs-*` variables internal and maps them to those roles. The registration-time token validation covers the applicable WCAG contrast thresholds for both branches. If the host deliberately overrides the Docs layout or resolver and bypasses this ordering, it owns the resulting unsafe fallback and must restore the complete Web root/head plus Docs-critical theme mapping.

To offer the browser-local appearance picker demonstrated by the Docs consumer fixture, replace the explicit Web call with the opt-in preference adapter before `AddAppSurfaceDocs()`. This browser-local choice is independent of the shared pair and never selects the Docs-local `GraphiteDark` preset:

```csharp
services.AddAppSurfaceTheming(options =>
{
    options.DefaultTheme = new AppSurfaceThemeId("graphite");
    options.DefaultMode = AppSurfaceThemeMode.System;
    options.Pairs.Add(AppSurfaceThemePair.Graphite());
});
services.AddAppSurfaceWebThemePreferences(options => options.StorageKey = "docs-theme");
services.AddAppSurfaceDocs();
```

This keeps one canonical page and one static tree per Docs version. It is origin-scoped browser storage only: Light and Dark never change Docs routes, archive routes, canonical metadata, raw Markdown downloads, cookies, account state, cache keys, or server rendering. When Docs uses the shared pair through the default `AppSurfaceDark` bridge, the layout includes a hidden native `System`/`Light`/`Dark` radio group that the opt-in bootstrap reveals after binding. The fixed `GraphiteDark` compatibility preset stays dark and deliberately omits that control; hosts that do not opt in also retain the legacy dark behavior. See the [Web preference guide](../ForgeTrust.AppSurface.Web/README.md#browser-local-theme-preferences) for the precedence, localizable status event, no-script behavior, privacy boundary, forced-colors guidance, and rollback.

| Before | After |
| --- | --- |
| `AppSurfaceDark` produced only the established dark Docs variable graph. | It remains the default Docs preset and maps Docs-owned surfaces, code tokens, search states, tables, archive/status pages, and focus treatment to the shared Graphite System/Light/Dark semantic branch while keeping Docs variables internal. |
| `GraphiteDark` was a dark preset. | It remains a Docs-local dark compatibility preset; it is not a shared pair. |
| No fixed Docs-local light preset was available. | `AppSurfaceLight` is an additive fixed light preset with the existing four validated semantic role overrides. It does not use the shared preference bridge. |
| `#rgb` color overrides were accepted. | They remain accepted and apply only to the supported Docs accent/link roles. Shared role values remain strict `#RRGGBB`. When a rendered branch cannot meet the documented contrast threshold, Docs keeps the safe semantic pair role instead of emitting the override; browser-local preferences therefore validate every Light and Dark branch, even if the host default is fixed. |

Docs preserves density, chrome, layout override behavior, and the default dark experience when no shared resolver is registered. The package layout emits the Web root/head opt-ins plus a Docs-critical variable mapping before the package stylesheet. Published-tree rewriting preserves that root metadata and both critical styles, so static archives match live output apart from a host-request CSP nonce.

`AddAppSurfaceDocs()` always registers the Web theme-document adapter. When no `IAppSurfaceThemeResolver` is already registered, it also adds the built-in pair with the legacy `Dark` default. Register them explicitly before `AddAppSurfaceDocs()` only when the host needs a different pair or System/Light behavior.

For a nonce-based CSP policy, the host stores its per-response nonce before Razor executes. The package layout applies it to the two live critical styles and, when the preference adapter is enabled, to the deterministic preference bootstrap; static exports remain nonce-free and deterministic.

```csharp
using ForgeTrust.AppSurface.Web.Theming;

context.Items[AppSurfaceThemeCspNonce.HttpContextItemKey] = hostGeneratedNonce;
```

Do not put the nonce in `AppSurfaceDocsOptions`, configuration files, logs, or static exports. The host owns nonce generation and CSP headers.

For static/versioned Docs, allow the [published preference script hash](../ForgeTrust.AppSurface.Web/README.md#csp-static-export-privacy-and-rollback) only when the exported bootstrap is present, and calculate hashes for every exported inline style, including `data-as-theme-critical`, `data-docs-theme-critical`, and host-authored additions. The published-tree handler recognizes the known bootstrap hash while continuing to block all other inline scripts; it removes request nonces from the three generated payloads. Markdown download routes remain `text/markdown` attachments and do not enter this HTML/CSP path.

Do not treat `--docs-*` variables as a consumer API. They are Docs implementation details derived from stable shared `--as-*` semantic inputs. The supported consumer contract is the neutral [theme-pair reference](../../ForgeTrust.AppSurface.Theming/README.md), this Docs options section, and the documented Razor layout override boundary.

### Default Razor layout and deliberate host overrides

Live AppSurface Docs views use the package-specific absolute layout path
`/Views/Shared/_AppSurfaceDocsLayout.cshtml`. The package root `_ViewStart` selects that path, and the more-specific
`Views/Docs/_ViewStart.cshtml` reasserts it for every built-in Docs controller view. A consuming application's normal
`Views/_ViewStart.cshtml` and `Views/Shared/_Layout.cshtml` therefore remain app-wide conventions without accidentally
removing AppSurface Docs styling or search behavior. This follows ASP.NET Core's documented
[Razor Class Library override precedence](https://learn.microsoft.com/en-us/aspnet/core/razor-pages/ui-class?view=aspnetcore-10.0)
and [hierarchical `_ViewStart` behavior](https://learn.microsoft.com/en-us/aspnet/core/mvc/views/layout?view=aspnetcore-10.0).

Use `AppSurfaceDocs:Theme` for supported branding and density changes. When a host intentionally needs to replace the
entire Docs shell, it can deliberately override `Views/Shared/_AppSurfaceDocsLayout.cshtml` at the same Razor Class
Library path. That replacement becomes responsible for the complete layout contract: the generated package stylesheet,
`search.css`, resolved theme attributes and variables, `<rw:scripts/>`, `window.__appSurfaceDocsConfig`,
`minisearch.min.js` on the search page, `search-client.js`, the document body, and optional page script sections.

Do not point AppSurface Docs back to a generic `_Layout` name and do not expect an app's ordinary `_Layout.cshtml` to be
a supported partial customization seam. A generic name can collide with host conventions, while an incomplete deliberate
replacement can leave `/docs/search` permanently loading even though the server returned a successful page.

- `AppSurfaceDocs:Harvest:FailOnFailure`
  - Defaults to `false`.
  - `AddAppSurfaceDocs()` always registers `AppSurfaceDocsHarvestFailurePreflightService`; this flag controls whether that preflight can fail startup.
  - When `true`, the preflight fails the host with `AppSurfaceDocsHarvestFailedException` only when aggregate harvest health is `Failed`.
  - Use this for release publishing, static export, and CI smoke hosts where publishing empty or untrustworthy docs is worse than a failed build.
  - Do not use this expecting `Empty` or `Degraded` to fail in v1. Empty docs can be intentional, and degraded docs can still be usable.
- `AppSurfaceDocs:Harvest:Health:ExposeRoutes`
  - Defaults to `DevelopmentOnly`.
  - Controls whether `{DocsRootPath}/_health` and `{DocsRootPath}/_health.json` return health responses.
  - AppSurface Docs always reserves the endpoint patterns before the docs catch-all route so health URLs do not fall through to document lookup.
  - `Always` exposes the responses in non-development environments; protect the endpoints at the host boundary when they are publicly reachable.
  - `Never` keeps the reserved endpoints returning `404`, including in development.
- `AppSurfaceDocs:Harvest:Health:AuthorizationPolicy`
  - Defaults to `null`.
  - Names the host-owned ASP.NET Core authorization policy required before `{DocsRootPath}/_health` and `{DocsRootPath}/_health.json` return health responses.
  - Blank values normalize to `null`, preserving existing behavior.
  - Requires the host to register authentication before authorization in `ConfigureEndpointAwareMiddleware`.
  - Does not apply to `_harvest`, `_harvest/rebuild`, route inspector, metrics, search refresh, operator writes, or public docs pages.
  - When this is set together with `AppSurfaceDocs:Diagnostics:OperatorReadPolicy`, health routes use this health-only policy and broader diagnostics reads use `OperatorReadPolicy`.
- `AppSurfaceDocs:Harvest:Health:ShowChrome`
  - Defaults to `DevelopmentOnly`.
  - Controls whether the built-in sidebar shows health status chrome.
  - This is independent from `ExposeRoutes` so machine-readable checks and visible docs chrome can be configured separately.
  - If routes are hidden for the current environment, the sidebar renders status-only chrome without an `href`.
- `AppSurfaceDocs:Diagnostics:ExposeRouteInspector`
  - Defaults to `DevelopmentOnly`.
  - Controls whether `{DocsRootPath}/_routes` and `{DocsRootPath}/_routes.json` return the route inspector and manifest responses.
  - AppSurface Docs always reserves the endpoint patterns before the docs catch-all route so route-inspector URLs do not fall through to document lookup.
  - `Always` exposes route-manifest diagnostics in non-development environments; protect the endpoints with `OperatorReadPolicy` or verified host/proxy/network controls when they are publicly reachable.
  - `Never` keeps the reserved endpoints returning `404`, including in development.
- `AppSurfaceDocs:Diagnostics:OperatorReadPolicy`
  - Defaults to `null`.
  - Names the host-owned ASP.NET Core authorization policy required by exposed diagnostics read surfaces: `{DocsRootPath}/_harvest`, `{DocsRootPath}/_routes`, `{DocsRootPath}/_routes.json`, and the AppSurface Docs harvest progress stream.
  - Also protects `{DocsRootPath}/_health` and `{DocsRootPath}/_health.json` when `AppSurfaceDocs:Harvest:Health:AuthorizationPolicy` is not configured.
  - Blank values normalize to `null`, preserving existing exposure-only behavior for hosts that enforce access at the app, reverse proxy, or network boundary.
  - Requires the host to register authentication before authorization in `ConfigureEndpointAwareMiddleware`; missing policies or missing auth services fail closed as host setup failures.
  - Does not apply to `_harvest/rebuild`, `_search-index/refresh`, hosted metrics collection/review, public docs pages, static assets, or exported artifacts.
- `AppSurfaceDocs:Diagnostics:OperatorWritePolicy`
  - Defaults to `null`.
  - Names the host-owned ASP.NET Core authorization policy required by mutating packaged docs operator routes such as `POST {DocsRootPath}/_harvest/rebuild`.
  - Blank values normalize to `null`. When unset, AppSurface Docs falls back to `SearchIndexRefreshPolicy` for source compatibility with older hosts.
  - Prefer this neutral maintainer policy for new hosts so harvest rebuild and search-index refresh share one explicit operator-write gate.
- `AppSurfaceDocs:Diagnostics:ShowChrome`
  - Defaults to `DevelopmentOnly`.
  - Controls whether the built-in sidebar can show route-inspector discovery inside the `Diagnostics` disclosure.
  - This is independent from `ExposeRouteInspector` so route responses can stay direct-access only, or hidden routes can stay absent from the sidebar.
  - If route inspector responses are hidden for the current environment, AppSurface Docs does not render dead `_routes` or `_routes.json` links.
- `AppSurfaceDocs:Harvest:Paths:IncludeGlobs`
  - Defaults to an empty array, which means every built-in harvester starts from its normal candidate set.
  - When nonempty, this is the global source boundary for all built-in harvesters. Markdown, C#, and JavaScript source-specific includes can narrow it but cannot bypass it.
  - Patterns are repository-relative `Microsoft.Extensions.FileSystemGlobbing` globs with `/` separators. `AddAppSurfaceDocs()` trims, slash-normalizes, removes blanks, and deduplicates them.
- `AppSurfaceDocs:Harvest:Paths:ExcludeGlobs`
  - Defaults to an empty array.
  - Excludes win over global includes, source-specific includes, and default-exclusion allows.
  - Use this for host-specific private paths such as generated output, CI artifacts, or draft docs. The reusable package does not treat `generated` or `TestResults` as defaults.
- `AppSurfaceDocs:Harvest:Paths:DefaultExclusions:DisabledGroups`
  - Defaults to an empty array.
  - Disables package default groups globally. Supported group IDs are `BuildOutput`, `HiddenDirectories`, `TestProjects`, and `CSharpExampleSource`.
  - Prefer a disabled group only when the entire group is intentionally public for the host. For one-off exceptions, prefer `AllowGlobs`.
- `AppSurfaceDocs:Harvest:Paths:DefaultExclusions:AllowGlobs`
  - Defaults to an empty dictionary.
  - Maps a default group ID to repository-relative globs that opt matching files back into that group.
  - Allows are group-aware. A path matching multiple enabled groups needs an allow for every matched group, and configured excludes still win afterward.
- `AppSurfaceDocs:Harvest:Paths:VcsIgnore:Enabled`
  - Defaults to `true`.
  - Reads repository-owned Git `.gitignore` files under the resolved source root during each cached docs snapshot.
  - Does not read `.git/info/exclude`, global Git excludes, or machine-local ignore state.
  - VCS-ignore matching is ordinal and case-sensitive for reproducible Linux, macOS, and Windows harvests.
- `AppSurfaceDocs:Harvest:Paths:VcsIgnore:AllowGlobs`
  - Defaults to an empty array.
  - Uses AppSurface repository-relative glob syntax, not Git-ignore syntax.
  - Restores selected candidates excluded only by VCS ignore rules; AppSurface default exclusions and configured excludes still win.
- `AppSurfaceDocs:Harvest:Markdown:IncludeGlobs` / `ExcludeGlobs` / `DefaultExclusions`
  - Defaults mirror the global path option shape, but apply only to Markdown candidates and the root `LICENSE` candidate.
  - Source-specific includes are evaluated after global includes, so they narrow Markdown rather than widening it.
- `AppSurfaceDocs:Harvest:Markdown:MaxFileSizeBytes`
  - Defaults to `1048576` bytes.
  - Markdown files above this limit are skipped before the file is read, before inline front matter is parsed, and before Markdig receives the body. Inline front matter is part of the Markdown body file and is governed by this limit.
  - Oversized files emit `DocHarvestDiagnosticCodes.MarkdownFileTooLarge` with the repository-relative path, actual bytes, configured limit, and fix guidance in the client-visible health diagnostic.
- `AppSurfaceDocs:Harvest:Markdown:MaxMetadataFileSizeBytes`
  - Defaults to `65536` bytes.
  - Paired metadata sidecars such as `README.md.yml` and `README.md.yaml` above this limit are ignored before YAML parsing, while the Markdown body still publishes when it is within `MaxFileSizeBytes`.
  - Oversized sidecars emit `DocHarvestDiagnosticCodes.MarkdownMetadataFileTooLarge` with the repository-relative sidecar path, actual bytes, configured limit, and fix guidance in the client-visible health diagnostic.
- `AppSurfaceDocs:Harvest:CSharp:IncludeGlobs` / `ExcludeGlobs` / `DefaultExclusions`
  - Defaults mirror the global path option shape, but apply only to C# API-reference candidates.
  - `CSharpExampleSource` is only a C# default group. Markdown example READMEs stay eligible unless excluded by other policy.
- `AppSurfaceDocs:Harvest:CSharp:MaxFileSizeBytes`
  - Defaults to `1048576`.
  - Must be a positive byte value.
  - The C# harvester reads at most this value plus one byte before decoding and Roslyn parsing. Files over the limit are skipped with `appsurfacedocs.csharp.file_too_large` and do not block aggregate health by default.
  - Prefer `AppSurfaceDocs:Harvest:CSharp:ExcludeGlobs` for generated source. Raise this limit only when an authored C# API source file is intentionally larger.
- `AppSurfaceDocs:Harvest:Python:Enabled`
  - Defaults to `true`, but Python harvesting remains inert until `IncludeGlobs` provides an explicit source boundary.
  - Set to `false` to remove the Python harvester from the active Docs pipeline.
- `AppSurfaceDocs:Harvest:Python:IncludeGlobs` / `ExcludeGlobs` / `DefaultExclusions`
  - Include and exclude globs default to empty lists; default-exclusion controls mirror the global path option shape.
  - Python requires at least one nonblank include glob. With no usable include, it reads no Python source and emits `appsurfacedocs.python.missing_include` with configuration guidance.
  - Global path policy applies first, then Python-specific includes, default exclusions, and excludes refine the candidate set. The harvester never executes or imports an accepted `.py` file.
- `AppSurfaceDocs:Harvest:Python:StrictHealth`
  - Defaults to `false`.
  - A usable `IncludeGlobs` boundary already makes Python participate in aggregate strict health. With no usable include and `StrictHealth=false`, it stays out of strict totals.
  - `StrictHealth=true` makes Python participate even without an include and raises parser-availability diagnostics from `Warning` to `Error`. Other Python diagnostics retain warning severity, but source and boundary diagnostics can still fail the participating harvester's aggregate health. Use it only after the host has established a stable Python source boundary.
- `AppSurfaceDocs:Harvest:Python:MaxFileSizeBytes`
  - Defaults to `262144` and must be a positive byte value.
  - Files over this limit are skipped before Tree-sitter parsing with `appsurfacedocs.python.file_too_large`.
- `AppSurfaceDocs:Harvest:JavaScript:Enabled`
  - Defaults to `true`.
  - Set to `false` to opt out of JavaScript public API harvesting entirely.
  - When enabled, AppSurface Docs scans policy-approved `.js` files for explicit public doclets. Unannotated JavaScript is ignored.
- `AppSurfaceDocs:Harvest:JavaScript:IncludeGlobs` / `ExcludeGlobs` / `DefaultExclusions`
  - Include globs default to an empty list; exclude globs default to `**/*.min.js`; default-exclusion controls mirror the global path option shape.
  - Use include globs as an optional narrowing or performance boundary, such as `Web/ForgeTrust.RazorWire/assets/contracts/razorwire-public-contracts.js`.
  - Global path rules apply first, then JavaScript-specific includes, default exclusions, and excludes refine the candidate set.
  - Configured JavaScript include roots that resolve to symlinks, junctions, or other reparse points are skipped before reads or descent. Exact includes and symlinked include roots emit `appsurfacedocs.javascript.reparse_point_skipped` with repository-relative wording only; globbed child symlink files are skipped silently.
  - Exact missing JavaScript include files emit `appsurfacedocs.javascript.missing_include`. This preserves a distinct compatibility signal from parse/read failures while still blocking strict JavaScript health when JavaScript participates through `StrictHealth=true` or nonempty JavaScript include globs.
- `AppSurfaceDocs:Harvest:JavaScript:GroupNameRules`
  - Defaults to an empty list.
  - Names already-eligible JavaScript source trees when public doclets do not declare a nonblank `@namespace` or `@module`.
  - Rules are evaluated in order; the first matching rule wins.
  - Each rule requires a nonblank `Name` and at least one valid repository-relative `IncludeGlobs` pattern.
  - Group name rules do not include files in the harvest. Use `IncludeGlobs`, `ExcludeGlobs`, and shared path policy for harvest boundaries.
- `AppSurfaceDocs:Harvest:JavaScript:RequirePublicTag`
  - Defaults to `true`.
  - Requires harvested doclets to carry `@public`. `@internal`, `@private`, and `@ignore` always exclude a doclet.
  - Broad default discovery always requires `@public`, even when this is `false`; the compatibility escape applies only when JavaScript include globs are explicitly configured.
- `AppSurfaceDocs:Harvest:JavaScript:StrictHealth`
  - Defaults to `false`.
  - Keeps broad default JavaScript discovery best-effort for aggregate health: empty results, parse/read diagnostics, and timeouts remain visible but do not mask or cause Markdown/C# strict failures.
  - JavaScript participates in strict aggregate health when this is `true` or JavaScript `IncludeGlobs` is nonempty.
- `AppSurfaceDocs:Harvest:JavaScript:RequireCompleteEventDoclets`
  - Defaults to `false`.
  - When `true`, incomplete public JavaScript event doclets emit `appsurfacedocs.javascript.incomplete_public_event_doclet` with error severity and fail harvest health.
  - `DocAggregator` treats `appsurfacedocs.javascript.incomplete_public_event_doclet` as a strict blocking diagnostic: when `RequireCompleteEventDoclets` emits it, the JavaScript harvester is treated as though `ParticipatesInStrictHealth=true` and that diagnostic becomes the harvester health result, regardless of whether JavaScript would otherwise participate in `StrictHealth`.
  - This applies only to public `@event` doclets. Parse failures, oversized files, unsupported shapes, and malformed doclets stay governed by `StrictHealth` or explicit JavaScript include globs.
- `AppSurfaceDocs:Harvest:JavaScript:VerifyEventDispatches`
  - Defaults to `false`.
  - When `true`, public `@event` doclets are compared with direct literal `dispatchEvent(new CustomEvent("event:name", ...))` calls found in the same policy-approved JavaScript harvest inputs.
  - Missing literal dispatch evidence emits `appsurfacedocs.javascript.event_doclet_dispatch_missing`; missing public doclet evidence emits `appsurfacedocs.javascript.event_dispatch_doclet_missing`.
  - These verifier diagnostics are warnings only. They remain visible in harvest health and `docs verify-health` output, but they do not fail strict health even when `StrictHealth=true` or JavaScript include globs make the harvester participate in aggregate health.
  - The verifier does not infer docs, parse TypeScript, evaluate constants, follow helper calls, compare payloads, or treat `@fires` as source truth.
- `AppSurfaceDocs:Harvest:JavaScript:MaxFileSizeBytes`
  - Defaults to `262144`.
  - Files above this limit are skipped with a structured harvest diagnostic so generated bundles do not dominate docs snapshot time.

Markdown resource limits are byte counts. Configure them in JSON:

```json
{
  "AppSurfaceDocs": {
    "Harvest": {
      "Markdown": {
        "MaxFileSizeBytes": 1048576,
        "MaxMetadataFileSizeBytes": 65536
      }
    }
  }
}
```

Or through environment variables:

```bash
AppSurfaceDocs__Harvest__Markdown__MaxFileSizeBytes=1048576
AppSurfaceDocs__Harvest__Markdown__MaxMetadataFileSizeBytes=65536
```

These settings are pre-read byte guards. They do not provide Markdig parser-complexity, AST-depth, timeout, or cancellation limits after a Markdown file has been admitted for parsing. Prefer `AppSurfaceDocs:Harvest:Markdown:ExcludeGlobs` or `AppSurfaceDocs:Harvest:Paths:ExcludeGlobs` for generated docs; raise the limits only for intentional authored Markdown and metadata.

- `AppSurfaceDocs:Routing:RouteRootPath`
  - Controls the route-family root for stable entry, archive, and exact-version routes.
  - Defaults to `/docs` when versioning is on.
  - Defaults to `DocsRootPath` when versioning is off.
  - Relative-looking values such as `foo/bar` are normalized to app-relative paths like `/foo/bar` during `AddAppSurfaceDocs()` post-configuration.
  - `/` is supported for single-purpose root-mounted docs hosts.
  - The path must be app-relative, must not end with `/` except for `/`, cannot contain query or fragment segments, and cannot be a reserved child such as `/foo/bar/versions` or `/foo/bar/v`.
- `AppSurfaceDocs:CacheExpirationMinutes`
  - Controls the absolute lifetime of the shared docs snapshot that backs docs pages, public-section data, and `{DocsRootPath}/search-index.json`; for example, `/docs/search-index.json` by default or `/docs/next/search-index.json` when `AppSurfaceDocs:Routing:DocsRootPath` is `/docs/next`.
  - Defaults to `5` minutes.
  - Must be a finite positive number from `0.016666666666666666` through `35791394.1`, inclusive.
  - Must map to a whole number of seconds, because `{DocsRootPath}/search-index.json` uses the same duration for its private `Cache-Control` `max-age` header.
  - Do not use `0`, sub-second values, or extreme values such as `double.MaxValue`; AppSurface Docs rejects values outside the supported range during options validation.
- `AppSurfaceDocs:Routing:DocsRootPath`
  - Controls the live source-backed docs root.
  - Defaults to the route root when versioning is off.
  - Defaults to `{RouteRootPath}/next` when versioning is on.
  - Relative-looking values such as `foo/bar/preview` are normalized to app-relative paths like `/foo/bar/preview` during `AddAppSurfaceDocs()` post-configuration.
  - `/` is supported for single-purpose unversioned docs hosts.
  - The path must be app-relative, must not end with `/` except for `/`, and cannot contain query or fragment segments.
  - When versioning is on, it cannot equal the route root and cannot use the route root's reserved archive or exact-version children, such as `/foo/bar/versions`, `/foo/bar/v`, or `/foo/bar/v/1.2.3`.
- `AppSurfaceDocs:Routing:PublicOrigin`
  - Optional public origin used when rendering absolute canonical metadata.
  - When omitted, details pages render app-relative canonical links.
  - When set, it must be an absolute `http` or `https` origin such as `https://docs.example.com` or `https://docs.example.com:8443`.
  - The value is normalized during `AddAppSurfaceDocs()` post-configuration and must not include a docs path, query string, fragment, userinfo, or non-HTTP(S) scheme.
  - This setting does not move docs routes. Use `RouteRootPath` and `DocsRootPath` for path routing, then use `PublicOrigin` only for the host portion of canonical metadata.
- `AppSurfaceDocs:Localization:Enabled`
  - Defaults to `false`.
  - When `false`, AppSurface Docs keeps existing routes, visible UI, and search payload behavior.
  - When `true`, `DefaultLocale` and at least one configured locale are required.
- `AppSurfaceDocs:Localization:DefaultLocale`
  - Defaults to `en`.
  - Must match one configured locale code when localization is enabled.
- `AppSurfaceDocs:Localization:Locales`
  - Defaults to an empty array.
  - Each entry requires `Code` when localization is enabled. `Code` and optional `Lang` must be valid BCP-47 culture tags.
  - `Label` is optional reader-facing text for future language UI.
  - `Direction` supports `Ltr` and `Rtl`.
  - `RoutePrefix` defaults to `Code`; it must be one safe segment and cannot collide with reserved docs routes.
- `AppSurfaceDocs:Localization:RouteMode`
  - Defaults to `LocalePrefix`.
  - The enum is public and versioned for future route strategies, but `LocalePrefix` is the only supported value today.
- `AppSurfaceDocs:Localization:FallbackMode`
  - Defaults to `DefaultLocaleWithNotice`.
  - `Disabled` means missing variants should not receive fallback pages once localized route rendering exists.
- `AppSurfaceDocs:Localization:SearchMode`
  - Defaults to `ActiveLocale`.
  - Phase 1 preserves the existing v1 search payload for every projection; locale-filtered search is deferred.
- `AppSurfaceDocs:Versioning:Enabled`
  - Turns on the published-version route contract and archive surface.
  - Does not switch the runtime into bundle mode.
- `AppSurfaceDocs:Versioning:CatalogPath`
  - Required when versioning is enabled.
  - Points to the JSON catalog that describes the published exact-version trees and the recommended release alias.
  - Relative paths resolve from the app content root.
- `AppSurfaceDocs:Versioning:TrustedReleaseRootPath`
  - Optional. Defaults to the directory containing `CatalogPath`.
  - Defines the only filesystem tree that catalog `exactTreePath` values may publish.
  - Relative configured values resolve from the app content root.
  - The root and exact release trees must be ordinary directories. Symlinks, junctions, reparse points, and metadata-inspection failures are denied.
- `AppSurfaceDocs:Versioning:MaxRewrittenFileSizeBytes`
  - Defaults to `4194304` bytes (4 MiB).
  - Must be between `1` and `33554432` bytes (32 MiB). There is no disable sentinel.
  - Defines the published-tree HTML/search-index rewrite limit. AppSurface Docs checks exported `.html` files and the root `search-index.json` before request-time rewrites, and checks `search-index.json` during catalog validation before parsing.
  - Does not limit streamed static assets such as images, fonts, CSS, JavaScript, or the source-backed docs harvesters.

```json
{
  "AppSurfaceDocs": {
    "Versioning": {
      "Enabled": true,
      "CatalogPath": "config/appsurfacedocs/versions.json",
      "TrustedReleaseRootPath": "/srv/appsurface-docs/releases",
      "MaxRewrittenFileSizeBytes": 4194304
    }
  }
}
```

Production hosts can set the same value with `AppSurfaceDocs__Versioning__MaxRewrittenFileSizeBytes`.

### Python docstring harvesting

Python harvesting is an explicit, static sidecar-documentation option for a mixed .NET codebase. It uses the bundled Tree-sitter Python grammar but never imports a module, starts Python, evaluates source, or requires a Python runtime. Configure one narrow repository-relative boundary:

```json
{
  "AppSurfaceDocs": {
    "Harvest": {
      "Python": {
        "IncludeGlobs": [
          "sidecar/**/*.py"
        ]
      }
    }
  }
}
```

For this bounded slice, a module must declare one top-level literal `__all__` list or tuple of string names. AppSurface Docs publishes matching module-level classes and functions, plus documented methods of an exported class, under `api/python/{module-slug}`. The slug is a lowercase ASCII normalization of the repository-relative source path; a path whose meaningful characters all normalize away uses `module`, and ordinary slug-collision diagnostics still prevent ambiguous pages from publishing. Symbol fragments use the same normalized shape and add a stable encoded suffix only when distinct Python names would otherwise collide, so case-distinct exports remain independently addressable. Missing or dynamic boundaries publish no module page and emit a diagnostic from the [diagnostic code reference](#diagnostics) instead of silently inferring visibility. Supported docstrings are plain, unprefixed single- or triple-quoted literals; Google, NumPy, and Sphinx dialect parsing is intentionally out of scope.

Use `[AppSurfacePythonModule("sidecar/worker.py")]` on one documented top-level C# host type when readers need reciprocal navigation between that API type and an accepted Python module. The literal path is parsed from C# syntax and the link renders only when exactly one published Python module matches it. Built-in C# namespace pages render this link through their typed Razor projection; direct public or derived C# harvester calls retain the legacy HTML output contract. Repeated ownership declarations remain ambiguous and produce no reciprocal link. See the [Python harvesting spike design](../../docs/designs/python-docstring-harvesting-spike.md) for the parser payload trade-off, ownership contract, diagnostics, and RID evidence boundary.

Use emitted Python fragment routes when linking to symbols. Anchors are unique within a module, including class members, and normalization collisions receive deterministic suffixes; deriving a fragment directly from a Python name can therefore point to a different symbol. Module pages render declarations beneath the module heading while retaining the compact two-level API outline used by JavaScript.

#### Tree-sitter native assets in build and publish output

When you consume the Docs NuGet package, ordinary builds and publishes without a project runtime identifier (RID) keep the `TreeSitter.DotNet` native assets for the SDK's exact supported host RID. The SDK process architecture determines the match. An x64 SDK running on Arm64 therefore selects x64. This applies to projects that receive Docs transitively. The NuGet archive and restore graph retain the full dependency.

For deployment to one known platform, use `dotnet publish -r <rid>`. Builds and publishes with an explicit or SDK-inferred project RID use the SDK's normal selection. If a no-RID artifact must run across platforms, set `AppSurfaceDocsKeepAllTreeSitterRuntimes=true` in the consuming solution's `Directory.Build.props`, or pass it as a global property when building and publishing:

```sh
dotnet publish -p:AppSurfaceDocsKeepAllTreeSitterRuntimes=true
```

Use the same property value and build configuration for `publish --no-build` as for its preceding build. Run a publish that builds when changing the policy. A host-only artifact launched on a different platform can report [`appsurfacedocs.python.parser_unavailable`](#diagnostics) when Python harvesting is active. The existing strict-health rules apply. For an unmatched or ineligible SDK host RID, Docs keeps the SDK's ordinary asset selection. See the [native asset issue](https://github.com/forge-trust/AppSurface/issues/916) and [NuGet native asset reference](https://learn.microsoft.com/en-us/nuget/create-packages/native-files-in-net-packages).

### JavaScript public API harvesting

JavaScript harvesting is for intentional browser runtime contracts: custom events, globals, small public helpers, constants, typedefs, attributes, config fields, module mount contracts, CSS custom properties, and CSS hooks that application authors need to consume. It is enabled by default, but it is annotation-first: AppSurface Docs publishes only supported public doclets and ignores unannotated JavaScript.

```json
{
  "AppSurfaceDocs": {
    "Harvest": {
      "JavaScript": {
        "IncludeGlobs": [
          "Web/ForgeTrust.RazorWire/assets/contracts/razorwire-public-contracts.js"
        ]
      }
    }
  }
}
```

The v1 harvester parses policy-approved `.js` files with Acornima and reads JSDoc-shaped block comments. It parses modules first and falls back to script parsing for classic browser runtimes. It renders group pages such as `api/javascript/razorwire`, adds fragment-addressable search stubs for each item, and uses `@namespace` or `@module` as the group name. Without an explicit group, configured group rules run next; if no rule matches, classic browser globals such as `window.RazorWire` infer `RazorWire`, and other doclets use source-path fallback.

JavaScript API family names resolve in this order:

1. the first nonblank `@namespace`
2. the first nonblank `@module`
3. the first configured `GroupNameRules` match
4. classic browser global inference from `window.*`
5. fallback identity from the source path

Configured group rules are useful when a docs-only contract manifest or package-owned source tree should publish under a reader-facing family name without repeating the same tag on every doclet:

```json
{
  "AppSurfaceDocs": {
    "Harvest": {
      "JavaScript": {
        "GroupNameRules": [
          {
            "Name": "RazorWire",
            "IncludeGlobs": [
              "Web/ForgeTrust.RazorWire/assets/contracts/**/*.js"
            ]
          }
        ]
      }
    }
  }
}
```

Rules are ordered and first match wins. Put narrow package paths before broad fallback paths. A rule only names files that normal harvest policy already accepted; it does not widen `IncludeGlobs`, bypass excludes, or publish unannotated JavaScript. If a doclet has `@namespace` or `@module`, that tag wins over any matching rule so source-owned API names remain stable.

Path fallback is deterministic and path-aware. A single untagged file such as `src/public-api.js` uses `public-api` as its reader-facing family label and publishes at `api/javascript/src-public-api`, so its route stays stable if another `public-api.js` appears later. If multiple fallback files share the same stem, AppSurface Docs also disambiguates the visible family labels with path context, such as `forms/public-api` and `widgets/public-api`, so unrelated contracts do not silently merge onto one page. Add `@namespace`, `@module`, or a configured group rule when fallback labels are not the names readers should see.

Supported public shapes:

- attached `function name(...) {}` doclets
- attached `const name = (...) => ...` and `const name = function (...) { ... }` doclets, with one declarator per statement
- attached `const name = value` doclets, with one declarator per statement
- attached `window.Name = ...` or `window["Name"] = ...` doclets
- attached named `class Name { ... }` and `export class Name { ... }` doclets, with an independently annotated constructor, method, getter, or setter for every member that should publish
- standalone `@event event:name` doclets
- standalone `@typedef {Type} Name` doclets
- standalone `@attribute name` doclets for package-owned HTML or `data-*` attributes
- standalone `@config name` doclets for runtime configuration fields
- standalone `@moduleContract name` doclets for mount/import contracts
- standalone `@cssCustomProperty --name` doclets for public CSS variables
- standalone `@cssHook selector` doclets for stable styling hooks paired with `@hookKind`

#### API lifecycle and deprecation

Every valid generated JavaScript API symbol has the reader-facing lifecycle label **Public API** by default. Add exactly one contentless modifier to an otherwise-public doclet when the symbol is not yet stable:

- `@alpha` renders and indexes the fragment as **Alpha**.
- `@beta` renders and indexes the fragment as **Beta**.
- `@deprecated` renders a **Deprecated** badge. It may be bare, or carry one replacement message such as `@deprecated Use razorwire:error instead.`

`@alpha` and `@beta` describe maturity; they never publish a symbol by themselves. Keep `@public` for admission when `RequirePublicTag=true`, and keep another normal documentation tag when using the explicitly configured compatibility mode with `RequirePublicTag=false`. The lifecycle is fragment-scoped: aggregate JavaScript API group pages do not receive a page-level lifecycle or status, because one group can contain stable, alpha, beta, and deprecated symbols together.

| Tag | Supported on | Reader-facing result | Not a substitute for |
| --- | --- | --- | --- |
| `@alpha` | Any generated JavaScript API symbol | **Alpha** lifecycle badge and search term | `@public` admission |
| `@beta` | Any generated JavaScript API symbol | **Beta** lifecycle badge and search term | `@public` admission |
| `@deprecated` | Any generated JavaScript API symbol | **Deprecated** badge; optional replacement message | A lifecycle maturity modifier |
| `@stability` | `@cssHook` contract metadata | Describes the hook contract only | API lifecycle metadata |

`@stability` remains the CSS-hook-specific contract field in the [JavaScript public API harvesting guidance](#javascript-public-api-harvesting); it neither creates an API lifecycle badge nor participates in lifecycle search ranking. Use `@alpha` or `@beta` when a generated JavaScript symbol's maturity must be visible to API readers, and use `@stability` only to describe a public styling hook.

```js
/**
 * A transitional event emitted while migration completes.
 * @public
 * @namespace RazorWire
 * @beta
 * @deprecated Use razorwire:form:error instead.
 * @event razorwire:form:failure
 * @target form[data-rw-form="true"]
 * @firesWhen the legacy failure transport reports an unhandled error.
 * @detail none
 */
```

The built-in search index projects `apiLifecycle`, `apiLifecycleLabel`, `isDeprecated`, and `isGeneratedApiSymbol` only for validated generated API fragments from built-in language harvesters. The search client uses lifecycle values as searchable terms and ranks matching symbol fragments ahead of aggregate API group-body matches. Custom search clients should treat the fields as optional additions to the v1 payload and should not infer lifecycle from ordinary page metadata. Custom harvesters retain the public model shape, but lifecycle values are projected only when a built-in language harvester has recorded internal provenance and the fragment meets the canonical lifecycle contract.

Invalid combinations skip only the affected item and emit structured diagnostics: repeated or mixed `@alpha`/`@beta` modifiers and conflicting nonblank `@deprecated` messages use `DocHarvestDiagnosticCodes.JavaScriptLifecycleConflict`; modifiers with content use `DocHarvestDiagnosticCodes.JavaScriptMalformedLifecycle`. These diagnostics remain warnings in best-effort discovery and become errors when `AppSurfaceDocs:Harvest:JavaScript:StrictHealth=true`. A configured JavaScript include boundary still makes either lifecycle diagnostic fail aggregate strict health, even when the individual diagnostic remains warning-severity.

#### Five-minute class contract recipe

Use a declaration-only class contract when the runtime is class-shaped but consumers receive a package-owned singleton. Keep the singleton config as the first thing readers discover, and document each public method independently:

```js
/**
 * Singleton manager exposed to browser consumers.
 * Consumers use `window.RazorWire.sectionCopyManager`; do not construct `SectionCopyManager`.
 * @public
 * @namespace RazorWire
 * @config window.RazorWire.sectionCopyManager
 * @type {SectionCopyManager}
 */

/**
 * Declaration-only class contract for the singleton.
 * @public
 * @namespace RazorWire
 * @class SectionCopyManager
 */
class SectionCopyManager {
  /** @public @method scan */
  scan() {}

  /** @public @method prune */
  prune() {}

  /** @public @method getDiagnostics
   * @returns {RazorWireSectionCopyDiagnostic[]}
   */
  getDiagnostics() {}

  /** @public @method clearDiagnostics */
  clearDiagnostics() {}
}
```

Do not add a constructor to a singleton contract. The harvester renders the declaration-only class and only those methods or accessors that carry their own `@public` annotation; the docs-only manifest remains the authoritative contract because generated bundles and TypeScript source are intentionally not harvest inputs. For the real TypeScript implementation, add one exact begin/end source marker around the class and test marker uniqueness/order without parsing TypeScript or comparing method signatures.

| Decision | Author this shape | Avoid this shape |
| --- | --- | --- |
| Consumers access one package-owned runtime instance | `@config window.RazorWire.sectionCopyManager` plus a declaration-only class | A public constructor example or a second manager instance |
| Consumers need a named object payload | Same-group `@typedef` with `@property` fields | Repeating a large anonymous object in every method or event |
| Consumers call stable operations | One independently `@public` method doclet per operation | One class-level property list that duplicates method contracts |
| A method returns reusable diagnostics | Same-group typedef, referenced from `@returns` | An undocumented `object[]` or a second diagnostic schema |
| Runtime code is TypeScript or generated JavaScript | Docs-only `.js` contract plus a source marker around authored implementation | Harvesting minified output or assuming TypeScript is parsed |

Event doclets should include `@target`, `@firesWhen`, `@bubbles`, `@cancelable`, and detail payload fields through `@property detail.name` or an exact payload reference such as `@property {FormFailureDetail} detail`. Use `@detail none` only when the event deliberately carries no payload. Add `@example` when the event needs consumption guidance beyond the contract fields.

Set `AppSurfaceDocs:Harvest:JavaScript:RequireCompleteEventDoclets=true` when public browser events must be release-blocking. In that mode, each public `@event` must include `@target`, `@firesWhen`, and either at least one valid `detail.*` property, an exact `detail` property with a resolved simple same-group typedef reference, or `@detail none`. `@bubbles`, `@cancelable`, and `@example` remain recommended authoring fields, but they are intentionally excluded from the blocking strict-event contract. Valid direct detail property names are exactly `detail.` plus dot-separated segments. Segments may contain letters, digits, `_`, `$`, `-`, and a trailing `[]`. Optional JSDoc brackets and defaults are accepted, so `detail.message`, `[detail.message]`, `[detail.message="fallback"]`, `detail.items[]`, and `detail.items[].id` are valid. Values such as `detail`, `[detail]`, `detail.`, `detail..message`, `detail. message`, `detail.[x]`, `Detail.message`, `form`, and `message` are invalid unless the exact `detail` property resolves to a simple typedef payload reference. `@detail none` is contradictory when any event detail `@property` tag is present.

Set `AppSurfaceDocs:Harvest:JavaScript:VerifyEventDispatches=true` when release review should warn about drift between public event doclets and literal dispatch evidence. The verifier is intentionally evidence-only: it never creates docs from runtime source, and it compares only event names that appear in the same policy-approved JavaScript harvest inputs. Keep public doclets and direct literal dispatch evidence in the configured `.js` inputs, or treat helper-dispatched and TypeScript-only events as documented v1 limitations.

| Dispatch source shape | Verifier behavior |
| --- | --- |
| `target.dispatchEvent(new CustomEvent("event:name", ...))` | Recognized as literal dispatch evidence. |
| `dispatchEvent(new CustomEvent("event:name", ...))` | Recognized as global literal dispatch evidence. |
| `this.root.dispatchEvent(new CustomEvent("event:name", ...))` | Recognized because the direct callee is `dispatchEvent`. |
| `target.dispatchEvent(new CustomEvent(EVENT_NAME, ...))` | Skipped; constants are follow-up scope. |
| ``target.dispatchEvent(new CustomEvent(`event:${name}`, ...))`` | Skipped; composed or template names are follow-up scope. |
| `const event = new CustomEvent("event:name"); target.dispatchEvent(event);` | Skipped; variable-held events are follow-up scope. |
| `fire("event:name")` where a helper later dispatches `new CustomEvent(name)` | Skipped; helper/data-flow analysis is follow-up scope. |
| `target.dispatchEvent(new Event("event:name"))` | Skipped; v1 verifies `CustomEvent` public contracts only. |
| `assets/src/*.ts` source | Skipped by the JavaScript harvester; v1 parses policy-approved `.js` inputs only. |

```js
/**
 * A RazorWire-enhanced form submission failed and custom UI may handle the failure.
 * @public
 * @namespace RazorWire
 * @event razorwire:form:failure
 * @target form[data-rw-form="true"]
 * @firesWhen a RazorWire-enhanced form receives an unhandled failure response or a network error.
 * @bubbles true
 * @cancelable true
 * @property {HTMLFormElement} detail.form - Submitted form.
 * @property {number|null} detail.statusCode - HTTP status code when a response was received.
 * @example
 * form.addEventListener('razorwire:form:failure', event => {
 *   event.preventDefault();
 * });
 */
```

#### Reusing same-group typedef payloads

Use a same-group typedef when several browser contracts share the same payload or when an event detail object is too large to repeat in every doclet.

Five-minute recipe:

1. Put a public `@typedef` in the same JavaScript API group by giving it the same `@namespace`, `@module`, or group-rule match as the consuming doclet.
2. Give the typedef a single stable name such as `FormFailureDetail`; duplicate names in the same group are ambiguous and will not link.
3. Reference that name as the entire type expression: `@property {FormFailureDetail} detail`, `@param {FormFailureDetail} payload`, `@returns {FormFailureDetail} ...`, or `@type {FormFailureDetail}`.
4. Keep direct `detail.*` fields when they are useful for quick scanning. AppSurface Docs renders both the authored direct fields and the typedef preview; it does not merge or deduplicate them.
5. Run `docs verify-health --require-complete-event-doclets` in CI when missing or ambiguous exact `detail` payload typedefs should fail release checks instead of staying warning-only.

```js
/**
 * Failure payload passed through event.detail.
 * @public
 * @namespace RazorWire
 * @typedef {Object} FormFailureDetail
 * @property {HTMLFormElement} form - Submitted form.
 * @property {number|null} statusCode - HTTP status code when available.
 * @property {string} message - Reader-facing fallback message.
 */

/**
 * A RazorWire-enhanced form submission failed.
 * @public
 * @namespace RazorWire
 * @event razorwire:form:failure
 * @target form[data-rw-form="true"]
 * @firesWhen a RazorWire-enhanced form receives an unhandled failure response.
 * @property {FormFailureDetail} detail - Failure payload.
 * @bubbles true
 * @cancelable true
 */
```

Reader output links the type name to the canonical typedef section and adds a bounded preview with the typedef summary plus the first five first-level properties in source order. If the typedef has more properties, the preview ends with a link to the full contract. The preview is intentionally non-recursive so a large payload cannot expand every consuming event, parameter, return value, or attribute into a wall of nested detail.

Supported and intentionally unsupported type expressions:

| Type expression | Typedef enrichment behavior |
| --- | --- |
| `{FormFailureDetail}` | Links only when exactly one public same-group `@typedef FormFailureDetail` is harvested. |
| `FormFailureDetail` in parsed `@param`, `@property`, or `@returns` type slots | Links under the same exact-name rule. |
| Native and primitive names such as `{string}`, `{number}`, `{boolean}`, `{object}`, `{Error}`, `{Promise}`, `{Date}`, `{HTMLElement}`, `{HTMLFormElement}`, `{SubmitEvent}`, `{MouseEvent}`, `{URL}`, `{Event}`, `{CustomEvent}`, and `{Record}` | Render as authored and do not emit typedef-reference diagnostics. |
| Arrays, nullable types, unions, generics, qualified names, imported names, and wrapper expressions such as `{FormFailureDetail[]}`, `{?FormFailureDetail}`, `{FormFailureDetail|ErrorDetail}`, `{Record<string, FormFailureDetail>}`, `{RazorWire.FormFailureDetail}`, and `{import("./types").FormFailureDetail}` | Render as authored and do not emit typedef-reference diagnostics. Use an exact single typedef name when you want an automatic link and preview. |

Typedef reference diagnostics are warnings so existing JavaScript docs keep rendering:

- `DocHarvestDiagnosticCodes.JavaScriptTypedefReferenceMissing` (`appsurfacedocs.javascript.typedef_reference_missing`) means an exact simple type name looked like a typedef reference, but no public same-group `@typedef` with that name was harvested.
- `DocHarvestDiagnosticCodes.JavaScriptTypedefReferenceAmbiguous` (`appsurfacedocs.javascript.typedef_reference_ambiguous`) means more than one same-group typedef has the referenced name, so AppSurface Docs left the type text unlinked.

Migration path: start by extracting the repeated payload into a public same-group `@typedef`, then add one exact `@property {PayloadType} detail` reference to the event. Keep the existing direct `detail.*` tags until readers no longer need the inline fields, or keep both permanently when the quick scan and canonical contract are both valuable.

Browser-contract doclets should carry enough fields for readers to use them without reading source. Attributes need `@target` and `@type`; config fields need `@type` and `@source`; module contracts need `@signature` and `@target`; CSS custom properties need `@target` and `@syntax`; CSS hooks need `@hookKind`, `@target`, and `@stability`.

```js
/**
 * Stable generated error block selector.
 * @public
 * @namespace RazorWire
 * @cssHook [data-rw-form-error-generated="true"]
 * @hookKind data-attribute
 * @target generated form failure UI
 * @stability stable
 */
```

Named, non-derived class declarations are supported when the class and every published constructor, method, or accessor have their own `@public` annotation; unnamed/default-exported classes, class expressions, fields, private or computed members, async/generator methods, static blocks, and derived classes are skipped with a `DocHarvestDiagnostic`. CommonJS export inference, malformed public doclets, invalid lifecycle combinations, incomplete event contracts, missing or ambiguous exact typedef references, oversized files, parse failures, missing exact includes, configured reparse-point includes, and duplicate normalized anchors follow the same diagnostic path. Hosts should branch on `DocHarvestDiagnosticCodes.JavaScript*` constants rather than parsing log text. Unsupported shapes are skipped instead of rendered partially. The strict event diagnostic code is `DocHarvestDiagnosticCodes.JavaScriptIncompletePublicEventDoclet` (`appsurfacedocs.javascript.incomplete_public_event_doclet`). The configured-link diagnostic is `DocHarvestDiagnosticCodes.JavaScriptReparsePointSkipped` (`appsurfacedocs.javascript.reparse_point_skipped`); its problem, cause, and fix are redacted to repository-relative include paths and do not reveal the symlink target.

The event-dispatch verifier emits `DocHarvestDiagnosticCodes.JavaScriptEventDocletDispatchMissing` (`appsurfacedocs.javascript.event_doclet_dispatch_missing`) when a public `@event` doclet has no matching literal dispatch evidence, and `DocHarvestDiagnosticCodes.JavaScriptEventDispatchDocletMissing` (`appsurfacedocs.javascript.event_dispatch_doclet_missing`) when a literal `CustomEvent` dispatch has no matching public doclet. Both are warning diagnostics. They appear in health responses and successful `docs verify-health` warning output, but they are intentionally not strict blocking diagnostics.

Use the CLI health verifier in CI when degraded docs health should block release output:

```bash
dotnet run --project Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj -c Release -- \
  docs verify-health \
  --repo . \
  --require-complete-event-doclets \
  --verify-event-dispatches \
  --environment Production \
  --startup-timeout-seconds 30
```

The verifier starts the standalone docs host on loopback, reads the same redacted response shape as `{DocsRootPath}/_health.json`, and exits nonzero when `verification.ok=false`. Warning-only diagnostics, including event-dispatch verifier warnings, are printed on successful runs with `Problem`, `Cause`, and `Fix` while preserving exit code `0`. The reported status code matches the health endpoint contract: `200` for `Healthy` or `Empty`, `503` for `Degraded` or `Failed`; `docs verify-health` also fails when the HTTP response status and `verification.httpStatusCode` disagree. `docs verify-health --startup-timeout-seconds` defaults to 10 seconds when omitted; pass `0` to disable the startup watchdog instead of waiting indefinitely. `AppSurfaceDocs:Harvest:FailOnFailure` still fails startup only for aggregate `Failed` snapshots; use `docs verify-health` when a `Degraded` snapshot, such as incomplete strict event docs with Markdown still available, should block publication.

Pitfalls:

- Do not add broad `**/*.js` include globs just to turn JavaScript harvesting on. It is already on; include globs are for narrowing default discovery.
- Do not expect `GroupNameRules` to harvest files. They only name JavaScript API families after the normal path policy accepts a file.
- Do not put a broad `GroupNameRules` entry before a narrower package rule unless you want the broad name to win.
- Do not rely on fallback file names as stable product names for packages. Prefer `@namespace`, `@module`, or a configured group rule for public API families.
- Do not document minified, generated, `node_modules`, `bin`, `obj`, or test assets. The default JavaScript and shared path policy excludes minified, build-output, and test paths; add explicit excludes for host-specific generated source.
- Do not point JavaScript includes at symlinks, junctions, or other reparse points, even when the target stays inside the repository. Built-in JavaScript harvesting treats links as a trust-boundary crossing and skips them before reading. Replace the link with a real source file, include the real non-link path, disable JavaScript harvesting, or publish that source through a custom harvester.
- When documenting package browser contracts, prefer a small docs-only contract manifest such as `Web/ForgeTrust.RazorWire/assets/contracts/razorwire-public-contracts.js` over generated runtime outputs.
- Do not expect `VerifyEventDispatches` to prove helper-heavy TypeScript runtime source. It verifies direct literal `CustomEvent` dispatches in the configured JavaScript harvest inputs only.
- Do not attach one public doclet to `const first = ..., second = ...`; split public JavaScript API constants or functions into one declaration statement per doclet.
- Do not rely on automatic event inference from `dispatchEvent(new CustomEvent(...))`. V1 documents explicit public doclets only.
- Do not pair `@detail none` with `@property detail.*`; either the event has no payload or its payload shape is documented.
- Do not put `@public` on default exports, CommonJS exports, derived classes, class expressions, or classes with unsupported members. Named, non-derived class declarations support their own `@public` doclets and separately annotated constructors, methods, or accessors.
- Do not treat Acornima as a runtime JavaScript execution engine. AppSurface Docs uses it only to parse configured source for documentation, and `ForgeTrust.AppSurface.Docs` carries `THIRD-PARTY-NOTICES.md` for the redistributed package.

### Published version catalog

The version catalog is the release-level source of truth for version routing and archive presentation:

The optional concept fields described in the [concept-switch artifact contract](#concept-switch-artifacts) let a reader keep a guide's identity while choosing another exact release. They do not change [`translation_key`](#localization-foundation) or [`redirect_aliases`](#document-route-identity), which retain their locale and within-release routing roles.

```json
{
  "recommendedVersion": "1.2.3",
  "versions": [
    {
      "version": "1.2.3",
      "label": "1.2.3 (Current)",
      "summary": "Recommended release for new evaluations and adoption.",
      "exactTreePath": "./releases/1.2.3",
      "releaseManifestSha256": "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
      "supportState": "Current",
      "visibility": "Public",
      "advisoryState": "None"
    },
    {
      "version": "1.1.0",
      "label": "1.1.0",
      "summary": "Supported for teams finishing an upgrade.",
      "exactTreePath": "./releases/1.1.0",
      "releaseManifestSha256": "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210",
      "supportState": "Maintained",
      "visibility": "Public",
      "advisoryState": "Vulnerable"
    }
  ]
}
```

- `recommendedVersion`
  - Exact version string that should also be mounted at `RouteRootPath`.
  - Must point at a public, available version or the route-root entry falls back to the archive-style recovery surface.
- `versions[].version`
  - Exact version identifier such as `1.2.3` or `1.2.3-rc.1`.
- `versions[].label`
  - Optional reader-facing label shown in the archive. Defaults to `version`.
- `versions[].summary`
  - Optional archive summary copy.
- `versions[].exactTreePath`
  - Path to the exported stable docs subtree for one exact release.
  - Must be relative to `AppSurfaceDocs:Versioning:TrustedReleaseRootPath`. When that option is unset, the trusted release root defaults to the directory containing the catalog file.
  - Values such as `./releases/1.2.3` are valid after normalization. Rooted paths and paths containing `..` are unavailable and are never mounted.
  - AppSurface Docs can mount that same artifact at `RouteRootPath` for the recommended alias and at `{RouteRootPath}/v/{version}` for the exact release surface.
- `versions[].releaseManifestSha256`
  - Required SHA-256 digest of `.appsurface-docs-release-manifest.json` for public exact trees.
  - When present, AppSurface Docs verifies the manifest digest, manifest schema, listed file lengths, listed file digests, and handler-servable file coverage before mounting the release.
  - When absent, the public version is unavailable and is not mounted because mounted archive HTML, JavaScript, CSS, SVG, and the root `search-index.json` must be proven against a catalog trust anchor.
  - A manifest inside an archive is not trusted by itself; the catalog-pinned digest is the trust anchor.
- `versions[].supportState`
  - Archive posture badge. Supported values are `Current`, `Maintained`, `Deprecated`, and `Archived`.
- `versions[].visibility`
  - Archive visibility policy. Supported values are `Public` and `Hidden`.
- `versions[].advisoryState`
  - Release-level warning badge. Supported values are `None`, `Vulnerable`, and `SecurityRisk`.

### Version aliases

Use a named alias when readers need a memorable route that maintainers can retarget to one already-published exact
release. Aliases are explicit catalog pointers; labels such as `stable`, `preview`, `lts`, and `v1` have no built-in
meaning, freshness, support, or promotion behavior. The exact release remains the identity in canonical metadata
and the archive. Keep [`recommendedVersion`](#published-version-catalog) independent: it still controls the route-
family root alias and is never inferred from a named label.

Add `aliases` to the existing version catalog. Omit it, set it to `null`, or use an empty array to leave the `{root}/a`
namespace inactive and preserve existing routing. A nonempty array or malformed non-null declaration activates
ownership of that namespace for the host lifetime, including when every entry is invalid, hidden, or unavailable:

```json
{
  "recommendedVersion": "0.2.0-preview.11",
  "versions": [
    {
      "version": "0.1.0",
      "exactTreePath": "./releases/0.1.0",
      "releaseManifestSha256": "e0cfc160ab116cf13a94b603c665b63115e5db7eece01dfc67634a8b9dfaa30a",
      "visibility": "Public"
    },
    {
      "version": "0.2.0-preview.11",
      "exactTreePath": "./releases/0.2.0-preview.11",
      "releaseManifestSha256": "5fbd511d7b66faf49bbadf76b6b412f9f4971671c15ac56b266fbb6eeb319bdd",
      "visibility": "Public"
    }
  ],
  "aliases": [
    { "name": "stable", "version": "0.1.0", "label": "Stable", "summary": "First stable release." },
    { "name": "preview", "version": "0.2.0-preview.11", "label": "Preview", "summary": "Current preview." },
    { "name": "v1", "version": "0.1.0", "label": "Version 1", "visibility": "Public" }
  ]
}
```

Each `AppSurfaceDocsVersionAlias` descriptor has these fields:

- `name` (required): trimmed and lowercased invariantly, then validated as 1–64 ASCII characters. The first and last
  characters must be ASCII letters or digits; interior characters may also be `.`, `_`, or `-`. Thus `" Stable_1 "`
  becomes `stable_1`; slashes, percent signs, Unicode letters, embedded whitespace, and edge punctuation are invalid.
- `version` (required): an exact, case-insensitive catalog version identifier. It never names another alias.
- `label` (optional): reader-facing archive text; blank or omitted values use the normalized name.
- `summary` (optional): reader-facing explanation. There is no product-imposed display-text ceiling; ordinary JSON
  depth, process memory, filesystem, and rendering limits still apply.
- `visibility` (optional): `Public` by default or `Hidden`. A hidden alias is retained for operator inspection but is
  omitted from public archive data and is not served publicly. JSON accepts the enum names case-insensitively and
  defined numeric enum values; prefer the named strings for readable configuration.

`AppSurfaceDocsVersionCatalog.Aliases` is an additive `List<AppSurfaceDocsVersionAlias>` initialized empty. The resolved
catalog keeps its existing four-positional-member constructor/deconstruction and sentinel defaults; it adds
`IReadOnlyList<AppSurfaceDocsResolvedVersionAlias> Aliases { get; init; } = []` and
`bool IsAliasNamespaceActive { get; init; } = false`. Each `AppSurfaceDocsResolvedVersionAlias` retains operator provenance: normalized name,
`ConfiguredVersion`, a `TargetVersion` only when safe to disclose, display/visibility data, validity and conflict
state, and diagnostic code. Do not serialize this operator model as the public archive model. The public projection
contains only safe public rows and never hidden target identifiers, invalid raw configuration, or physical paths.
Invalid entries fail individually; duplicate normalized names invalidate the whole group. Active namespace ownership
remains even when entries cannot be served, so an invalid or absent label cannot fall through to another Docs surface.
See [alias diagnostics](#alias-diagnostics) for stable codes and fixes.

The catalog service discovers alias declaration ownership as soon as the JSON root is valid, before trusted-root or
version-tree resolution. If a later root/tree step fails, the prior exact-catalog failure semantics remain, while a
discovered active alias namespace stays owned with unavailable entries; no partial public alias target is published.
An ordinary catalog read/JSON failure before declarations can be discovered keeps the prior unavailable-catalog
behavior. Omitted, `null`, and empty collections remain inactive.

Resolved operator fields are additive and non-positional:

| Property | Meaning |
| --- | --- |
| `Name` | Normalized valid name, or `null` for an invalid authored name. |
| `Label` / `Summary` | Validated reader copy; label defaults to normalized name when blank, summary defaults to `null`. |
| `Visibility` | Parsed visibility, defaulting to `Public` when omitted/null; `null` when an authored value is invalid. |
| `ConfiguredVersion` | Trimmed configured exact target for operator diagnostics; may identify a hidden target and must not be publicly projected. |
| `TargetVersion` | Existing `AppSurfaceDocsResolvedVersion` object for a known public exact target; `null` for hidden or unresolved targets. Its `Version` identifies the exact release. |
| `RootUrl` | Alias root only when the name is valid; otherwise `null`. |
| `IsAvailable` | True only for a valid, unique public definition with a verified available public target. |
| `IsDefinitionValid` | Whether the name and descriptor metadata are structurally valid, independent of target availability. |
| `HasExplicitPublicVisibility` | True only when the descriptor explicitly selected `Public`; omitted/null visibility still defaults public. |
| `IsNameConflict` | True for every member of a duplicate normalized-name group. |
| `DiagnosticCode` / `AvailabilityIssue` | Stable operator code plus generic sanitized reader recovery copy where applicable; neither is a machine-readable error payload contract. |

An available public alias points directly to one public, archive-verified, available exact version. Alias chains,
implicit fallback, automatic promotion, CLI validation/promotion commands, and hot reload are outside this API.
Catalogs resolve once for the host lifetime. To retarget, publish and verify the target first, atomically replace the
catalog, then restart or redeploy every host. Exact release URLs and trees remain independently addressable.

For a route root `/docs`, a healthy `stable` entry mounts at `/docs/a/stable`, while the exact release remains at
`/docs/v/0.1.0`. Links, navigation, assets, search results, and fragments stay alias-local; canonical and Open Graph
metadata identify the exact version. `DocsUrlBuilder.BuildAliasRootUrl(string)` and
`BuildAliasDocUrl(string, string)` build app-relative alias URLs with the same name grammar; they validate syntax, not
whether a configured public alias exists. Invalid names throw `ArgumentException`; a null name throws
`ArgumentNullException`. Existing route-root, `PathBase`, and `PublicOrigin` behavior governs URL generation:
`PublicOrigin` affects absolute canonical metadata and does not gain `PathBase`. Custom roots use the same contract
(for example, `/foo/bar/a/stable`); a root-mounted family uses `/a/stable` and `/v/{version}`.

Owned requests are classified from the received raw target together with framework path coordinates so normalization
cannot hand an unsafe or unknown path to live, recommended, exact, or another named Docs route. The selected endpoint
still runs through normal host routing, authentication, authorization, and endpoint conventions. Owned `GET`/`HEAD`
requests and their auth, redirect, not-found, and method responses carry `Cache-Control: no-store` at header commit;
unsupported methods return `405` with `Allow: GET, HEAD`, and `HEAD` has no body. Missing pages are terminal `404`s
even when another alias or the recommended tree contains that path. Recovery omits rejected raw paths, physical paths,
and hidden target details. Invalid/unknown owned paths are terminal `404`s; invalid received-path evidence emits only
the bounded `ASDOCSALIAS010` operator warning. Frozen route-manifest redirects preserve their recorded identity and
never trigger fallback.

Alias names reserve `{RouteRootPath}/a`. Startup checks the frozen Docs-owned route inventory, live routes, and
recommended handler inventory (including frozen canonical/source-shaped paths) for collisions, including
ancestor/descendant overlaps. A collision fails startup with a control-safe route description truncated at 256 UTF-8
bytes and corrective action; exact `/v/.../a` paths are outside this namespace. Inventory and
verified identities are frozen for the host lifetime: added files do not become servable, and in-place archive changes
are refused by existing integrity checks. Publish complete immutable trees before startup; there is no watcher or
per-request full collision rescan.

#### Named-host routing hook

The default `AppSurfaceDocsWebModule` installs alias ownership automatically when its namespace is active. For named
`AppSurfaceDocsInstance` handles, call `UseAppSurfaceDocsAliases` after `PathBase`/forwarded-path setup and before
routing, authentication, authorization, or any response writer. Then map all handles and finalize them on that same
builder. Repeated calls on one builder are idempotent; an active named alias without the hook fails finalization with
`ASDOCSALIAS011`. Alias-free named hosts need no hook.

At the first ownership selection, the hook freezes namespace roots and their fully built endpoints in one
snapshot, then publishes it to concurrent requests. Classification and endpoint lookup use that same snapshot;
endpoint conventions and authorization metadata remain attached to the original endpoints. Finish all mapping and
finalization before serving requests: rebinding after ownership selection begins is rejected.

<!-- appsurface:snippet id="docs-alias-named-host" file="Web/ForgeTrust.AppSurface.Docs.Tests/AppSurfaceDocsVersionAliasPublicApiConsumerTests.cs" marker="docs-alias-named-host" lang="csharp" -->
```csharp
private static WebApplication ConfigureNamedAliasHost(WebApplicationBuilder builder)
{
    var publicDocs = builder.Services.AddAppSurfaceDocs(
        "public",
        builder.Configuration.GetSection("AppSurfaceDocs:Public"));
    builder.Services.AddAuthentication();
    builder.Services.AddAuthorization();

    var app = builder.Build();
    app.UsePathBase("/products");
    app.UseAppSurfaceDocsAliases();
    app.UseRouting();
    app.UseAuthentication();
    app.UseAuthorization();

    IEndpointRouteBuilder endpoints = app;
    endpoints.MapRazorWire();
    publicDocs.MapEndpoints(endpoints).AllowAnonymous();
    endpoints.FinalizeAppSurfaceDocsInstances();

    return app;
}
```
<!-- /appsurface:snippet -->

Do not move the hook after `UseRouting` or place a response-writing middleware ahead of it. A hook on another
application builder does not satisfy the named instance requirement. Authentication and authorization remain
host-owned; the hook selects the real convention-bearing endpoint rather than bypassing it.

#### Rollout and operating limits

Upgrade the Docs runtime on every host before deploying a nonempty `aliases` array; an older runtime does not own the
namespace. Alias-free catalogs need no migration. Verify exact archives with the existing
[`docs verify-archive` command](../../Cli/ForgeTrust.AppSurface.Cli/README.md#appsurface-docs-verify-archive), stage the
catalog and trees together, inspect startup collision results, then smoke-test archive rows, navigation, search,
exact canonical metadata, `HEAD`, unsupported methods, and a missing page before switching traffic. Retarget by
atomically replacing the catalog and restarting/draining the fleet. Roll back by restoring the prior verified catalog
and restarting. Removing aliases can reactivate legacy `/a` routing and must be deliberate.

`no-store` asks compliant HTTP caches not to store owned responses. It does not purge application caches, rewrite
proxy/CDN policy, or make a rolling fleet atomic: old and new processes may serve different pointers until drained.
Check each proxy/CDN's behavior and drain mixed-version hosts when readers require one pointer view. This feature adds
no cache-purge infrastructure, cross-host synchronization, hot reload, telemetry, or promotion workflow.

There is no alias-count ceiling or new catalog-byte/display-text ceiling. Parsing inherits the existing JSON maximum
depth of 64; actual catalog size, tree inventory, and rendered output remain subject to process memory, filesystem,
and configured rewritten-file limits. Alias resolution/projection use startup snapshots and share one file provider
and frozen verified cache per physical target within an instance; providers are disposed with the host. They do not
verify/export a tree per label or scan all aliases per request. For 10,000- and 20,000-label observations, record the
runtime/OS/build/fixture, label and distinct-target counts, warmup, resolution/projection/render elapsed time and
allocation scope separately, rendered response size, row order/count, and selected first/middle/last requests. These
are evidence observations, not supported maxima, capacity promises, timing thresholds, or SLOs. A warm human
onboarding target of at most five minutes is unobserved and is not a CI gate.
For the pinned stable/prerelease artifacts and expected route-by-route proof, follow the
[Issue #176 acceptance fixture](../../docs/plans/issue-176-fixtures/README.md) alongside the
[consumer walkthrough](./use-appsurface-docs.md#configure-and-verify-moving-version-aliases).

### Alias diagnostics

Alias configuration/request warning logs use fixed codes and structured reason/action/documentation fields, validated
names where available, and entry indices/group count where relevant. They never log rejected raw paths, malformed
authored names, display text, hidden target identifiers, or physical paths. Follow the corrective action, update
trusted configuration or middleware order, and restart to rebuild the immutable snapshot. Existing
`ASDOCSARCHIVE` diagnostics remain authoritative for manifest and file-integrity failures. The config-log fields are
`AliasDiagnosticCode`, `AliasReason`, `AliasAction`, `DocumentationReference`, `AliasName`, `EntryIndices`, and
`GroupCount`; unused string fields are empty and unused indices/counts are empty/zero. Request code `010` logs fixed code/reason/action and
`DocumentationReference`, without arbitrary request strings. Startup collision/missing-hook exceptions carry their
stable numeric code and safe corrective guidance.

Precedence is shape, then name, then metadata; duplicate-name code `005` replaces target-resolution diagnostics for
the entire normalized group and is emitted once per group. Request code `010` uses a bounded one-time warning and
does not retain arbitrary request strings.

| Code | Cause | Fix |
| --- | --- | --- |
| [`ASDOCSALIAS001`](#asdocsalias001) | `aliases` is neither an array nor `null`. | Use descriptor objects in an array, or omit/null the collection; restart. |
| [`ASDOCSALIAS002`](#asdocsalias002) | An item is not an object, including `null`. | Replace or remove the indexed item; restart. |
| [`ASDOCSALIAS003`](#asdocsalias003) | Name is missing, has the wrong type, or fails the trimmed 1–64 ASCII grammar. | Set a valid name such as `stable`, `preview`, or `v1`; restart. |
| [`ASDOCSALIAS004`](#asdocsalias004) | Required target or display/visibility metadata has an invalid type/value. | Use a string exact `version`, string `label`/`summary` when supplied, and supported `visibility`; restart. |
| [`ASDOCSALIAS005`](#asdocsalias005) | Multiple entries normalize to one name; the whole group is invalid. | Rename/remove duplicates. One group diagnostic records entry indices/count; restart. |
| [`ASDOCSALIAS006`](#asdocsalias006) | Target does not match an exact catalog version. | Point `version` to an exact identifier in `versions`; restart. |
| [`ASDOCSALIAS007`](#asdocsalias007) | Target version is hidden. | Select a public exact version or keep the alias hidden; restart. A valid hidden alias alone is not an error. |
| [`ASDOCSALIAS008`](#asdocsalias008) | Public target is unavailable, unverified, or trusted-root resolution failed. | Publish/verify the exact tree and manifest pin; correct trusted-root settings; inspect any `ASDOCSARCHIVE` evidence; restart. |
| [`ASDOCSALIAS009`](#asdocsalias009) | Active `{RouteRootPath}/a` overlaps a frozen Docs-owned route. The startup message has a control-safe bounded route. | Move the conflicting route/configuration; route order is not a fix. Restart. |
| [`ASDOCSALIAS010`](#asdocsalias010) | Owned request cannot be validated against raw/framework path coordinates. It is terminal; a one-time warning records a fixed reason. | Preserve `RawTarget`, apply `PathBase` before the hook, and correct proxy forwarding; restart if pipeline setup changed. |
| [`ASDOCSALIAS011`](#asdocsalias011) | Active named aliases lack the hook marker on their endpoint builder. | Install `UseAppSurfaceDocsAliases()` on the same builder after path setup and before routing/auth; then map and finalize; restart. |

Operator correction example:

```json
"aliases": [
  { "name": "stable", "version": "0.1.0", "visibility": "Public" },
  { "name": "preview", "version": "0.2.0-preview.11", "visibility": "Public" }
]
```

The public archive never reveals hidden-target details during recovery. Automation should consume fixed codes and
structured fields; diagnostic prose is for people and is not a machine-parsing contract.

##### ASDOCSALIAS001

The collection has the wrong shape. Use an array of objects or omit/set `null` to disable aliases. The reason is
`collection-shape`; restart after correction.

##### ASDOCSALIAS002

An indexed item is not an object. Replace/remove it; the reason is `item-shape` and malformed item contents are not
echoed. Restart after correction.

##### ASDOCSALIAS003

The name is missing or invalid. Use a trimmed 1–64 character ASCII name with alphanumeric edges and only letters,
digits, `.`, `_`, or `-` inside. The reason is `invalid-name`; the rejected value is not logged. Restart after correction.

##### ASDOCSALIAS004

Required target or optional display/visibility metadata has an invalid type/value. Keep `version`, `label`, and
`summary` strings when supplied and use a supported visibility. The reason is `invalid-metadata`; restart after fix.

##### ASDOCSALIAS005

Multiple entries normalize to one name. Rename/remove every entry in the group. One group diagnostic retains safe
entry indices/count and duplicate status supersedes target-resolution errors. Restart after correction.

##### ASDOCSALIAS006

The configured version does not identify a `versions[]` entry. Choose an existing exact identifier; aliases cannot
point to aliases. Restart after updating the catalog.

##### ASDOCSALIAS007

The exact target exists but is hidden. Choose a public verified release or keep the alias hidden. A valid hidden alias
alone is not a diagnostic. Restart after a visibility/target change.

##### ASDOCSALIAS008

The target cannot safely be exposed because trusted-root/catalog resolution or archive verification is unavailable.
Verify the exact archive and manifest pin. Preserve the original `ASDOCSARCHIVE` trust evidence; correct it before
exposing the alias, then restart.

##### ASDOCSALIAS009

Startup found an overlap between the active namespace and the frozen live/recommended/Docs route inventory. The
exception identifies a bounded safe route and action. Resolve ownership; route order is not a safe fix. Restart to
rebuild and validate the inventory.

##### ASDOCSALIAS010

An owned request could not be classified safely from received and framework path coordinates. It is consumed without
content or fallback; the one-time warning uses fixed reason/action/reference fields. Preserve server `RawTarget`,
establish `PathBase` first, and install the hook before routing/writers. Review trusted proxy forwarding; do not log
the raw request path.

##### ASDOCSALIAS011

Named finalization found an active alias collection without `UseAppSurfaceDocsAliases()` on that exact builder. Install
the hook after path setup and before routing/auth/writers, then map all handles and call
`FinalizeAppSurfaceDocsInstances()`. Restart after correcting middleware composition.

### Release evidence bundles

Official AppSurface release preparation also writes `releases/v{version}.evidence.json` with schema `appsurface-release-evidence-bundle-v1`. That bundle is repository release-artifact consistency evidence: it can reference the catalog `exactTreePath`, the catalog `releaseManifestSha256`, release notes, release JSON, package release-note paths, and commit identity so release-prep and publish workflows can prove those fields agree.

Runtime archive trust does not move into the release evidence bundle. AppSurface Docs still mounts public exact trees only after the trusted version catalog pins `releaseManifestSha256` and local archive verification succeeds. A release evidence bundle is not a signature, hosted-build attestation, or replacement for `appsurface docs verify-archive`.

### Exact-version tree contract

Each `exactTreePath` directory is treated as a prebuilt static subtree for one exact release. It is usually exported from the stable `/docs` surface, and at minimum it must include:

- `.appsurface-docs-route-manifest.json` at the tree root for new exports
  - The hidden manifest freezes the docs-root-relative canonical route and alias graph that existed when the release was exported.
  - New exports also bind each logical identity to its ordinary HTML file through `canonicalArtifactPath` and declare `htmlUrlBase: "export-root"`; see [Frozen archive artifact routes](#frozen-archive-artifact-routes).
  - The finalized manifest does not store `PublicOrigin`, PathBase, exact-version mount roots, or absolute URLs. Artifact paths include the source docs prefix when it is an actual output directory.
  - Missing route manifests are tolerated for older pinned archives, but archive alias recovery is unavailable for that release.
  - Verified archives parse this manifest from bytes covered by `.appsurface-docs-release-manifest.json`; malformed pinned route manifests keep the release unavailable because redirects are behavior-affecting archive content.
- `.appsurface-docs-release-manifest.json` at the tree root for new exports
  - The hidden release manifest lists the final exported files, byte lengths, nonblank content types when known, SHA-256 algorithm names, and lowercase SHA-256 digests.
  - The manifest is deterministic and is written after final export materialization, so rewritten HTML, redirect artifacts, binary assets, and `.appsurface-docs-route-manifest.json` are covered.
  - Export refuses unsupported hidden paths such as `.nojekyll` or `.well-known/...` with `ASDOCSARCHIVE005` instead of printing a catalog pin the runtime cannot verify.
  - The manifest excludes itself. Its own SHA-256 digest is printed by export and should be copied into `versions[].releaseManifestSha256`.
  - The release manifest proves local archive integrity only when the trusted catalog pins its digest. It is not a signature or build provenance attestation.
- `.appsurface-docs-concepts.json` for each new Docs export
  - The `appsurface-docs-concepts-v1` sidecar is generated before the release manifest and is covered by its digest. It lists every public canonical page, its locale, nullable concept ID, title, emitted anchor IDs, and resolved `sectionLanding` eligibility.
  - The sidecar route names must match public canonical winners in `.appsurface-docs-route-manifest.json`; aliases and collision losers are not entries. Physical destinations continue to come from the validated canonical artifact mapping.
  - `identityCoverage` is `complete` only when every entry has an authored concept ID. Any unspecified ID makes it `partial`; a missing sidecar is legacy/unknown coverage. A missing ID in a partial index cannot establish that a concept is absent.
- `index.html` at the tree root
- `search.html` at the tree root
  - The shell should contain useful server-rendered anchors before JavaScript runs: starter query URLs and browse recovery links for the strongest available docs entry points.
- `search-index.json` at the tree root
  - The payload must remain valid JSON with a top-level `documents` array so version-local search can load safely.
  - Every `documents[]` entry must include non-empty string `path` and `title` properties.
  - Each `documents[].path` value is archive metadata, not a general URL field. Store canonical, root-relative AppSurface Docs paths such as `/docs/guide.html`, `/docs/packages/README.md.html`, `/docs/v/1.2.3/guide.html` for that same version, or `/docs/guide.html?q=term#section`.
  - Do not store request `PathBase`, `PublicOrigin`, custom `RouteRootPath`, deployment-specific aliases, protocol-relative URLs, absolute URLs, executable schemes, traversal, encoded separators, or docs operational/assets routes such as `/docs/search`, `/docs/search-index.json`, `/docs/search.css`, `/docs/search-client.js`, `/docs/_health`, `/docs/_routes`, or `/docs/_search-index/refresh`.
  - Missing or blank `path`/`title` values, malformed payloads, and unsafe `path` values cause AppSurface Docs to reject only the affected published release tree during startup validation.
  - The payload must stay under `AppSurfaceDocs:Versioning:MaxRewrittenFileSizeBytes`; oversized payloads are rejected during catalog validation before JSON parsing, so the release is marked unavailable before readers hit broken search.
  - For additive `recommendedPages` rows, old-member behavior, nested-path validation, and safe archive recovery, see [Recommended next reads](#recommended-next-reads).
- `search.css` at the tree root. The bundled search stylesheet carries search-local fallbacks for the shared style tokens so exact release search controls remain styled even when a historical/static export does not include `site.gen.css`.
- `search-client.js` at the tree root
- `outline-client.js` at the tree root for outline-aware exports whose HTML references the page-local outline runtime
- `rich-authoring-client.js` at the tree root for exports whose HTML references the page-local tabs enhancement
- `/_content/ForgeTrust.RazorWire/razorwire/page-navigation.js` when exported HTML contains RazorWire page-navigation roots. The standard RazorWire scripts output lazy-loads this runtime from an inline detector, so static exports must materialize the package asset even though it is not a literal `<script src>` in the original HTML.
- `minisearch.min.js` at the tree root
- any section, detail, partial, and asset routes that belong to the exported docs surface for that release

AppSurface Docs does not regenerate these trees at request time. It resolves extensionless requests back to the exported `.html` files and rewrites stable-root HTML plus `search-index.json` payloads so the same artifact can serve both the recommended alias and `{RouteRootPath}/v/{version}` honestly, including custom roots such as `/foo/bar`. Exported `.html` files and the root `search-index.json` must stay under the published tree rewrite limit in `AppSurfaceDocs:Versioning:MaxRewrittenFileSizeBytes`. Oversized rewritten artifacts fail closed instead of streaming unrewritten content; other static assets continue to stream normally. Mounted active archive files are checked at request time against the verified release manifest: rewritten `.html` and root `search-index.json` are compared against the exact bytes read for rewrite, while `.js`, `.css`, and `.svg` are rehashed before streaming. Mounted responses include `X-Content-Type-Options: nosniff` and `Referrer-Policy: no-referrer`; mounted HTML also receives a sandboxed no-script CSP, and mounted SVG receives a script-blocking CSP. The mount contract has two roots: `MountRootPath` controls normal serving, links, assets, search config, search-index payloads, and redirects; `CanonicalRootPath` controls only `<link rel="canonical">` metadata. Exact mounts self-canonicalize. Recommended alias mounts use the route-family root as `MountRootPath` and the matching exact-version root as `CanonicalRootPath`, so `/docs` remains friendly while crawlers see `/docs/v/{version}` as the durable duplicate URL.

### Concept-switch artifacts

Each new Docs export writes `.appsurface-docs-concepts.json`, schema `appsurface-docs-concepts-v1`, alongside the frozen route and release manifests. Each entry represents one public canonical page with `canonicalRoutePath`, normalized `locale`, nullable `conceptId`, `title`, the anchor IDs actually emitted by the page, and optional `sectionLanding` eligibility (default `false`). The route must identify a public canonical winner in the frozen route manifest; an alias or raw losing landing candidate cannot supply identity or fallback eligibility. The physical HTML file remains bound by the route manifest's validated `canonicalArtifactPath` and the release manifest.

`identityCoverage` is `complete` when every canonical entry has an authored concept ID and `partial` when at least one does not. A missing sidecar is legacy/unknown. Only a complete target index can prove absence from the lack of a matching concept ID. Blank or absent IDs stay unspecified; do not infer one from a title, source path, body text, language relationship, or redirect alias.

The optional `versions[]` fields `conceptMapPath` and `conceptMapSha256` attach a legacy bridge to the catalog snapshot. Supply both or neither. The path is relative to `AppSurfaceDocs:Versioning:TrustedReleaseRootPath` (which defaults to the catalog directory) and must remain inside that trusted tree; the digest pins the exact bridge bytes. The bridge uses schema `appsurface-docs-concept-map-v1` and contains concept records with exact release memberships: `version`, the matching `releaseManifestSha256`, normalized `locale`, and either `kind: "page"` plus `canonicalRoutePath`, or `kind: "absent"`. Page memberships may include a validated `fallbackSectionRoute` and `sectionLanding` eligibility; absence memberships may offer a fallback section but cannot be landing pages. A bridge fills legacy identity facts; it cannot replace a different embedded concept ID, erase an embedded page with `absent`, or assign one legacy page to multiple concepts. Static publication reads the pinned bridge only from its trusted verification input. The generated public catalog removes `conceptMapPath` and `conceptMapSha256`, and the bridge bytes stay out of the public Pages tree; readers receive only validated page-local projections.

The [version-switching guide](../../guides/version-switching.md) contains the full authoring walkthrough and bridge example. Concept data is optional and is loaded into an immutable catalog-lifetime snapshot. Invalid or stale concept data quarantines its affected mapping groups, leaves healthy archive serving under the existing archive rules, and produces only operator diagnostics. A bad release manifest pin or frozen route manifest still follows the existing archive-unavailable behavior. Correct source metadata or catalog mappings, regenerate any changed exact tree, update the corresponding release pin and bridge-byte pin, and restart or redeploy to load the new snapshot.

Resolution is exact-release and locale-specific. The selected version alias first resolves to one eligible exact release. An embedded or bridged concept match, explicit absence, complete-index absence, and contradictory identity evidence are evaluated before same-route continuity. Same-route continuity is allowed only for a public canonical page in the established selected locale when no known identity contradicts it; logical route comparison uses the existing ordinal-ignore-case route rules and emitted URLs retain the target winner's spelling. Concept IDs compare ordinally and remain case-sensitive. Conflicting identities do not select a declaration-order winner. Titles, translations, text similarity, source filenames, and aliases never establish a cross-release match.

Hosted guide enhancement retains the accepted request mount's casing in its self-page binding, including `PathBase`, so a case-variant mount still displays validated transition notices. Counterpart, return, and recovery links continue to use configured roots and verified physical artifact mappings; physical filenames and anchor IDs are not case-folded.

Known absence means the selected locale has an explicit `kind: "absent"` membership or a complete target index has no matching ID. The reader sees **“No documented counterpart”** with the explanation that this does not establish whether the feature exists in that version. Partial or legacy evidence yields the generic **“No verified counterpart”** result; conflicts yield ambiguous recovery; an unavailable or hidden target gets a separate availability result. No hidden release identifiers, paths, titles, or mapping errors enter reader HTML.

Recovery first uses a valid authored `fallbackSectionRoute`. Without one, it selects the deepest public, serveable, selected-locale canonical ancestor only when that route is a strict non-root path ancestor and has verified `sectionLanding: true` eligibility. New indexes mark only the resolved public section landing winner; a legacy bridge must explicitly pin historical eligibility. If no unique eligible section exists, the reader can use target-version search and documentation home when those actions exist in the selected locale. The original verified guide remains a separate return action. A target in another language never silently substitutes for the selected locale. Fragment carry-over follows the target's own canonical fragment first and otherwise preserves only an exact emitted anchor ID; unrelated source query parameters are cleared.

Hosted and static output use the same resolver snapshot. Static links to exact-version pages use the selected mount and each page's frozen `canonicalArtifactPath`—for the default route root, `/docs/v/{version}/{canonicalArtifactPath}`. `canonicalRoutePath` remains the logical identity and is not concatenated into a physical filename. Static serving adds a generated derived-output inventory; transformed files are never labeled with the original archive digest. The generated public `versions.json` removes bridge paths and pins, and both the raw bridge bytes and full catalog stay in the private verification tree, outside Pages output. The publication plan reports this tree as `verification_root`, with `catalog_path` pointing to its `versions.json`; use those values with `appsurface docs verify-archive`. Each served page carries only its validated encoded incoming and outgoing switch projection; raw bridge artifacts and their catalog pins are never included in the serving tree. `docsFrom` is optional transition context, not an authorization token: the destination accepts only a source key present in its own incoming projection and bound to the same instance, exact release pin, locale, and canonical page. It does not trust caller-provided URLs or notices. Source keys are public SHA-256 identifiers; they do not enable a fetch, query lookup, Git lookup, archive scan, or live-catalog refresh.

The static runtime is authorized by its build-owned exact SHA-256 in an early meta CSP policy and matching `integrity` value; static meta does not enforce `sandbox`. Hosted HTTP responses keep the hosted sandbox policy and authorize scripts only when the verified packaged runtime is present. Both surfaces retain `connect-src 'none'`, inert encoded data, the existing sanitizer, and ordinary choice-page links when JavaScript is absent or blocked. The complete public and internal contract, including each surface's trust boundary, is in the [version-switching guide](../../guides/version-switching.md).

The `.appsurface-docs-serving-inventory.json` file describes the derived Pages payload, not an archive manifest. `sourceReleases` pins each public available exact tree by version, release-manifest SHA-256, and exact-tree path. `files` records generated switch/runtime/style/archive artifacts and every file in each mounted exact-version tree. Each record has a path, kind, optional source version and release-manifest pin, byte length, and SHA-256; transformed HTML/search artifacts and untouched mounted members are distinguished by `kind`. The inventory's hashes describe the actual serving bytes, while `releases/{version}/` remains the untouched archive used for verification.

### Concept-switch diagnostics

These stable codes are operator diagnostics. They do not appear in reader recovery HTML, which uses generic availability, **“No documented counterpart”** for known absence, and **“No verified counterpart”** for incomplete or conflicting identity. Known absence describes the documented release set only; it does not establish whether the underlying feature exists in that version. Expected validation failures give a correction without echoing rejected IDs, paths, bridge content, query strings, or exception messages.

| Code | Meaning | Safe correction |
| --- | --- | --- |
| `docs-concept-id-invalid` | An authored `concept_id` has the wrong type or does not meet the ID grammar. | Correct the authoring source, preserving the intended identity; export a complete tree and use its newly printed `releaseManifestSha256`. Do not edit the exported tree. |
| `docs-concept-index-invalid` | The concept sidecar is malformed, unpinned by the release manifest, or disagrees with the public canonical route inventory. | Re-export from the intended source/tag, verify the new exact tree, update its release pin, then restart or redeploy to load the catalog snapshot. The affected optional concept facts are quarantined while healthy archive serving follows the existing archive rules. |
| `docs-concept-map-invalid` | A bridge has an invalid path/digest pair, stale release membership, unsafe target, or conflicting identity facts. | Correct the complete catalog-wide mapping and provide matching `conceptMapPath` plus `conceptMapSha256`; repin changed bridge bytes and restart/redeploy. Resolve conflicts from authoring evidence rather than choosing a declaration-order winner. |
| `docs-switch-artifact-overflow` | A complete UTF-8 index, bridge, switch projection, or choice-page artifact exceeds `MaxRewrittenFileSizeBytes`. | Reduce the complete artifact or have the maintainer deliberately adjust the existing option within 1–33,554,432 bytes; this also changes the HTML/search-input budget. Apply the value to the host and static publication command, then re-export, verify and repin changed artifacts before retrying. |
| `docs-switch-runtime-invalid` | The packaged runtime is missing or its exact build-owned hash and `integrity` value do not match. | Restore/rebuild the matching Docs runtime package and regenerate the static serving output. Keep the approved CSP and matching integrity; do not add a broad script source or loosen CSP. |
| `docs-switch-processing-failed` | Unexpected hosted presentation or static switch assembly failed outside expected validation. | For hosted failures, use the existing request correlation (`Activity`/`TraceIdentifier`) to find the protected operator trace and provide that correlation to the maintainer. For static failures, use the Release diagnostic's sanitized failure type and bounded method context, repair the exact exports or metadata, and rerun `docs-publication`. Preserve the failing deployment; do not patch archive bytes or CSP. |

Expected validation and overflow messages use the existing safe logging or publication failure channel and do not include stacks. Unexpected processing keeps only a sanitized exception type and bounded method frames plus the existing correlation; reader HTML never receives the internal reason or trace. Static publication returns through the existing Release diagnostic envelope and stops before uploads on switch generation failure. See [`appsurface docs export` and `verify-archive`](../../Cli/ForgeTrust.AppSurface.Cli/README.md#appsurface-docs-export), [`docs-publication`](../../tools/ForgeTrust.AppSurface.Release/README.md#docs-publication), and the [full remediation walkthrough](../../guides/version-switching.md#diagnostics-and-correction).

### Published tree rewrite limit

`AppSurfaceDocs:Versioning:MaxRewrittenFileSizeBytes` is a public resource guard for published release trees. The default is `4194304` bytes (4 MiB), chosen to cover the generated AppSurface 0.1.0 docs archive while staying well below the supported ceiling. Hosts with larger generated docs can raise the value up to `33554432` bytes (32 MiB), but raising it increases per-request memory exposure for public rewritten HTML and search-index requests.

The `0.2.0-preview.11` exact docs tree has an 8,741,119-byte root `search-index.json`. Hosts that mount that archive through AppSurface Docs must set `AppSurfaceDocs__Versioning__MaxRewrittenFileSizeBytes=16777216` (16 MiB) before adding its catalog entry; the 4 MiB default marks the archive unavailable. Static Pages serves the exported file directly. The [archive verification command](../../Cli/ForgeTrust.AppSurface.Cli/README.md#appsurface-docs-verify-archive) needs the matching `--max-rewritten-file-size-bytes 16777216` option when checking that tree. The [AppSurface release workflow](https://github.com/forge-trust/AppSurface/blob/main/.github/workflows/release-publish.yml) uses a 20 MiB budget for its full repository search index and the retained exact archives it publishes alongside it.

The limit applies per artifact. In addition to rewritten HTML and the root `search-index.json`, it now bounds each concept index, pinned concept bridge, complete hosted/static switch fragment including encoded data and incoming contexts, and hosted choice page. Counts use UTF-8 bytes, include generated output, and reject whole artifacts rather than accepting a truncated prefix. The default remains 4 MiB and the supported range remains 1 byte through 32 MiB. There is no separate concept-switch limit: raising `AppSurfaceDocs:Versioning:MaxRewrittenFileSizeBytes` also raises the existing HTML/search-input budget. It does not cap the aggregate catalog or process memory. The [version-switching guide](../../guides/version-switching.md#size-limits-and-overflow) covers each caller's correction path.

The limit is not a general docs file-size policy, does not cap source harvesting, and does not block images, fonts, CSS, JavaScript, or other streamed assets. Existing oversized HTML and search-input requests keep their current rejection behavior. A hosted guide with a new switch artifact over budget remains readable: Docs discards the complete optional artifact, writes the complete generic “Version switching is unavailable for this guide.” notice with verified archive/return actions when the notice fits, and otherwise omits the optional UI while retaining existing navigation. A standalone hosted choice request returns a complete bounded 503 recovery page with only verified archive/return links, or an empty 503 if that full page cannot fit. Static publication fails before Docs-asset or Pages uploads and does not publish a partial serving inventory or degraded replacement. Reduce the artifact or deliberately adjust the shared option within its supported range, then re-export/repin changed bytes and retry publication; do not silently trim data or patch an immutable archive.

When the hidden frozen route manifest is present, mounted archives use it before file lookup to recover source-shaped Markdown aliases and declared redirect aliases. Legacy v1 manifests retain their logical redirects: alias `packages/README.md` with canonical route `packages` redirects to `/docs/v/1.2.3/packages` at that exact mount. New manifests use the validated physical mapping described below, including direct logical canonical requests. Redirects preserve query strings; request fragments cannot be preserved because browsers do not send them to the server, but the frozen canonical route may include its own fragment such as `guide#advanced`. Exporters should validate `.appsurface-docs-route-manifest.json`, `search-index.json`, `search.css`, `search-client.js`, `minisearch.min.js`, the [RazorWire page-navigation runtime](../ForgeTrust.RazorWire/Docs/page-navigation.md), and applicable [outline](#page-local-outline-behavior) and [rich-authoring](#rich-authoring) runtimes before publishing because missing required runtime assets or malformed search payloads keep a release unavailable or incomplete. The version catalog intentionally does not crawl historical HTML to infer optional runtimes; old exact archives stay immutable, and modernization requires an explicit rebuild from source into a new self-contained tree. Use the [RazorWire CLI](../ForgeTrust.RazorWire.Cli/README.md) or another static-export pipeline to publish those trees ahead of time.

### Frozen archive artifact routes

Logical route identity and physical export layout have different purposes. `canonicalRoutePath` preserves the identity used by the [live route catalog](#document-route-identity) and recommendation `targetId`; `canonicalArtifactPath` identifies the ordinary HTML member inside the complete exact tree. Use the mapping when mounting newly exported archives whose source docs root appears in their output layout. It does not change live routes, ranking, or authored order.

The additive fields use the existing `appsurface-docs-route-manifest-v1` schema:

| Field | Shape and behavior |
| --- | --- |
| `htmlUrlBase` | Optional top-level string. New finalized exports use exactly `"export-root"` and supply a mapping for every entry. Absence of both new fields preserves legacy v1 behavior. Unknown values or partial mappings reject the new manifest. |
| `entries[].canonicalArtifactPath` | Nonblank whole-output-root relative `.html` filename, for example `docs/packages/guide.html` or root `index.html`. No leading slash, backslash, colon, query, fragment, percent escape, control character, empty segment, or hidden/dot segment. Must name an ordinary same-tree file covered by the pinned release manifest. |
| `entries[].canonicalRoutePath` | Existing logical identity, including the empty root identity and an optional canonical fragment. It remains independent of the artifact path. |

For example, canonical identity `packages/guide#advanced` can map to physical `docs/packages/guide.html`. Alias `packages/guide.md?from=old` at `/docs/v/1.2.3` receives `301 Location: /docs/v/1.2.3/docs/packages/guide.html?from=old#advanced`. A custom mount `/handbook/v/1.2.3` uses that same physical member below its own root; a request PathBase `/app` prefixes the result once. Direct logical canonical and root requests use the mapping too, while requests already naming a physical canonical file are served directly.

The [Docs export command](../../Cli/ForgeTrust.AppSurface.Cli/README.md#appsurface-docs-export) stages a private `exportCanonicalLiveUrl` for each entry. After canonical HTML materialization, the exporter derives `canonicalArtifactPath` from the successful ordinary outcome, removes the staging members, and writes the final route manifest before release hashing. Remaining staging data rejects archive activation. Missing targets, alias artifacts, unsafe files, duplicate physical targets, and collisions with another logical canonical or alias route fail export with [`RWEXPORT012`](../ForgeTrust.RazorWire.Cli/README.md#export).

Static HTML, frame sources, generated alias pages, and the generic static search index keep bare publish-root artifact URLs, such as `/docs/packages/guide.html`, so they work on a generic static host. A verified mounted archive projects these HTML URLs beneath its selected mount, including assets and redirect refresh URLs. The separate frozen root `search-index.json` uses `/docs` followed by the whole-root artifact path, such as `/docs/docs/packages/guide.html`, before its [archive path projection](#recommended-next-reads). The generic index normally remains beneath the source docs root. For source root `/`, it is named `search-index.static.json`; exported HTML selects that file through `docsSearchIndexUrl`, and the archive handler selects the frozen root index at its mounted URL. Both indexes retain complete rows, ordering, identities, and explanation metadata, and the release manifest covers each file independently. See [Documentation recommendation export](../ForgeTrust.RazorWire.Cli/README.md#documentation-recommendation-export) for the producer contract. Enabling release integrity hashing does not change static HTML into mounted URLs.

Archive verification binds every mapping to the same pinned ordinary HTML member. Before issuing a mapped redirect, the handler checks the physical tree and the target's current length and SHA-256 again. A missing, changed, unsafe, or uncovered target refuses the redirect and cannot fall through to generated alias HTML. Correct the source/layout, re-export using coordinated Docs and CLI packages, update the trusted catalog pin, and run [`appsurface docs verify-archive`](../../Cli/ForgeTrust.AppSurface.Cli/README.md#appsurface-docs-verify-archive). Do not hand-edit an immutable historical archive to retrofit this contract; older v1 archives retain their recorded behavior.

If a strict search-index path failure appears after upgrade, inspect the affected tree's `search-index.json`, find the reported `documents[index]`, and rewrite valid docs pages back to canonical `/docs/...` paths. For example, replace `https://docs.example.com/foo/bar/guide.html`, `/some-base/docs/guide.html`, or `/foo/bar/guide.html` with `/docs/guide.html` before rebuilding or republishing the archive. Do not repair unsafe rows by pointing them at external sites or operational docs endpoints; those entries should be removed or regenerated from a valid docs route.

### Archive ordering

- The public archive preserves the authored order of `versions[]` from the catalog.
- Use that list order when you want a specific narrative ordering that differs from plain lexical version sorting.

### Availability and failure behavior

- Version validation is best-effort and release-local.
- A missing or malformed `exactTreePath` marks only that release unavailable.
- A missing, invalid, or unsafe `TrustedReleaseRootPath` is catalog-level configuration failure. The archive shows a sanitized availability message, logs retain operator details, and no published exact tree is mounted.
- A public version with a valid `releaseManifestSha256` pin mounts only after archive verification succeeds.
- A public version with a `releaseManifestSha256` pin whose manifest is missing, mismatched, malformed, incomplete, or inconsistent is unavailable and does not mount.
- A public version without `releaseManifestSha256` is unavailable and does not mount. Generate a fresh export and copy the printed digest into the catalog.
- Healthy published versions and the live preview surface continue to load.
- If the configured `recommendedVersion` is hidden, missing, or unavailable, AppSurface Docs does not mount it at the route root; that entry route falls back to the archive-style recovery surface with a link to the live preview.

Archive verification diagnostics use stable `ASDOCSARCHIVE###` codes in structured logs. Common branches include `ASDOCSARCHIVE001` for a missing manifest, `ASDOCSARCHIVE002` for a catalog digest mismatch, `ASDOCSARCHIVE003` for unsupported schema or invalid payload, `ASDOCSARCHIVE004` for duplicate manifest paths, `ASDOCSARCHIVE005` for unsafe paths, `ASDOCSARCHIVE006` for missing listed files, `ASDOCSARCHIVE007` for length mismatch, `ASDOCSARCHIVE008` for digest mismatch, `ASDOCSARCHIVE009` for handler-servable files not listed in the manifest, and `ASDOCSARCHIVE010` for denied active archive files whose bytes are unverified or changed after startup. Public archive messages stay sanitized and do not expose absolute filesystem paths.

### Migrating absolute exactTreePath values

Older catalogs could point `exactTreePath` at an absolute filesystem path. Absolute values are now unavailable because catalog data must not choose an arbitrary public mount root.

Before:

```json
{
  "AppSurfaceDocs": {
    "Versioning": {
      "Enabled": true,
      "CatalogPath": "config/appsurfacedocs/versions.json"
    }
  }
}
```

```json
{
  "versions": [
    {
      "version": "1.2.3",
      "exactTreePath": "/srv/appsurface-docs/releases/1.2.3"
    }
  ]
}
```

After:

```json
{
  "AppSurfaceDocs": {
    "Versioning": {
      "Enabled": true,
      "CatalogPath": "config/appsurfacedocs/versions.json",
      "TrustedReleaseRootPath": "/srv/appsurface-docs/releases"
    }
  }
}
```

```json
{
  "versions": [
    {
      "version": "1.2.3",
      "exactTreePath": "1.2.3"
    }
  ]
}
```

### Pitfalls

- Do not set `AppSurfaceDocs:Routing:DocsRootPath` to the same value as `RouteRootPath` when versioning is enabled. That collides with the stable published-release alias.
- Do not configure only `DocsRootPath=/foo/bar/next` and expect archive routes to move to `/foo/bar`; set `RouteRootPath=/foo/bar` explicitly.
- Do not point `recommendedVersion` at a hidden or broken release tree.
- Do not omit `versions[].releaseManifestSha256` for public versions. Unpinned exact trees are unavailable and are not mounted.
- Do not put absolute paths in `versions[].exactTreePath`. Configure `TrustedReleaseRootPath` once, then keep catalog paths relative to that release store.
- Do not put the trusted release root, exact release trees, frozen route manifests, or served child assets behind symlinks, junctions, or other reparse points. AppSurface Docs denies them because published trees are public static-file roots.
- Do not expect the recommended alias to rewrite ordinary links to the exact-version route. Only canonical metadata moves from the alias root to the exact root.
- Do not assume `AppSurfaceDocs:Versioning:Enabled` means the runtime can read request-time bundles. This slice still serves the live preview from source and mounts published releases as static trees.
- Do not forget `search-index.json` in an exported release tree. A release without it is intentionally marked unavailable.
- Do not store deployment-specific search-index document paths in an exact tree. The archive stores canonical `/docs/...` paths; AppSurface Docs rewrites them to the recommended alias, exact-version route, custom route root, and request `PathBase` while serving.
- Do not treat `AppSurfaceDocs:Versioning:MaxRewrittenFileSizeBytes` as a cache, total CPU, aggregate-output, or process-memory limit. It bounds rewritten published `.html` and root `search-index.json` inputs plus each complete concept or version-switch artifact; under-limit artifacts can still require request-time parsing or publication work.
- Do not raise `AppSurfaceDocs:Versioning:MaxRewrittenFileSizeBytes` casually. Larger limits allow larger public request-time reads and larger generated switch artifacts; prefer shrinking or re-exporting unusually large HTML, search-index, or switch artifacts when practical. See the [version-switching size-limit guidance](../../guides/version-switching.md#size-limits-and-overflow).
- Do not hand-edit `.appsurface-docs-route-manifest.json` to add aliases. New exports validate duplicate aliases, aliases that collide with canonical routes, and aliases that equal their own canonical route. Legacy loading ignores ambiguous aliases and keeps serving normal files; new artifact mappings fail closed as a complete manifest. See [Frozen archive artifact routes](#frozen-archive-artifact-routes).
- Do not hand-edit `.appsurface-docs-release-manifest.json` after export. Any byte change requires copying the new manifest digest into `releaseManifestSha256`, and file changes require a fresh export.
- Do not describe catalog-pinned release manifests as signed provenance. A compromised catalog can pin compromised archive bytes; Sigstore, GitHub artifact attestations, and SLSA-style provenance are future trust layers.

`AppSurfaceDocs:CacheExpirationMinutes` is interpreted as minutes. Use shorter values for source-backed development hosts where authors need edits to appear quickly; use longer values for production hosts when harvesters are expensive or the docs corpus changes only during deploys.

### Harvest rebuild and search index refresh

`GET {DocsRootPath}/search-index.json` is a read-only reader endpoint. Legacy query strings such as `?refresh=1` and `?refresh=true` are ignored so crawlers, browser reloads, and copied reader links cannot mutate the server snapshot cache.

Packaged operator rebuild lives at `POST {DocsRootPath}/_harvest/rebuild`. The endpoint always requires MVC anti-forgery validation and a host-owned authorization policy named by `AppSurfaceDocs:Diagnostics:OperatorWritePolicy`. Blank or whitespace policy names are normalized to `null`; when `OperatorWritePolicy` is missing, AppSurface Docs falls back to `AppSurfaceDocs:Diagnostics:SearchIndexRefreshPolicy` for older hosts. When both are missing, packaged operator writes deny.

Packaged operator search-index refresh remains at `POST {DocsRootPath}/_search-index/refresh`. New hosts should prefer the neutral `OperatorWritePolicy`; existing hosts can keep `SearchIndexRefreshPolicy` while migrating.

| Surface | Route | Work performed | Browser return behavior | Preferred use |
| --- | --- | --- | --- | --- |
| Harvest rebuild | `POST {DocsRootPath}/_harvest/rebuild` | Invalidates the memoized docs snapshot and starts or queues a full source-backed harvest. | Redirects to `{DocsRootPath}/_harvest`; completion returns to the validated docs return URL. | Trusted maintainer authoring loop after source edits, package docs changes, or release verification. |
| Search-index refresh | `POST {DocsRootPath}/_search-index/refresh` | Invalidates the existing docs/search cache. The next reader or health request rebuilds on demand. | Returns `204 No Content`. | Compatibility with existing operator controls that only need cache invalidation. |

The target maintainer loop is under 5 minutes from a cold source-backed harvest and under 90 seconds for a warm rebuild where caches and build outputs are already available. Those are product targets, not hard timeouts: large repositories, slow harvesters, or strict health failures can exceed them.

```json
{
  "AppSurfaceDocs": {
    "Diagnostics": {
      "OperatorWritePolicy": "DocsMaintainerWrite"
    }
  }
}
```

```csharp
builder.Services.AddAuthorization(options =>
{
    options.AddPolicy(
        "DocsMaintainerWrite",
        policy => policy.RequireAuthenticatedUser()
            .RequireClaim("scope", "docs.maintainer.write"));
});
```

Production opt-in checklist:

- Set `AppSurfaceDocs:Harvest:Health:ExposeRoutes=Always` only in environments where trusted maintainers should access `_health` and `_harvest`.
- Set `AppSurfaceDocs:Diagnostics:OperatorReadPolicy` when `_harvest`, `_routes`, `_routes.json`, or the harvest progress stream should require a shared host-owned read policy.
- Set `AppSurfaceDocs:Harvest:Health:AuthorizationPolicy` only when `_health` and `_health.json` need a legacy or split-audience health-only policy; otherwise `OperatorReadPolicy` protects exposed health routes too.
- Register `UseAuthentication()` before `UseAuthorization()` in `ConfigureEndpointAwareMiddleware`.
- Configure `AppSurfaceDocs:Diagnostics:OperatorWritePolicy` to a host-owned policy that identifies docs maintainers explicitly. Do not rely on route exposure, network position, or development defaults as authorization.
- Keep MVC anti-forgery enabled for browser forms. Host-owned automation should use a separate authenticated job/admin endpoint when anti-forgery is not appropriate.
- Ensure any custom harvest-progress stream authorizer narrows the same trusted operator audience instead of widening it. With `OperatorReadPolicy` configured, the AppSurface Docs stream gate evaluates the read policy before custom stream authorization.
- Audit and rate-limit host-owned automation paths. The packaged browser route queues one rebuild behind an active run, but external job endpoints still decide their own replay and audit model.

A Razor/MVC operator surface can post to the packaged rebuild endpoint with the normal anti-forgery token:

```cshtml
@inject ForgeTrust.AppSurface.Docs.Services.DocsUrlBuilder DocsUrls

<form method="@DocsUrls.Routes.HarvestRebuildMethod" action="@DocsUrls.Routes.HarvestRebuild">
    @Html.AntiForgeryToken()
    <input type="hidden" name="returnUrl" value="@DocsUrls.Routes.Search" />
    <button type="submit">Rebuild docs</button>
</form>
```

Host automation should usually use a host-owned admin or job endpoint instead of the browser-form-shaped packaged route. After applying host-specific authentication, authorization, audit logging, and replay controls, call `AppSurfaceDocsHarvestCoordinator.RequestRebuildAsync(...)` so active rebuilds are queued through the same coordinator-owned state machine.

```csharp
app.MapPost(
    "/ops/docs/rebuild",
    async (
        ForgeTrust.AppSurface.Docs.Services.AppSurfaceDocsHarvestCoordinator coordinator,
        CancellationToken cancellationToken) =>
    {
        var result = await coordinator.RequestRebuildAsync(cancellationToken);
        return Results.Ok(new { result = result.ToString() });
    })
    .RequireAuthorization("DocsMaintainerWrite");
```

| Request state | Response |
| --- | --- |
| Missing or invalid anti-forgery token | Framework anti-forgery failure, normally `400` |
| No configured operator-write or compatibility refresh policy, blank policy, missing policy provider/service, or policy not found | `403` |
| Unauthenticated user after anti-forgery succeeds | `403` |
| Authenticated user who fails the configured policy | `403` |
| Authorized rebuild while no harvest is active | `302` to `_harvest`; rebuild starts immediately |
| Authorized rebuild while a harvest is active | `302` to `_harvest`; one rebuild is queued and the superseded run does not trigger terminal navigation |
| Authorized rebuild while a rebuild is already queued | `302` to `_harvest`; no duplicate rebuild is queued |
| Authorized search-index refresh | `204`, cache invalidated |
| Unsafe rebuild `returnUrl`, non-docs same-origin path, or `_harvest` loop | Accepted request falls back to the docs home as the completion return URL |
| Health routes hidden by exposure options | `404` for `_health`, `_harvest`, and `_harvest/rebuild` |
| Non-POST request to `{DocsRootPath}/_search-index/refresh` | `405` |
| Non-POST request to `{DocsRootPath}/_harvest/rebuild` | `405` |

Pitfalls:

- Do not set `CacheExpirationMinutes` to `0` to disable caching. AppSurface Docs rejects zero and negative values because every request would rebuild the docs snapshot and search index.
- Do not set tiny positive values below `0.016666666666666666` minutes; the search-index `Cache-Control` `max-age` header cannot represent sub-second cache lifetimes.
- Do not set fractional-second values such as `0.333` minutes. AppSurface Docs rejects values that cannot round-trip to a whole-second `max-age`.
- Do not set huge finite values such as `double.MaxValue`. AppSurface Docs caps the value so the derived search-index `Cache-Control` `max-age` remains representable.
- The search-index response uses the same duration for its private `Cache-Control` `max-age`, so client refresh behavior stays aligned with server-side snapshot reuse.
- Do not use `{DocsRootPath}/search-index.json?refresh=1` for operations. It is intentionally read-only compatibility noise; use the POST operator route or a host-owned automation path.
- Do not use `_harvest` as the completion `returnUrl`. AppSurface Docs rejects harvest-loop return URLs and returns to the docs home instead.

## Contributor Provenance

AppSurface Docs can render a lightweight `Source of truth` strip directly under the page title and summary on details pages. The strip is evidence-driven:

- `View source` links to the authored source when AppSurface Docs can identify one safely.
- `Edit this page` links to an edit surface when the host configures one safely.
- `Last updated` renders as relative time with an exact machine-readable `<time datetime="...">` value behind it.

If a page has no trustworthy contributor evidence, AppSurface Docs omits the strip entirely instead of rendering placeholder copy.

### Host configuration

Contributor provenance is configured under `AppSurfaceDocs:Contributor`:

```json
{
  "AppSurfaceDocs": {
    "Mode": "Source",
    "Source": {
      "RepositoryRoot": "/path/to/repo"
    },
    "Contributor": {
      "Enabled": true,
      "DefaultBranch": "main",
      "SourceRef": "8b7c6d5",
      "SourceUrlTemplate": "https://github.com/forge-trust/AppSurface/blob/{branch}/{path}",
      "SymbolSourceUrlTemplate": "https://github.com/forge-trust/AppSurface/blob/{ref}/{path}#L{line}",
      "EditUrlTemplate": "https://github.com/forge-trust/AppSurface/edit/{branch}/{path}",
      "LastUpdatedMode": "Git"
    }
  }
}
```

Field behavior:

- `Enabled` defaults to `true`. Set it to `false` to disable all contributor provenance rendering.
- `DefaultBranch` is the stable branch or ref used when expanding configured source and edit templates, and the fallback source ref for symbol links.
- `SourceRef` is the preferred ref for generated C# API symbol links. Use a commit SHA when the docs build knows one.
- `SourceUrlTemplate` and `EditUrlTemplate` support only `{branch}` and `{path}` tokens, and configured templates must include `{path}` so each page expands to its own source or edit target.
- `SymbolSourceUrlTemplate` supports only `{path}`, `{line}`, `{branch}`, and `{ref}` for generated C# API symbol links. It must include `{path}` and `{line}`.
- `LastUpdatedMode` supports `None` and `Git`. `None` is the default so hosts opt into git-backed freshness explicitly; `Git` resolves freshness from local repository history when a trustworthy source path exists.

Host contract:

- If `Enabled` is `false`, AppSurface Docs skips contributor rendering and does not enforce `DefaultBranch` or `{path}` template requirements at startup.
- If `Enabled` is `true` and `SourceUrlTemplate` or `EditUrlTemplate` is configured, `DefaultBranch` is required and AppSurface Docs fails options validation on startup when it is missing.
- If `Enabled` is `true` and `SourceUrlTemplate` or `EditUrlTemplate` is configured, that template must contain `{path}`. AppSurface Docs rejects startup when a template would collapse every page to one shared URL.
- If `Enabled` is `true` and `SymbolSourceUrlTemplate` is configured, the template must contain `{path}` and `{line}`, and unsupported `{token}` placeholders are rejected at startup. If it contains `{ref}`, AppSurface Docs uses `SourceRef` first and falls back to `DefaultBranch`; one of those values must be configured. If it contains `{branch}`, `DefaultBranch` must be configured.
- Templates expand both the branch and normalized source path segment-by-segment, so slash-separated refs stay readable while spaces and other special characters are still URL-escaped safely.
- Git-backed freshness runs during docs snapshot generation, not during view rendering. AppSurface Docs uses a bounded snapshot-time freshness budget so slow or wedged git lookups degrade to omitted timestamps instead of stretching one timeout across the whole docs corpus. If git is unavailable, shallow, or missing history for a page, AppSurface Docs omits only `Last updated`.
- Hosts that want `LastUpdatedMode: Git` in CI or export jobs must provide real history for the docs checkout. For GitHub Actions, use `actions/checkout` with `fetch-depth: 0` or another checkout shape that preserves commit history for the rendered files.

### C# symbol source links

Generated C# API pages can render small `Source` links beside documented types, enums, method overloads, and properties. These are symbol-level links, not page-level namespace links. Namespace API pages are synthetic and may contain declarations from many files, so AppSurface Docs only links a generated API symbol when the harvester captured an exact source path and 1-based declaration line for that rendered anchor.

`SymbolSourceUrlTemplate` is separate from `SourceUrlTemplate` because symbol links need `{line}` and page-level Markdown links do not. Prefer `{ref}` with `SourceRef` when publishing docs from CI so readers jump to the same code version used to build the docs:

```json
{
  "AppSurfaceDocs": {
    "Contributor": {
      "DefaultBranch": "main",
      "SourceRef": "8b7c6d5",
      "SymbolSourceUrlTemplate": "https://github.com/forge-trust/AppSurface/blob/{ref}/{path}#L{line}"
    }
  }
}
```

Built-in typed C# namespace pages carry safe source URLs in their internal semantic projection. Custom harvesters can still populate `DocNode.SymbolSourceProvenance`, but their legacy `Content` route renders links only when that content includes the compatible placeholder emitted by the public C# HTML adapter. The placeholder remains an implementation detail for legacy generated API HTML:

```html
<span data-appsurfacedocs-symbol-source="anchor-id"></span>
```

AppSurface Docs expands or removes those placeholders during snapshot generation before HTML sanitization runs. If a placeholder has no safe href, if the source path is not repository-relative, if the line number is invalid, if duplicate placeholders make an anchor ambiguous, or if multiple provenance entries claim the same anchor, AppSurface Docs omits the symbol link. A missing link is better than a confident wrong line.

When a namespace intro is merged into a generated namespace API page, the page-level strip still points to the intro source and uses the label `Namespace intro source`. The generated API symbols on the same page use their own inline `Source` links.

### Page-level overrides

Authors can supply a nested `contributor:` block in inline Markdown front matter or in a paired sidecar such as `page.md.yml`:

```yaml
contributor:
  hide_contributor_info: true
  source_path_override: Web/ForgeTrust.AppSurface.Docs/README.md
  source_url_override: https://github.com/forge-trust/AppSurface/blob/main/Web/ForgeTrust.AppSurface.Docs/README.md
  edit_url_override: https://github.com/forge-trust/AppSurface/edit/main/Web/ForgeTrust.AppSurface.Docs/README.md
  last_updated_override: 2026-04-22T23:19:00Z
```

Field behavior:

- `hide_contributor_info: true` suppresses the strip entirely for that page.
- `source_path_override` feeds template expansion and git freshness when the rendered page does not map cleanly to `DocNode.Path`. It must stay repository-relative; rooted paths and traversal segments are ignored.
- `source_url_override` and `edit_url_override` bypass template generation entirely. AppSurface Docs accepts only absolute `http`/`https` URLs or root-relative paths for these overrides.
- `last_updated_override` must stay a real timestamp. AppSurface Docs renders it through the same relative-time treatment as git-backed freshness.

### Automatic versus explicit provenance

AppSurface Docs is intentionally conservative about automatic provenance:

- Markdown pages use their harvested source path automatically.
- Harvested C# API symbols can get inline source links when `SymbolSourceUrlTemplate` is configured, but namespace-synthetic pages do not get one automatic page-level C# source link.
- Synthetic or merged pages can still opt into source, edit, or freshness evidence through explicit `contributor:` overrides.

This keeps AppSurface Docs from inventing fake precision for pages that do not have one trustworthy underlying source file.

### Pitfalls

- Do not configure source or edit templates without `DefaultBranch`. AppSurface Docs rejects that startup shape because local git state is too brittle to guess from.
- Do not configure source or edit templates without `{path}`. That shape cannot identify one source file per page, so AppSurface Docs rejects it at startup.
- Do not author free-text freshness copy in the provenance strip. Use `last_updated_override` for an exact timestamp, and use `trust.freshness` for broader lifecycle guidance.
- Do not expect shallow CI clones to populate `Last updated`. AppSurface Docs degrades safely by omitting freshness when history is unavailable. In GitHub Actions, prefer `actions/checkout` with `fetch-depth: 0` for pages that should surface git-backed freshness.
- Do not add `{line}` to `SourceUrlTemplate`; use `SymbolSourceUrlTemplate` for symbol links so Markdown page provenance keeps working.
- Do not invent additional `SymbolSourceUrlTemplate` tokens. AppSurface Docs rejects unsupported placeholders such as `{commit}` or `{linen}` instead of rendering silently broken links.
- Do not expect automatic edit links on namespace-synthetic API pages. Symbol links point to source browsing locations, while authored namespace intros keep the page-level edit link.

## Namespace Intros

AppSurface Docs can merge authored namespace-intro Markdown into a generated namespace API page so teams can explain a namespace in prose without replacing the generated symbol list. AppSurface-authored package/project namespace intros should use `NAMESPACE.md`; docs-owned namespace `README.md` paths remain supported for compatibility.

### Authoring contract

`NAMESPACE.md` qualifies as a namespace intro only when all of these are true:

- The C# API harvester generated a namespace page at `Namespaces/{Dotted.Namespace}`.
- The authored file is named `NAMESPACE.md`.
- The file is harvested as a root documentation node, not as a child fragment.
- `NAMESPACE.md.yml` declares `namespace: Dotted.Namespace`, or exactly one colocated `.csproj` resolves by `RootNamespace`, `AssemblyName`, project filename, or folder name to an existing generated namespace page.

Compatibility README paths qualify only when all of these are true:

- The C# API harvester generated a namespace page at `Namespaces/{Dotted.Namespace}`.
- The authored file is named `README.md`.
- The README is harvested as a root documentation node, not as a child fragment.
- The README directory resolves to the same dotted namespace as the generated page.
- The path has an explicit docs-owned prefix before the namespace directory, currently a `docs/` segment or a `Namespaces/` segment.

Positive examples:

| Source path | Merged target |
| --- | --- |
| `Web/ForgeTrust.RazorWire/NAMESPACE.md` | `Namespaces/ForgeTrust.RazorWire` |
| `docs/ForgeTrust.AppSurface.Web/README.md` | `Namespaces/ForgeTrust.AppSurface.Web` |
| `Namespaces/ForgeTrust.AppSurface.Web/README.md` | `Namespaces/ForgeTrust.AppSurface.Web` |

Negative examples:

| README path | Behavior |
| --- | --- |
| `Web/ForgeTrust.AppSurface.Web/README.md` | Stays a package README page. |
| `src/ForgeTrust.AppSurface.Web/README.md` | Stays a source-adjacent README page if harvested. |
| `README.md` | Stays the repository-root docs landing source. |
| `docs/Unknown.Namespace/README.md` | Stays a normal README page unless a generated `Namespaces/Unknown.Namespace` page exists. |

### Merge behavior

- The generated namespace page keeps its `Namespaces/{Dotted.Namespace}` route.
- Child namespace links render first when the generated page has them, then intro HTML is inserted as the namespace intro, then any `Common entry points` panel renders before generated type and member detail.
- A leading intro H1 is suppressed during merge because the namespace page shell already renders the page H1.
- The standalone intro node is removed after a successful merge so readers do not see duplicate pages.
- Intro metadata can override the namespace page metadata only when the field is meaningful for the merged namespace page. Authored `title`, `summary`, `aliases`, `keywords`, `related_pages`, `breadcrumbs`, contributor provenance, and `entry_points` transfer. Derived Markdown defaults, README/package visibility flags, canonical slugs, authored redirect aliases, trust metadata, localization metadata, section landing metadata, sequence metadata, and featured-page groups do not transfer.
- Intro-relative links are resolved from the source path before the standalone intro page is removed.
- Source-shaped requests for consumed intro paths redirect to the generated namespace page, including paths such as `Web/ForgeTrust.RazorWire/NAMESPACE.md`, `Web/ForgeTrust.RazorWire/NAMESPACE`, `docs/ForgeTrust.AppSurface.Web/README.md`, and `docs/ForgeTrust.AppSurface.Web/README`.
- Contributor provenance points at the intro source, while symbol-level source links still point at the generated API declarations.

### Common entry points

Namespace intro metadata can define a compact `Common entry points` panel. AppSurface's own package/project namespace intros should use colocated `NAMESPACE.md` plus `NAMESPACE.md.yml`:

```yaml
# Web/ForgeTrust.RazorWire/NAMESPACE.md.yml
namespace: ForgeTrust.RazorWire
title: ForgeTrust.RazorWire
summary: Start here for RazorWire registration, endpoint mapping, options, and stream-result entry points.
entry_points:
  - label: AddRazorWire(...)
    summary: Register RazorWire services and package-owned options.
    target: ForgeTrust-RazorWire-RazorWireServiceCollectionExtensions-AddRazorWire-method-group
    keywords:
      - register RazorWire
      - services
  - label: RazorWireOptions
    summary: Configure package behavior without replacing the rendering pipeline.
    target: ForgeTrust-RazorWire-RazorWireOptions
```

Entry-point fields:

- `label` is required, decoded, trimmed, and limited to 80 characters.
- `summary` is optional, decoded, trimmed, and limited to 220 characters.
- `target` is an anchor ID from the generated namespace page. Authors may include one leading `#`; AppSurface Docs stores it without the hash and allows only letters, digits, `_`, `-`, `.`, and `:`.
- `href` is an escape hatch used only when `target` is absent or invalid. It must be a fragment such as `#anchor` or an app-relative docs URL under the active docs root, for example `/docs/...` or `/foo/bar/...`; an app-relative URL can include a query string and fragment such as `/docs/guides/api?tab=api#intro`. AppSurface Docs resolves only the route path, then preserves the valid query and fragment on the canonical URL.
- `keywords` are distinct search terms, up to 20 values of 80 characters each.
- `order` is an optional non-negative integer. Ordered entries render first, then unordered entries keep author order.

When `target` resolves, the whole editorial row is one real anchor to the generated API section. When `target` is valid but stale, the row renders as unlinked text with `Target unavailable`, AppSurface Docs logs a warning, and harvest health includes `DocHarvestDiagnosticCodes.NamespaceEntryPointTargetUnresolved`. A stale entry point does not fail the docs site.

### Decision guidance

Use `NAMESPACE.md` when AppSurface-authored content is specifically about a namespace API surface: concepts, intended usage, lifecycle notes, or cross-type orientation for that namespace. When `NAMESPACE.md.yml` includes `namespace: Dotted.Namespace`, that explicit target wins; without it, AppSurface Docs infers only from exactly one colocated `.csproj` and an exact generated namespace page match. If inference fails or multiple project files are colocated, the `NAMESPACE.md` source is hidden from public routes and harvest health reports a warning so the author can add explicit metadata.

Docs-owned namespace README paths such as `docs/ForgeTrust.RazorWire/README.md` and `Namespaces/ForgeTrust.RazorWire/README.md` remain supported for compatibility with existing content and portable folder-index README layouts. They are not the internal AppSurface house style for new namespace intros.

Use a package README when the content is about package adoption: installation, package-level configuration, examples, compatibility, and links to broader guides. Package READMEs such as `Web/ForgeTrust.AppSurface.Web/README.md` and `src/ForgeTrust.AppSurface.Web/README.md` do not automatically become namespace intros, even when the folder name matches a namespace. That boundary is intentional so package docs do not disappear into API pages by folder-name coincidence.

### Pitfalls

- Do not move package READMEs under package folders expecting them to merge into namespace pages.
- Do not rely on the final folder name alone. A README path needs a docs-owned prefix before the namespace directory, and `NAMESPACE.md` inference uses only exact matches.
- Do not expect a namespace intro to create a namespace API page. It only merges into a namespace page produced by the C# harvester.
- Do not use entry points as a full symbol resolver. V1 targets generated anchor IDs on the same namespace page.
- Do not rely on `hide_from_search` or `hide_from_public_nav` in a consumed namespace intro to hide the namespace page. Those flags apply to the standalone source node and are dropped during transfer.

## Usage

Reference the package and add the module to your AppSurface web application:

```csharp
await WebApp<AppSurfaceDocsWebModule>.RunAsync(args);
```

## Public Sections

AppSurface Docs now organizes public documentation around a fixed section-first model instead of a flat directory-first landing.

### Built-in sections

- `Start Here`
- `Concepts`
- `How-to Guides`
- `Examples`
- `Packages`
- `API Reference`
- `Releases`
- `Troubleshooting`
- `Internals`

These sections back the current docs home, the sidebar shell, and the dedicated section routes under the current docs surface, for example `{DocsRootPath}/sections/{slug}`.

### `nav_group` normalization and fallback rules

- `nav_group` can explicitly select a built-in public section by canonical label, slug, or alias.
- Invalid explicit `nav_group` values log a warning and fall back to AppSurface Docs-derived section assignment instead of creating ad hoc groups.
- Markdown docs with no explicit `nav_group` are derived into built-in sections using path and filename heuristics:
  - repository-root `README.md` and start-like names such as `quickstart` or `getting-started` fall into `Start Here`
  - `examples/` content falls into `Examples`
  - `releases/` content and root changelogs fall into `Releases`
  - package chooser and AppSurface package-level README paths fall into `Packages`
  - concepts, architecture, explanation, and glossary-style paths fall into `Concepts`
  - troubleshooting, faq, debug, and error-oriented paths fall into `Troubleshooting`
  - internal-oriented paths fall into `Internals`
  - anything else falls into `How-to Guides`
- API reference content continues to use the canonical `API Reference` section.

### API reference sidebar shape

The primary sidebar keeps API Reference collapsed at the package and namespace level. Generated type and member anchors
stay available from the namespace page itself through `On this page`, source links, and search, but they are not emitted
as nested links in the global left rail. Deeper namespaces nest under the nearest namespace page that exists in the
sidebar and use only their leaf label, so `AppSurface.Core` can show child links such as `Defaults` and `Extensions`
instead of repeating `AppSurface.Core.Defaults` and `AppSurface.Core.Extensions`. This keeps large harvested API surfaces
browsable without making readers scan hundreds of symbols before they intentionally open a namespace page.

Configure `AppSurfaceDocs:Sidebar:NamespacePrefixes` when a host wants package names shortened in that rail. For example,
`ForgeTrust.AppSurface.` turns `ForgeTrust.AppSurface.Docs.Services` into a `Web` family heading with
`Docs.Services` as the namespace link label.

### Section routes and landing docs

- The current docs surface exposes section routes such as `{DocsRootPath}/sections/start-here`.
- Only canonical slugs are served directly; label- or alias-shaped section requests redirect to the canonical section route.
- When a section has an authored landing doc, AppSurface Docs redirects the section route to that page.
- Sections with visible pages but no landing doc render a grouped fallback section page instead of a dead end.
- Invalid slugs or sections with no public pages render an unavailable section surface with recovery links back to the current docs home and `Start Here`.

### `section_landing`

Use `section_landing: true` on a page to mark it as the authored entry point for its public section.

```yaml
title: Start Here
nav_group: Start Here
section_landing: true
summary: Start with the strongest evaluator proof path before drilling into implementation detail.
```

Field behavior and pitfalls:

- The page must still belong to a valid built-in public section through explicit or derived `nav_group`.
- If multiple docs in one section set `section_landing: true`, AppSurface Docs keeps the lowest `order` value, then the lowest canonical path, and logs a warning for the others.
- A section landing doc can also author `featured_page_groups`; AppSurface Docs uses those reader-intent groups for section-level “next steps” on the detail page and collapses the first resolved rows into section preview links surfaced on the current docs home.
- `HideFromPublicNav = true` always wins. Hidden pages do not appear in section routes, the sidebar, the docs home, or the public search index even if they declare a section or landing status.
- Default harvesting excludes test-project directories such as `Tests`, `Test`, `*.Tests`, `*.UnitTests`, and `*.IntegrationTests`. The C# harvester also skips `examples` directories so example README walkthroughs can stay public without publishing generated API reference for example application internals.

## Docs Link Authoring

AppSurface Docs rewrites links inside harvested Markdown so authors can use source-friendly paths while readers stay on public docs-surface routes such as `{DocsRootPath}/start-here/appsurface-evaluator` with Turbo history support.

### Authoring contract

- Link to another harvested doc with its source path, such as `./guide.md`, `../CHANGELOG.md`, or `/releases/unreleased.md`.
- Link to an already public docs route only when the target is a harvested doc, such as `/docs/releases/unreleased`, `/docs/next/releases/unreleased`, or a custom-root equivalent like `/foo/bar/releases/unreleased`.
- Use ordinary site URLs, such as `/privacy.html` or `../status.html`, for non-doc pages. AppSurface Docs leaves those links untouched.
- Use browser-facing URLs for metadata fields that render plain anchors without content rewriting, such as `trust.migration.href`.
  `trust.migration.href` accepts relative URLs, root-relative URLs, fragment links, and absolute `http` or `https` URLs.
  Blank values are treated as absent. Nonblank executable schemes such as `javascript:` or `data:`, protocol-relative URLs
  such as `//example.com`, control-character values, and other absolute schemes are rejected before rendering.

### Catalog-backed rewriting

During aggregation, AppSurface Docs builds a route identity catalog from the harvested documentation nodes. Link rewriting consults that catalog before converting any source or public-looking link into the active docs surface.

This means a link is rewritten only when the target exists in the harvested docs set. A missing `./guide.md`, an ambiguous docs route like `/docs/missing`, or a normal site page like `../privacy.html` remains authored as-is instead of being guessed into a broken docs route.

### Pitfalls

- Do not rely on file extensions alone. A `.md`, `.cs`, or `.html` suffix does not make a link an AppSurface Docs target unless the target was harvested.
- If a doc link is not rewritten, first confirm the target file is included by the active harvester and not excluded by directory policy.
- Public docs-surface links are safe for exported docs, but source-relative Markdown links are usually easier to keep portable in GitHub and editor previews.
- Details pages emit a canonical link for the clean public route. In CDN export mode, RazorWire rewrites app-relative canonical links to the emitted static artifact URL, such as `/docs/guides/intro.html`, so exported pages and HTML redirect alias artifacts agree on the same static canonical destination. Netlify `_redirects` rules still use the live alias and canonical routes because provider redirects run before static artifact lookup.
- Set `AppSurfaceDocs:Routing:PublicOrigin` before export when the crawl happens on loopback but the artifact will publish under a public origin. Otherwise canonical links stay app-relative instead of naming the production host.

## Landing Curation

AppSurface Docs can turn the root docs landing into a curated reader-intent surface by reading `featured_page_groups` from the repository-root `README.md` metadata.

### Authoring contract

`featured_page_groups` is parsed as part of `DocMetadata`, so the metadata contract stays page-agnostic. AppSurface Docs uses those groups in two places:

- the root `README.md` metadata drives grouped proof-path rows on the current docs home
- any authored section landing doc can drive grouped section-level next-step rows and the section preview links shown on the current docs home

Authors can now supply that metadata in either of two places:

- Inline Markdown front matter at the top of the `.md` file
- A paired sidecar YAML file such as `README.md.yml` or `README.md.yaml`

Inline front matter remains the default authoring path for ordinary docs pages. Paired sidecars are the recommended escape hatch for portability-sensitive files such as `README.md`, where raw front matter renders poorly on GitHub and other plain Markdown surfaces.

```yaml
# README.md.yml
title: AppSurface
summary: Follow the proof paths that explain what this framework is for and how it composes.
featured_page_groups:
  - intent: understand
    label: Understand the model
    summary: Start here when you need the mental model before choosing an implementation path.
    order: 10
    pages:
      - question: How does composition work?
        path: guides/composition.md
        supporting_copy: Start with the composition guide before drilling into APIs.
        order: 10
  - label: See it working
    order: 20
    pages:
      - question: Show me an end-to-end example
        path: examples/hello-world/README.md
        order: 10
```

### Field behavior

- `intent` is the stable group identity. If omitted, AppSurface Docs derives one from `label`.
- `label` is the reader-facing group heading. If omitted, AppSurface Docs title-cases `intent`.
- `summary` explains when a reader should choose the group.
- `order` is optional on groups and pages. Lower values sort first, and ties preserve authored order.
- `pages` must contain the featured destinations for the group. Empty page lists are skipped.
- `question` is the reader-facing label shown on a row. If omitted, AppSurface Docs falls back to the destination page title.
- `path` accepts either the source path or canonical docs path for the destination page, including an exact `#fragment` suffix when the card should land on a specific section. AppSurface Docs normalizes forward-slash and backslash separators during resolution while preserving fragment identifiers, and the same resolver used by page details handles the configured live docs root.
- `supporting_copy` is optional landing-only text. If omitted, AppSurface Docs falls back to the destination page summary.

Author three to five groups for a broad landing page, and one to three pages per group. Prefer plain reader intents such as `understand`, `choose-package`, `see-it-working`, `release-risk`, and `api-reference`. Use custom intents when your product has domain-specific decisions that those defaults do not capture.

Preview locally from the repository root with the standalone docs host:

```bash
dotnet run --project Web/ForgeTrust.AppSurface.Docs.Standalone -- --urls http://localhost:5189
```

Or use the AppSurface CLI shape, which keeps AppSurface Docs workflows under the `appsurface` command family:

```bash
dotnet run --project Cli/ForgeTrust.AppSurface.Cli -- docs --repo .
```

The CLI prints the docs home after the preview host is listening and attempts to open that page in the system browser. The AppSurface CLI defaults the host environment to `Development`, so when no endpoint is configured it uses AppSurface Web's deterministic per-workspace localhost URL while suppressing routine ASP.NET Core lifecycle output. The standalone host remains the reusable runtime seam; `appsurface docs` is the public CLI entry point for the same preview workflow rather than a separate legacy docs tool.

### Fallback and visibility rules

- If the root `README.md` is missing, the landing stays on the neutral docs index.
- If `featured_page_groups` is missing, the landing uses the neutral docs index unless the Start Here public section can provide the built-in proof-path fallback.
- If `featured_page_groups: []` is authored inline, the explicit empty list is authoritative and suppresses sidecar fallback.
- If both `README.md.yml` and `README.md.yaml` exist for the same Markdown file, AppSurface Docs logs a warning and ignores both sidecars until the conflict is removed.
- If both sidecar metadata and inline front matter define the same field, inline front matter wins and the sidecar acts as fallback metadata only.
- Invalid sidecar YAML logs a warning and falls back to the inline/default metadata path instead of breaking the page harvest.
- Oversized sidecars emit `appsurfacedocs.markdown.metadata_file_too_large`, are ignored before YAML parsing, and do not block the Markdown body from publishing. Sidecars use `AppSurfaceDocs:Harvest:Markdown:MaxMetadataFileSizeBytes`; inline front matter stays part of the Markdown body and uses `AppSurfaceDocs:Harvest:Markdown:MaxFileSizeBytes`.
- If a featured path is missing, hidden from public navigation, or duplicated, AppSurface Docs skips it and logs a warning.
- If all featured entries are skipped, AppSurface Docs logs one final warning and falls back instead of rendering broken rows.
- The old flat `featured_pages` field is ignored and logs a migration warning. If both fields are present, `featured_page_groups` wins.

Diagnostics include the source file, field path when available, problem, cause, and fix. Common warnings are stale `featured_pages`, missing group identity, missing or null `pages`, flat-looking group entries, blank `path`, missing destination, hidden destination, duplicate destination, invalid YAML, sidecar extension conflicts, and all groups skipped after resolution.

### Pitfalls

- Do not create both `.yml` and `.yaml` sidecars for the same Markdown file. AppSurface Docs treats that as an authoring error and ignores both.
- Do not use a sidecar as a second secret metadata system. It supports the same `DocMetadata` schema as inline front matter, and it is best reserved for files whose Markdown needs to stay portable on other surfaces.
- Do not put long prose into sidecars to bypass the Markdown body limit. Sidecars are capped separately because they are metadata, not document body content.
- Do not put `path` or `question` directly under a group. Page fields belong under `pages`.
- Prefer source-relative paths for authored curation when the docs may be exported or mounted under more than one route. Canonical docs-surface paths are accepted for parity with browser links, but source paths stay easier to review and move with the file.
- README portability matters most at the repository and package level. In this repo, authored `README.md` files should stay free of inline front matter so GitHub renders them cleanly.

## Metadata-Driven Wayfinding

AppSurface Docs can render two kinds of page-local wayfinding on details pages without scraping rendered HTML after the fact:

- `On this page` links come from the harvested `DocNode.Outline` contract.
- `Previous` and `Next` proof-path links come from explicit metadata, not folder inference.

### Page-local outline behavior

`On this page` is local navigation for the current detail page. It intentionally does not mirror the left sidebar, which remains global documentation navigation. This keeps the two maps separate: the sidebar answers "where am I in the docs product?" while the outline answers "where am I on this page?"

The built-in Markdown harvester creates the display outline from rendered H2-H3 headings, then applies a repeated-heading policy before exposing `DocNode.Outline` to details views and search heading metadata. The page body HTML is not rewritten by this policy. Suppressed H3 headings keep their rendered IDs, so direct hash links and full-body search recall still work.

By default, Markdown pages include H2-H3 outline entries unless repeated H3 titles would dominate the reader-facing outline. Troubleshooting pages use the lower automatic threshold because they commonly repeat mechanic headings such as "Symptom" and "Cause" under each problem section. A page is treated as troubleshooting when it authors `page_type: troubleshooting` or when path-derived public-section metadata places it in `Troubleshooting`.

Authors can override the automatic behavior with nested outline metadata:

```yaml
outline:
  max_heading_level: 3
  repeated_heading_policy: include
```

`outline.max_heading_level` accepts `2` or `3` and wins over `outline.repeated_heading_policy` when both are present. `outline.repeated_heading_policy` accepts:

- `auto`: use the repeated-heading heuristic
- `include`: keep H2-H3 entries even when repeated H3 headings dominate
- `h2_only`: expose only H2 entries

Invalid child values are ignored field by field and produce metadata diagnostics such as `invalid-outline-max-heading-level` or `invalid-outline-repeated-heading-policy`. A malformed `outline` value such as `outline: true` or `outline: []` is ignored as `invalid-outline-metadata`; when inline front matter is malformed this way, paired sidecar outline metadata can still act as fallback because the invalid outline object normalizes away.

When `DocDetailsViewModel.HasOutline` is true, AppSurface Docs renders one semantic outline nav:

- wide desktop (`>=1280px`): a sticky right rail beside the article
- narrower viewports: a closed-by-default `On this page` toggle above the article
- all viewports: the same outline list, never separate desktop and mobile TOCs

The outline renders RazorWire page-navigation attributes so shared RazorWire runtime owns generic same-page navigation behavior:

- marking the current section with `aria-current="location"` and `data-rw-page-nav-active="true"`
- initializing active state from the current URL hash
- filtering modified, external, download, and missing-target links so normal browser behavior remains intact
- updating the URL hash and scrolling the target for same-page clicks
- keeping the active outline link visible inside the visible overflowing vertical outline surface
- rebinding after RazorWire/Turbo frame navigation replaces `rw:island id="doc-content"`

The docs-owned outline client keeps only the AppSurface Docs chrome around that behavior:

- rolling compact previous/current/next context when the active link changes
- keeping the active outline link visible only for non-RazorWire fallback outlines
- placing the outline above the article on compact viewports and beside it on wide desktop
- containing scroll inside the expanded compact outline so touch or wheel input over `On this page` does not move the article behind it
- syncing the compact outline's docs-specific expanded state after an outline link is chosen
- adding copy-link actions and manual-copy fallbacks for page sections
- skipping missing heading targets for docs-specific context while leaving their normal hash links intact

If JavaScript is unavailable, the server-rendered outline remains a normal list of hash links. If `IntersectionObserver` is unavailable, AppSurface Docs keeps static and hash-based behavior rather than adding a scroll polling fallback.

### Main-pane scroll restoration

The shared docs layout restores `#main-content` after a `turbo:frame-load` for
`doc-content`: it reveals and scrolls to the current hash target, or resets to the
top when there is no target. It repeats the correction after two animation frames
and at 80 ms and 240 ms to account for frame rendering and disclosure layout.
Each load has its own internal restoration generation, so callbacks queued by an
older load cannot move a newer frame.

Reader input inside the main pane cancels queued corrections: `wheel`,
`touchstart`, `pointerdown`, and the scrolling keys Arrow Up/Down, Page Up/Down,
Home, End, and Space. This lets the reader take control while rendering finishes.
Programmatic `scroll` events do not cancel restoration because the correction
itself emits them. Keep this distinction when changing the layout; otherwise
late corrections can pull the reader away from a section or stop working after
their first attempt. The [wayfinding browser tests](../ForgeTrust.RazorWire.IntegrationTests/AppSurfaceDocsWayfindingPlaywrightTests.cs)
exercise normal restoration and corrections queued before reader input.

### Sequence contract

Use `sequence_key` together with `order` when a set of pages should behave like one proof path:

```yaml
sequence_key: razorwire-proof
order: 20
related_pages:
  - Web/ForgeTrust.RazorWire/README.md
  - Web/ForgeTrust.RazorWire/Docs/antiforgery.md
```

- `sequence_key` opts a page into a specific sequence. Pages do not join a sequence just because they share a folder.
- `order` determines the relative previous/next position inside that sequence.
- `related_pages` stays independent from sequencing and can point to source paths, canonical docs paths, or exact page titles.
- AppSurface Docs publishes authored sequence metadata to the current-surface search index for custom clients and integrations. The live source surface emits that payload at `{DocsRootPath}/search-index.json` (for example, `/docs/search-index.json` by default when versioning is off, `/docs/next/search-index.json` by default when versioning is on, or `/foo/bar/search-index.json` for a custom unversioned route root); exported exact-version trees carry their own `search-index.json` payload at the tree root. The `sequence_key` front-matter value becomes `sequenceKey`, `order` stays `order`, and `related_pages` stays separate as `relatedPages`; for example: `{ "sequenceKey": "razorwire-proof", "order": 20, "relatedPages": ["Web/ForgeTrust.RazorWire/README.md"] }`.

### Resolution rules

- Previous/next links render only when the current page has both `sequence_key` and `order`.
- AppSurface Docs only sequences navigable pages. Fragment-only anchor stubs and pages hidden from public navigation do not appear in proof-path navigation.
- Related pages are deduplicated against the current page and any resolved previous/next neighbors.

### Pitfalls

- Do not rely on filename prefixes or folder adjacency for proof-path behavior in this slice. Use explicit `sequence_key` values instead.
- Do not expect `related_pages` to imply ordering. Related links stay unordered beyond the authored list order.

### Recommended next reads

Recommended next reads combine the page author's resolved links with a small, snapshot-computed set of metadata-backed suggestions. The details view, search index, static export, and exact-version archive project this same authored-first result; no request-time ranking or client-side replacement list is created. The consumer path is in the [three-page authoring walkthrough](./use-appsurface-docs.md#build-a-three-page-next-read-example).

#### Author controls and defaults

`related_pages` remains explicit curation. Resolved links retain author order and are never capped. `DocDetailsViewModel.RelatedPages` and the raw search-index `relatedPages` field keep their existing authored-only meaning. Use `DocDetailsViewModel.RecommendedPages` and the additive `recommendedPages` JSON member for the combined result.

`auto_related_pages` is a nullable boolean with a default of enabled. Metadata precedence applies before the default: a non-null value on the primary source wins, including `false`; otherwise the sidecar/fallback value applies. `related_pages: []` clears only the authored list and does not turn off automatic suggestions. Turning suggestions off on one source page does not remove that page from other pages' target sets.

To show only authored links—or no links—put both keys in the page's front matter or sidecar:

```yaml
related_pages: []
auto_related_pages: false
```

An authored destination still has to resolve to a linkable public route and cannot be hidden from public navigation. It may be hidden from search, so its complete recommendation row can exist even when its page is absent from `documents[]`.

#### Automatic eligibility and ranking

Automatic selection uses only the final canonical pages in one Docs product snapshot. A source must be readable, linkable, public, and have neither `hide_from_public_nav` nor `hide_from_search`; internal/contributor sources and generated per-symbol fragments receive authored wayfinding only. A target must be a canonical route winner with readable content, both hide flags off, and a public `guide`, `example`, or `troubleshooting` role, or be the resolved landing page for its public section. Internal/contributor pages, symbol fragments, redirect aliases, and route-collision losers are not targets. Derived component and audience values are not evidence.

An ordinary target qualifies when it shares an exact normalized authored `component`, or at least two distinct informative values from the union of authored `aliases` and `keywords`. A term is common when it occurs on at least five eligible public targets **and** on strictly more than 25% of that set (`frequency >= 5` and `frequency * 4 > eligibleTargetCount`); common terms do not count toward the two-term threshold. The resolved landing page for the source's public section is a separate orientation exception and may qualify without those signals. Audience, section, nav group, sequence, and page type alone do not make an ordinary page relevant.

For component, audience, alias, and keyword comparisons, values are trimmed, internal whitespace is collapsed, and matching is ordinal case-insensitive. Sequence keys are trimmed and compared ordinal-ignore-case; internal whitespace is not collapsed. Punctuation is preserved; there is no tokenization, stemming, or synonym expansion. Components and audiences marked as derived are ignored. Common-term frequencies use the eligible target set before source-specific exclusions, so the threshold does not change with the current source page.

Among qualified task pages, the target-role preference is:

| Source role | Target priority, highest first |
| --- | --- |
| Section landing or introductory/default page | Guide → Example → Troubleshooting |
| Guide or How-to | Example → Troubleshooting → Guide |
| Example | Troubleshooting → Guide → Example |
| Troubleshooting | Guide → Example → Troubleshooting |
| API reference | Example → Guide → Troubleshooting |

A resolved section landing uses the orientation priority after ordinary task pages. Automatic candidates exclude the source, owners of its previous/next pages, and owners already present in authored links. If source and target share an explicit sequence key and both have an order, only a strictly later target is eligible; missing order or different keys do not establish sequence direction.

Candidates are ordered by target-role priority, exact shared component, number of shared informative topics (capped at three), forward sequence, exact shared audience, same resolved section, then sequence order when both candidates are in the source's same ordered sequence. Final ties use display title ordinal-ignore-case, canonical identity ordinal-ignore-case, and canonical identity ordinal. Harvest order and current culture do not affect the result. At most three automatic rows follow the complete authored prefix; fewer qualifying rows remain fewer, and no authored rows are truncated.

Construction reuses build-local candidate and owner-exclusion buffers between sources and creates one shared canonical link map for sequence neighbors and recommendation facts. Authored destinations are projected separately; their title fallback lookup is built once on demand, preserving route-first resolution and the existing order/title/path winner. Only detached recommendation rows and response projections leave the snapshot. These buffers and the title lookup belong to one build; they are neither shared across concurrent generations nor retained for request-time ranking. The candidate union and full ordering still run for every eligible source, so large shared components can require many evaluations even though only three automatic rows are returned.

#### Public API and explanation contract

`DocPageRecommendationViewModel` exposes a resolved `Page` (`DocPageLinkViewModel`), `Source` (`DocRecommendationSource.Authored = 0` or `.Automatic = 1`), `PrimaryReasonCode`, ordered `ReasonCodes`, and the default `ReasonText`. `DocDetailsViewModel.RecommendedPages` is the combined result; `RelatedPages` remains authored-only. The built-in view uses the combined list and preserves legacy authored-only custom models when the combined list is empty. Empty is valid and the built-in “Read next” section is omitted.

The generated search-index row is complete and ordered. It contains `targetId` (canonical identity), `path` (surface-projected URL), `title`, nullable `summary`, nullable `pageTypeLabel` and `pageTypeVariant`, string `source` (`authored` or `automatic`), `primaryReasonCode`, `reasonCodes`, and `reasonText`. Consumers render from each row directly; they must not look up the target in `documents[]`. `relatedPages` continues to carry raw authored references. New indexes emit `recommendedPages: []` when there are no rows.

Primary reason codes are `authored`, `try-example`, `troubleshoot`, `deepen-guide`, and `section-overview`. The primary describes the reading action. Supporting codes are emitted only when evidence exists, in this fixed order: `shared-component`, `shared-topics`, `shared-sequence`, `same-audience`, `same-section`. Authored rows have only `authored`. The default captions come from one mapper and use the shared-component evidence exactly:

| Primary code | Caption when `shared-component` is present | Caption otherwise |
| --- | --- | --- |
| `authored` | Selected by the author | Selected by the author |
| `section-overview` | Explore this section | Explore this section |
| `try-example` | Try an example for this component | Try an example for this topic |
| `troubleshoot` | Troubleshoot this component | Troubleshoot this topic |
| `deepen-guide` | Go deeper on this component | Go deeper on this topic |
| Unknown future code | Read this page next | Read this page next |

The component wording is truthful only when `reasonCodes` contains `shared-component`; otherwise ordinary automatic targets qualified through informative topics and use the topic wording. Section landings use section wording. Custom views may use the provided `ReasonText` unchanged or localize from the primary and supporting codes while preserving that rule. Unknown valid source or reason values keep a generic link and caption instead of dropping a row.

#### Render a compatible read-next link

The package's Razor view uses an internal mount-aware helper. A host-owned MVC view can use the public `Url.Content` helper with `~` plus the app-relative `Page.Href`, as below, to add the request `PathBase` once. This model's href excludes `PathBase`; a JSON client's surface-projected `path` is already ready to use and must not receive another prefix. Give each title a unique ID and label the link with that title alone; put the explanatory caption outside the link. This keeps the title as the accessible link name while allowing the caption to be localized from `PrimaryReasonCode` and `ReasonCodes` when the default `ReasonText` is not appropriate.

This example assumes a model produced by `DocAggregator`, which populates `RecommendedPages`. Custom model producers that still populate only `RelatedPages` should preserve the [authored-only fallback](#public-api-and-explanation-contract) when the combined list is empty; an empty `RecommendedPages` list alone does not mean the authored list is empty.

```razor
@model ForgeTrust.AppSurface.Docs.Models.DocDetailsViewModel
@{
    var rowIndex = 0;
}
<ul>
    @foreach (var row in Model.RecommendedPages)
    {
        var titleId = $"read-next-title-{rowIndex++}";
        var href = Url.Content("~" + row.Page.Href);
        <li>
            <a href="@href" aria-labelledby="@titleId">
                <span id="@titleId">@row.Page.Title</span>
            </a>
            <span class="read-next-reason">@row.ReasonText</span>
        </li>
    }
</ul>
```

#### Consumer JSON snapshot example

The following excerpt matches the public result shape: the authored “Hidden” target is not in the search document list, yet its row is self-contained; the two automatic rows share an explicit component, so their captions use the corresponding component wording.

```json
{
  "relatedPages": ["hidden.md", "Missing", "source.md"],
  "recommendedPages": [
    {
      "targetId": "hidden",
      "path": "/docs/hidden",
      "title": "Hidden",
      "summary": "Author exception",
      "pageTypeLabel": "API Reference",
      "pageTypeVariant": "api-reference",
      "source": "authored",
      "primaryReasonCode": "authored",
      "reasonCodes": ["authored"],
      "reasonText": "Selected by the author"
    },
    {
      "targetId": "example",
      "path": "/docs/example",
      "title": "Example",
      "summary": null,
      "pageTypeLabel": "Example",
      "pageTypeVariant": "example",
      "source": "automatic",
      "primaryReasonCode": "try-example",
      "reasonCodes": ["try-example", "shared-component"],
      "reasonText": "Try an example for this component"
    },
    {
      "targetId": "trouble",
      "path": "/docs/trouble",
      "title": "Trouble",
      "summary": null,
      "pageTypeLabel": "Troubleshooting",
      "pageTypeVariant": "troubleshooting",
      "source": "automatic",
      "primaryReasonCode": "troubleshoot",
      "reasonCodes": ["troubleshoot", "shared-component"],
      "reasonText": "Troubleshoot this component"
    }
  ]
}
```

#### Older and future payloads

Old indexes may omit `recommendedPages`; compatible clients treat the missing member as an empty list and do not synthesize results. An empty array is valid. Archive readers accept future source/reason values and optional presentation fields; preserve the link and use a generic caption for an unknown reason. Keep `targetId` as identity and `path` as the clickable URL. The live controller prefixes both document paths and nested recommendation `path` values for `PathBase`; static export and archive mounts validate and rebase nested paths within the same selected tree.

##### An older index without recommendations

An older row with no member means there are no precomputed next reads:

```json
{"documents":[{"path":"/docs/guide.html","title":"Guide"}]}
```

##### A future recommendation row

A future archive row can retain unfamiliar presentation values; as long as its path is safe and resolves within the exact tree, a custom reader can keep it as a link and show the generic caption:

```json
{
  "targetId": "next",
  "path": "/docs/next.html",
  "title": "Next page",
  "source": "future-source",
  "primaryReasonCode": "future-action",
  "reasonCodes": ["future-action", "future-evidence"],
  "reasonText": "Read this page next"
}
```

#### Diagnostics, recovery, and release compatibility

For a published tree, every present `recommendedPages` value must be an array and each row must be an object with a nonblank safe string `path` and `title`. Those are the only recommendation-row fields whose types are required by archive/export validation. Other row properties are optional opaque metadata: preserve them for forward-compatible consumers, which should tolerate unfamiliar values. Each nested path must resolve to an ordinary HTML file inside that exact release tree. The archive does not search `documents[]` for the target.

Strict static export reports recommendation URL failures as `RWEXPORT011`. Trace that diagnostic's row path to the source metadata and confirm that the target is present in the same exported tree.

| Problem | Likely cause | Fix |
| --- | --- | --- |
| Recommendation data has a non-array list, a non-object row, or a missing/blank/non-string `path` or `title` | A generated or edited `search-index.json` does not meet the archive's required row shape | Correct the source/exporter input and export the tree again. |
| Recommendation path is unsafe or has no ordinary HTML target in the selected tree | A row contains a deployment URL, traversal, operational route, or a target omitted from this export | Use the canonical route for a page included in this same tree, then re-export. |
| A release becomes unavailable after row validation | The archive is validated as a self-contained, exact-version artifact | Regenerate that same release's tree, update its trusted manifest digest, and run [`appsurface docs verify-archive`](../../Cli/ForgeTrust.AppSurface.Cli/README.md#appsurface-docs-verify-archive). Do not fall back to live pages. |

The public availability message points to this [published-version contract](#published-version-catalog); structured details identify the problem, cause, fix, and reference without exposing absolute filesystem paths. This ships through the existing `ForgeTrust.AppSurface.Docs` package and CLI release lanes; it adds no package, endpoint, service, or tuning option. Static exports are snapshots and must be regenerated with `appsurface docs export` after upgrading. Exact archives remain immutable: existing trees keep their captured rows until an intentional re-export and manifest-digest update. Keep the published-tree rewrite limit and current payload intact: do not trim recommendation rows or silently raise `AppSurfaceDocs:Versioning:MaxRewrittenFileSizeBytes` to make an oversized index pass.

## Metadata-Driven Page Type Display

AppSurface Docs treats `page_type` metadata as structured UI input, not just as opaque search metadata. The built-in landing cards, detail pages, and search results all normalize the same metadata through `DocMetadataPresentation.ResolvePageTypeBadge()`.

### Built-in normalization

- Known values such as `guide`, `example`, `api-reference`, `internals`, `how-to`, `start-here`, `troubleshooting`, `glossary`, `faq`, and `release` render with stable labels and intentional badge variants.
- Release aliases `release-note` and `release-notes` render as the canonical `Release` badge with the normalized `release` value and variant.
- Unknown values still render safely: AppSurface Docs normalizes whitespace, underscores, and dashes, then falls back to a neutral title-cased badge.
- Missing or blank `page_type` values render no badge at all instead of leaving empty chrome behind.

### Search payload contract

The current-surface `search-index.json` payload continues to emit the raw `pageType` metadata value and now also includes:

- `pageTypeLabel` for the normalized display label used by the built-in search UI
- `pageTypeVariant` for the built-in badge variant suffix used by CSS classes such as `docs-page-badge--guide`
- `publicSection` for the normalized built-in section slug when the page is publicly visible
- `publicSectionLabel` for the reader-facing section label
- `isSectionLanding` for authored section landing entry points
- `entryPoints` for namespace-intro entry-point labels, summaries, targets, hrefs, and keywords when an intro source is consumed into a generated namespace page
- `language` and `languageLabel` for generated API documentation language facets and result chrome
- `apiLifecycle`, `apiLifecycleLabel`, `isDeprecated`, and `isGeneratedApiSymbol` for validated built-in generated API symbol fragments only
These fields let custom search clients stay visually aligned with the landing and detail experiences without re-implementing the mapping table.

`summaryPresentation` is an optional display-only array for clients that want to render Markdown-like summary emphasis without exposing raw Markdown markers. The legacy `summary` string remains unchanged and remains the summary search field; clients that do not recognize `summaryPresentation` can ignore it. When present, each node is one of `text`, `strong`, `emphasis`, or `code`: `text` and `code` nodes carry only `kind` and `text`, while `strong` and `emphasis` nodes carry only `kind` and `children`. The array root is not a node. Nodes are limited to depth 8, 128 total nodes, and 1,024 Unicode scalars across all leaves. The projection never carries HTML, attributes, URLs, image sources, or link destinations; links and images contribute only their reader-facing text. Custom clients should validate the whole optional tree atomically and fall back to `summary` (then `snippet`) if it is missing or invalid.

```json
"summaryPresentation": [
  { "kind": "text", "text": "Register " },
  { "kind": "code", "text": "AddAppSurfaceDocs" },
  { "kind": "text", "text": " with " },
  { "kind": "strong", "children": [{ "kind": "text", "text": "one host call" }] }
]
```

Search runtime note: the bundled `minisearch.min.js` asset is generated from the pinned upstream MiniSearch browser bundle, not a CDN or hand-maintained compatibility shim. The built-in search client indexes `title`, `aliases`, `keywords`, `summary`, `headings`, `bodyText`, namespace `entryPoints`, and generated API `languageSearchText` and `apiLifecycleSearchText` as first-class MiniSearch fields with field-specific boosts. `summaryPresentation` is stored only for result rendering and must never become a MiniSearch field or ranking input. Package maintainers changing the search runtime should update the pinned package, rebuild the generated asset, verify the third-party notice, and run the asset verification scripts before shipping.

### Reader-intent search relevance

The built-in search experience keeps MiniSearch as the candidate matcher, then applies a deterministic reader-intent ranking layer in the authored browser asset. This keeps search static-friendly while making common documentation tasks rank ahead of incidental body-text hits.

Ranking uses hydrated search-index documents, not only MiniSearch stored fields. The ranker can read `title`, `path`, `sourcePath`, `canonicalSlug`, `aliases`, `keywords`, namespace `entryPoints`, `pageType`, `navGroup`, `publicSection`, `audience`, `status`, and `order` after the client normalizes the payload.

Precedence is intentionally explicit:

1. exact title, path, source path, canonical slug, alias, keyword, breadcrumb, or related-page matches
2. lifecycle-term matches on generated JavaScript API fragments
3. explicit filter intent, such as API/reference or internal/contributor filters
4. exact internal or contributor intent
5. alias, keyword, or namespace entry-point matches
6. broad task boosts for guides, start-here pages, how-to/tutorial pages, examples, FAQs, and troubleshooting pages
7. internal/contributor demotion for broad non-internal queries
8. original MiniSearch rank, then authored order/path tie-breaks

The relevance layer exposes pure test seams: `rankSearchResults(...)` returns ranked documents, and `explainSearchResultRanking(...)` returns local ranking details such as original MiniSearch rank/score, matched fields, metadata classifications, boosts, demotions, filter overrides, and final rank. These helpers are for tests and maintainer debugging; the production UI does not render match reasons, and product-intelligence events must continue to avoid raw query payloads.

Metadata governance matters because ranking is metadata-aware. Put page-specific aliases and keywords on the owning page or sidecar. Put namespace-specific entry terms in `entry_points`. Add shared synonym behavior only when a reviewed relevance fixture proves that page-local metadata is the wrong ownership boundary. Do not use `redirect_aliases` for search relevance; those are browser URL migrations.

When authored metadata uses `release-note` or `release-notes`, AppSurface Docs keeps the raw `pageType` metadata value in the payload but emits `pageTypeLabel = "Release"` and `pageTypeVariant = "release"` so built-in and custom clients can present release pages consistently.

## Custom Harvester Outline Contract

The built-in Markdown and C# harvesters now populate `DocNode.Outline` directly during harvest. Custom `IDocHarvester` implementations should do the same when they want:

- `On this page` links on details views
- heading metadata in the current-surface `search-index.json`
- stable behavior without re-parsing rendered HTML later

Each outline entry should provide the rendered fragment `Id`, the reader-facing `Title`, and the normalized heading `Level`. For visual parity with the built-in wayfinding UI, custom `IDocHarvester` implementations should populate `DocNode.Outline` only with entries that have a non-empty rendered fragment `Id` and non-empty `Title`; headings or generated sections missing either value are skipped by the built-ins. The Markdown harvester extracts source-ordered H2-H3 headings, with titles normalized from inline heading text and IDs taken from the rendered heading fragment, then applies the Markdown outline policy described above before assigning `DocNode.Outline`. The C# harvester emits level 2 entries for documented types and enums, and level 3 entries for method groups and properties. Matching those defaults keeps custom outlines aligned with the built-in `On this page` rail, active-section behavior, and search heading metadata.

Public visibility note:

- `HideFromSearch = true` removes a page from the search payload directly.
- `HideFromPublicNav = true` also removes the page from the search payload because the public shell treats hidden pages as fully non-public.
- Default path exclusions run before metadata is assigned. Test-project README files and C# source under test-project directories are not harvested, and C# source under `examples` is skipped so generated API-reference pages for example apps do not enter navigation, search, or direct docs routing.

## Trust Metadata For Release Notes And Policy Pages

AppSurface Docs can also render a top-of-page trust bar from nested `trust` metadata. AppSurface uses this for its own release notes, upgrade policy, and changelog pages so the product doubles as a working example for consumers.

```yaml
trust:
  status: Unreleased
  summary: This page is provisional until the next tag is cut.
  freshness: Updated as changes land on main.
  change_scope: Repository-wide.
  migration:
    label: Read the upgrade policy
    href: /docs/releases/upgrade-policy
  archive: Tagged release notes will keep the final narrative once the version ships.
  sources:
    - CHANGELOG.md
    - releases/unreleased.md
```

### Field behavior

- `status` is the compact top-level state, such as `Unreleased` or `Pre-1.0 policy`.
- `summary` is the short trust statement shown beside the status.
- `freshness` explains how current the page is and how stable readers should assume it is.
- `change_scope` calls out which surfaces the note covers.
- `migration` is an optional label plus browser-facing `href` to the adoption guidance. Blank hrefs are absent; unsafe
  nonblank hrefs are omitted and reported as `DocHarvestDiagnosticCodes.MetadataUnsafeTrustMigrationHref`.
- `archive` explains where the durable tagged record or long-term home lives.
- `sources` is an optional list of provenance notes or upstream artifacts.

### Merge behavior

- Inline front matter and sidecar YAML both use the same nested `trust` schema.
- Inline metadata wins over sidecar metadata field by field.
- An unsafe inline `migration.href` is treated as absent, not as a tombstone, so a safe sidecar `migration.href` can still
  render while the inline source reports a diagnostic.
- Explicit empty lists such as `sources: []` are authoritative and suppress fallback lists.

### Pitfalls

- Use a browser-facing `href` for `migration`, not a source path, because the trust bar renders a plain link without path rewriting.
- Do not use `javascript:`, `data:`, `mailto:`, protocol-relative, or other non-http absolute schemes for `migration.href`;
  AppSurface Docs drops those hrefs and keeps harvesting the page so the warning appears in logs and harvest health.
- Keep private maintainer-only runbooks outside harvested docs. Hidden pages are removed from nav and search, but they are still public if linked directly.
- Do not turn the trust bar into marketing chrome. It should answer status, safety, and provenance questions quickly.

## Dependency security boundary

AppSurface Docs uses the patched HTML parser for the [duplicate attribute denial of service](https://github.com/AngleSharp/AngleSharp/security/advisories/GHSA-h5fx-ppwm-hhh5)
and [mutation XSS](https://github.com/AngleSharp/AngleSharp/security/advisories/GHSA-cgp3-27rh-pcp2) advisories.
The sanitizer update also covers [CSS class filtering](https://github.com/mganss/HtmlSanitizer/security/advisories/GHSA-8crh-89q9-8jfm)
and [style element processing](https://github.com/mganss/HtmlSanitizer/security/advisories/GHSA-c6vv-7gh5-8942).
The [Docs allowlist](https://github.com/forge-trust/AppSurface/blob/main/Web/ForgeTrust.AppSurface.Docs/Services/AppSurfaceDocsHtmlSanitizer.cs) leaves both of those features disabled.

[HtmlSanitizer 11.0.113](https://github.com/mganss/HtmlSanitizer/releases/tag/v11.0.113)
also fixes CSS filtering and includes the [nested CSS URL fix](https://github.com/mganss/HtmlSanitizer/security/advisories/GHSA-hghf-74v8-gm74).
Docs continues to strip inline `style` attributes and `<style>` elements. Keep presentation in the host stylesheet.

The [central package catalog](../../Directory.Packages.props) pins all three dependencies together.
Existing applications can keep their registration and configuration unchanged.

- `AngleSharp` `[1.11.4]`
- `HtmlSanitizer` `[11.0.113]`
- `AngleSharp.Css` `[1.6.2]`

Upgrade `HtmlSanitizer`, `AngleSharp`, and `AngleSharp.Css` together. The brackets prevent NuGet from silently selecting a different dependency graph. The [package artifact verification workflow](../../packages/README.md#maintainer-notes) requires every Docs dependency container in a stable package to contain all three exact identities once, rejecting missing, duplicate, versionless, prerelease, or ranged entries. It also restores the freshly packed Docs artifact in an independent locked consumer and records its mapped source configuration, lock file, assets graph, and SHA-512 evidence. [Issue #682](https://github.com/forge-trust/AppSurface/issues/682) established the stable graph verification policy.

If an adopter's central package policy conflicts with any of these versions, do not use `VersionOverride`, remove the equality brackets, or widen only one dependency. Align the application's entire trio to the exact graph above. A locally successful restore with a loosened range is not supported compatibility evidence. Maintainers proving the packed graph must follow the [#682 package-proof sequence](../../packages/README.md#issue-682-package-proof).

`IAppSurfaceDocsHtmlSanitizer` protects rendered package-documentation fragments before AppSurface Docs includes them in its UI. It is not a general untrusted-user-content sanitizer, a whole-document security boundary, or a substitute for a host Content Security Policy. Applications accepting general UGC must define and verify their own sanitization policy, and hosts remain responsible for CSP and the rest of their response-hardening policy. Do not widen the Docs allowlist merely to make unrelated application HTML render.

## Related Projects

- [ForgeTrust.AppSurface.Docs.Standalone](../ForgeTrust.AppSurface.Docs.Standalone/README.md) for the exportable host used in docs export and smoke testing
- [Back to Web List](../README.md)
- [Back to Root](../../README.md)

## Notes

- This package is the reusable documentation surface; `ForgeTrust.AppSurface.Docs.Standalone` is the thin executable wrapper used for local hosting and export scenarios.
- The bundled AppSurface Docs UI includes its generated stylesheet and docs runtime files as static web assets and assembly-embedded fallback resources. The layout resolves the correct stylesheet path automatically from the host's root module shape for standalone/root-module hosts versus embedded application-part consumers, and it renders AppSurface Docs-owned CSS and JavaScript URLs with content-derived `v` query strings. Those version keys are computed from the embedded package assets so route-local aliases such as `/docs/search.css` and `/docs/search-client.js` are cache-busted even when ASP.NET Core cannot resolve them as direct static-web-asset paths. Keep new AppSurface Docs-owned chrome assets on the `AppSurfaceDocsAssetVersioner` path; plain `asp-append-version` is not enough for endpoint aliases or legacy redirects.
- Consumers do not need to call `services.AddTailwind()` unless they also want Tailwind build/watch integration for their own host application's CSS.
- It depends on the Tailwind package family for AppSurface Docs package build-time styling generation and on the caching package for docs aggregation performance.

Archived guide stylesheets at nested export paths are served only when the exact ordinary CSS member is covered by the verified release manifest and still matches its recorded bytes. This preserves root-export layout without broadening archived script execution; the concept runtime remains authorized by its exact packaged hash and SRI. See the [exact-version tree contract](#exact-version-tree-contract).

On narrow archived guide pages, the switch stylesheet keeps the existing sidebar navigation in document flow and hides its inactive script-dependent open/close controls. This keeps the guide readable while the exact-runtime CSP continues to block the archived inline navigation handler. Navigation links remain ordinary links.
