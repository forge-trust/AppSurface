# RazorWire Playwright Integration Tests

This project contains browser-level integration tests for the RazorWire MVC sample application in `examples/razorwire-mvc`.
It also includes an AppSurface Docs browser regression test that runs against `Web/ForgeTrust.AppSurface.Docs.Standalone`.

## What it validates

- The sample app boots successfully.
- RazorWire stream connection is established.
- A message published from one browser session is received in another session via SSE.
- Reactivity message history persists when navigating away and back, and after full-page reload.
- Antiforgery behavior:
  - valid form submissions are accepted,
  - submissions without antiforgery token are rejected with `400`,
  - `RegisterTwoUsers_FromSingleSession_WithoutRefresh_AntiforgeryAllowsBothPosts` verifies antiforgery accepts both registration POSTs from a single session without refreshing the token.
- Increment counter behavior:
  - single-session increment updates instance/session/client-count values without refresh,
  - multi-session flow keeps session score independent while instance score is global,
  - session score persists while navigating across Home, Navigation, and Reactivity pages.
- RazorWire README contract:
  - the documented repo-root quickstart command points at the supported sample project,
  - local README links and heading anchors resolve,
  - source-backed snippets document the Markdown generator command that keeps README code fences in sync,
  - `ReadmeQuickstart_ReactivityCounter_UpdatesScoresWithoutRefresh` exercises the README quickstart's `/Reactivity` counter path in a browser.
- AppSurface Docs search behavior:
  - sidebar search works from `/docs`,
  - navigating to `/docs/search` via Turbo keeps both advanced search and sidebar search functional.

## SWR response completion

The [stream-ordering browser cases](RazorWireMvcPlaywrightTests.cs) exercise the
[SWR rendering contract](../ForgeTrust.RazorWire/Docs/swr-stream-ordering.md) with one or eight writers,
holding the stale response before delivery or at its selected frame render. Each case starts an unmarked
reload first to reproduce a background refresh racing the test. Playwright intercepts only the distinct
stale and fresh query URLs so the background request cannot take the stale response's place.
The route marks the controlled responses with `X-RazorWire-Test-Response` and adds `data-swr-test-response` only to
the stale incoming frame. The render pause matches that frame marker. The browser observer wraps the
pinned Turbo response receivers and records completion after the original receiver returns, including
an intentional stale discard; receiver exceptions remain observable failures.

These markers exist only in the test context. The fresh control must remove
the local sentinel and retain every streamed user. Do not use a shared `reload().then(...)` flag as a
response-completion signal: pinned Turbo has one visit resolver per frame, so an overlapping earlier
response can fulfill a later visit's promise before that later response renders. Keep both response
completion and the DOM assertions, with the existing deadlines.

## Functional runtime readiness

The packaged runtime initialization, functional form-interactions, and concurrent user-list revalidation tests in
[`RazorWireMvcPlaywrightTests`](./RazorWireMvcPlaywrightTests.cs), along with the functional dialog form tests in
[`RazorWireDialogPlaywrightTests`](./RazorWireDialogPlaywrightTests.cs), use
`RazorWireMvcPlaywrightFixture.CreateFunctionalRuntimeContextAsync`. The factory creates a caller-owned context and
installs a local empty CSS response for the sample's Google Fonts stylesheet before navigation. It accepts optional
`BrowserNewContextOptions`, including the no-JavaScript dialog test's disabled-JavaScript setting. Functional
nested-collection tests configure their independently owned contexts with
`RazorWireMvcPlaywrightFixture.ConfigureFunctionalFormContextAsync`. The sample uses its system-font fallback.

The MVC and nested-collection tests verify conditional fields, nested collection form data, focus, validation redisplay,
and preservation of concurrent stream updates. The dialog tests verify no-JavaScript fallback and inline-to-stream form
behavior. Use the [visual-baseline suites](#release-page-visual-baselines) when verifying appearance.

The [sample layout](../../examples/razorwire-mvc/Views/Shared/_Layout.cshtml) requests this decorative stylesheet
before parser-blocking runtime scripts. A stalled font response can therefore prevent parsing and runtime initialization,
even when every local asset has loaded. The context intercepts only `https://fonts.googleapis.com/**`;
application scripts, styles, requests, and the form-readiness and validation assertions still run normally.
The [dialog form tests](./RazorWireDialogPlaywrightTests.cs) for no-JavaScript fallback and inline-to-stream submission
use the same local stylesheet response. The no-JavaScript test checks the HTTP response, destination URL, and rendered
form or message after each POST. The inline-to-stream test starts waiting for the fallback URL before submitting, waits
for `DOMContentLoaded`, then exercises the inline form and the streamed dialog independently.
Keep this interception scoped to functional tests. The nested-collection responsive and no-JavaScript tests keep their ordinary contexts.
The functional navigation helper keeps its default 30-second `load` deadline and 15-second runtime-readiness wait.
Regression cases hold an upstream decorative-font request to verify local fallback and hold a required application script
to verify that navigation still fails at its original deadline. Held requests are released before context disposal.

## AppSurface Docs standalone fixture

The AppSurface Docs Playwright fixture hosts `ForgeTrust.AppSurface.Docs.Standalone` in-process through `AppSurfaceDocsStandaloneHost.CreateBuilder`.
It still binds Kestrel to a real loopback HTTP listener, but it does not shell out to `dotnet run` and does not depend on previously built standalone `bin` output.

The fixture passes the same runtime settings that the standalone smoke path needs:

- `AppSurfaceDocs:Mode=Source`
- `AppSurfaceDocs:Source:RepositoryRoot=<repo root>`
- contributor source/edit URL templates for the current repository
- `AppSurfaceDocs:Contributor:LastUpdatedMode=Git`
- development environment settings without mutating process-wide environment variables

The in-process standalone and consumer builders use the [test host defaults](../../tests/ForgeTrust.AppSurface.Testing/README.md#resolve-automatic-reload-before-creating-a-test-host)
before building. The static version-switch server uses the same defaults when creating its eager web builder.
Default JSON files are unwatched unless the host or test invocation explicitly enables reload. The standalone
fixture accepts additional arguments after its defaults, so a test can pass
`--hostBuilder:reloadConfigOnChange=true` or `--hostBuilder:reloadConfigOnChange=false` for that host.
Each host keeps its own choice. Explicit providers and manual reload remain available.

When adding AppSurface Docs browser coverage, use the shared fixture or `AppSurfaceDocsInProcessHost`. Avoid starting the standalone app as a child process from tests; that can rebuild unrelated projects during fixture startup and can hide stale output bugs during focused local test runs.

The [redirect fixture](AppSurfaceDocsSourceRouteRedirectTests.cs) harvests the three real pages
whose canonical paths it checks. The [consumer layout fixture](AppSurfaceDocsConsumerLayoutPlaywrightTests.cs)
passes the evaluator page to `StartConsumerAsync` for search and navigation. Add any new destination
to that fixture's include list. The [theme host](AppSurfaceDocsInProcessHost.cs) uses the MVC example
on Linux and Windows. macOS visual comparisons need the full sidebar and index. The default
standalone host keeps the full source selection on every platform.

### Contributor timestamp rendering

The contributor-strip rendering regression uses [`AppSurfaceDocsContributorTimestampFixture`](AppSurfaceDocsContributorTimestampFixture.cs), a private source corpus served by the real Docs host. It supplies the documented [`contributor.last_updated_override`](../ForgeTrust.AppSurface.Docs/README.md#page-level-overrides) so the test always exercises a real server-rendered timestamp and the packaged browser formatter. The shared source-backed fixture continues to use Git freshness for its other tests. [Git freshness is optional and bounded](../ForgeTrust.AppSurface.Docs/README.md#contributor-provenance); do not require any particular page's timestamp from a large repository harvest or increase its production budget to satisfy a rendering test.

[`AppSurfaceDocsTimestampReadiness.WaitAsync`](AppSurfaceDocsTimestampReadiness.cs) retains the rendering regression's nonempty, non-UTC text predicate and 60-second default. When that wait fails, it preserves the original timeout as the inner exception and adds only bounded timestamp/attribute/runtime booleans and a capped element count. A missing timestamp, invalid datetime or absent formatter remains a failure. Snapshot collection has a separate five-second cap; if it cannot complete, the original failure still surfaces with `State: unavailable`. The allowance must be a positive integer; zero is rejected because Playwright would otherwise disable its timeout. Synthetic negative probes use a short readiness allowance only to verify the diagnostic branches. The helper does not retry or initialize the formatter.

### Release-page visual baselines

The macOS Chromium screenshot tests compare the light and Graphite presets with PNGs in
[`VisualBaselines`](./VisualBaselines). For the release screenshot, both presets serve the
[fixed release note](./TestData/AppSurfaceDocsReleaseBaseline/unreleased.md) on a separate loopback
Docs host. The fixture keeps the release metadata, trust bar, and heading outline stable when
[release preparation](../../releases/release-authoring-checklist.md) archives entries and rolls
the live release note forward. The other screenshot routes use the repository-backed host.
The [landing-page tests](./AppSurfaceDocsLandingPlaywrightTests.cs) still navigate to the
[live unreleased page](../../releases/unreleased.md) and verify its title and trust bar.
Inspect the mismatch's `.actual.png` before deciding whether the image needs updating.

After reviewing intentional changes, refresh both families on macOS:

```bash
APPSURFACE_UPDATE_VISUAL_BASELINES=1 dotnet test \
  Web/ForgeTrust.RazorWire.IntegrationTests/ForgeTrust.RazorWire.IntegrationTests.csproj \
  --configuration Release \
  --filter "FullyQualifiedName~FixedAppSurfaceLightPreset_ShouldMatchCommittedMacVisualBaselines|FullyQualifiedName~GraphiteDocs_ShouldMatchCommittedDesktopVisualBaselines"
```

The updater captures every route in those two tests. Keep only reviewed image changes and discard captures that differ
solely by incidental rasterization noise. Run the same command again **without** `APPSURFACE_UPDATE_VISUAL_BASELINES`
to verify the committed comparisons. Setting the variable during verification would accept new images instead of
checking them. Do not widen the pixel tolerance or skip a screenshot to accommodate release-content drift.

### Docs outline layout evidence triage

Failure triage flow:

`failure message -> outline-layout.json -> viewport.png -> trace.zip`

- Artifact name: `docs-outline-layout-evidence`
- The artifact should not exist on green runs.
- Each failure writes one directory: `<evidence root>/docs-outline-layout/<yyyyMMddTHHmmssfffZ>-initial-<guid>/`. The three files are inside that directory, not directly under the evidence root.
- Download artifacts for a failed run:

  ```bash
  gh run download <run-id> -n docs-outline-layout-evidence
  ```

- Reproduce locally with absolute evidence output path:

  ```bash
  APP_SURFACE_TEST_ARTIFACTS_DIR=/absolute/path \
    dotnet test Web/ForgeTrust.RazorWire.IntegrationTests/ForgeTrust.RazorWire.IntegrationTests.csproj \
    --filter FullyQualifiedName~ThemeCriticalCss_ShouldRenderBeforeExternalStylesAndKeepTheOutlineResponsive
  ```

- `APP_SURFACE_TEST_ARTIFACTS_DIR` must be absolute. A relative or whitespace value records an `evidence-directory` capture failure in the assertion message and writes no artifacts. Leave it unset to use the system temporary directory.
- Repository retention policy governs CI artifact retention; local temp evidence stays on disk until manually removed after triage.

## Run

```bash
dotnet test Web/ForgeTrust.RazorWire.IntegrationTests/ForgeTrust.RazorWire.IntegrationTests.csproj
```

The fixture installs Playwright Chromium automatically on first run.

### Run specific subsets

```bash
dotnet test Web/ForgeTrust.RazorWire.IntegrationTests/ForgeTrust.RazorWire.IntegrationTests.csproj --filter "FullyQualifiedName~IncrementCounter"
```

```bash
dotnet test Web/ForgeTrust.RazorWire.IntegrationTests/ForgeTrust.RazorWire.IntegrationTests.csproj --filter "Category=Integration"
```
