# Packed typed readiness consumer

The [health server](Program.cs.fixture) runs from the isolated consumer without repository helpers.
It serves a fixed response and disables automatic JSON reload at builder creation when neither
`DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE` nor `ASPNETCORE_HOSTBUILDER__RELOADCONFIGONCHANGE` is set.
An explicit invocation choice reaches the web builder unchanged. This fallback applies only to the health server.

This prepared .NET 10 Aspire AppHost project restores the locally packed `ForgeTrust.AppSurface.Aspire.Testing` package with Aspire 13.6.5, builds a public AppHost marker/module/profile, and runs the complete `AppSurfaceAspireTestFixture.StartAsync` call from that package. The profile adds a local executable resource that serves `/healthz`; Aspire's native DCP starts and health-checks that process before the fixture returns the named HTTP endpoint.

Aspire versions before 13.6.5 are affected by [GHSA-f7vh-h5g3-7jrh](https://github.com/advisories/GHSA-f7vh-h5g3-7jrh), so this consumer uses the coordinated patched minimum. No later stable runtime is covered by a separate proof. The fixture remains bound to the Skoolit source snapshot `a589f164ef3346d4ecf8bf39b8a73ec71ea1cb1e`; this README describes the prepared consumer contract, while an actual run is evidenced by the script's transactional completion sentinel below.

The program contains two executable, version-bound startup-call equivalences for the pinned Skoolit source commit `a589f164ef3346d4ecf8bf39b8a73ec71ea1cb1e`:

- [`MonitoringReceiptBrowserGateTests.cs`](https://github.com/forge-trust/skoolit/blob/a589f164ef3346d4ecf8bf39b8a73ec71ea1cb1e/tests/Skoolit.Playwright.Tests/MonitoringReceiptBrowserGateTests.cs) creates `skoolit-web`, selects endpoint `http`, and calls the shared QA probe at `/healthz`.
- [`BillingTierBrowserGateTests.cs`](https://github.com/forge-trust/skoolit/blob/a589f164ef3346d4ecf8bf39b8a73ec71ea1cb1e/tests/Skoolit.Playwright.Tests/BillingTierBrowserGateTests.cs) uses the same resource, endpoint, and probe sequence from its browser fixture.

Both runs retain the source's three-minute caller/startup budget, exact-200 behavior, 30-attempt cap, three-second request timeout, 250 ms retry delay, `UseProxy = false`, and two-second `ConnectTimeout`. The test project is a `.csproj.template`, not a repository project, so package-index and solution discovery do not enroll it. The template sets `AspireUseCliBundle` to `true` and `AspireCliInvocationMode` to `DnxPinned`. The compiled AppHost assembly must carry usable `dcpclipath` metadata from Aspire's AppHost SDK. The [native architecture reader](NativeDcpArchitecture.cs) checks the DCP executable's 64-bit little-endian Mach-O, ELF, or PE header against the current process architecture; it rejects unsupported or truncated headers. Bundle paths need not contain a runtime identifier, so path text cannot establish this property.

The pinned browser gates used this startup sequence before their browser and business assertions:

```csharp
// Before: each gate assembled these startup/readiness operations itself.
await app.StartAsync(cancellationToken);
await app.ResourceNotifications.WaitForResourceHealthyAsync("skoolit-web", cancellationToken);
var endpoint = app.GetEndpoint("skoolit-web", "http");
await QaEndpointProbe.WaitForHealthyAsync(endpoint, cancellationToken);

// After: the fixture returns the named endpoint only after native health and /healthz pass.
await using var fixture = await AppSurfaceAspireTestFixture.StartAsync(
    token => AppSurfaceAspireTestingBuilder.CreateAsync<ConsumerAppHost, ConsumerModule, ConsumerProfile>(token),
    new AspireHttpReadinessTarget("skoolit-web", "http", "/healthz"),
    new AppSurfaceAspireStartupOptions { StartupTimeout = TimeSpan.FromMinutes(3), Http = pinnedHttpOptions },
    cancellationToken);
var endpoint = fixture.Endpoint;
```

Each call injects an immutable `GateScenario` through `CreateConfiguredAsync` and verifies it in the profile constructor/composition path, without changing process-wide environment variables. The existing [native-only example](../../examples/aspire-apphost.Tests/TypedProfileIntegrationTests.cs) compiles alongside the composed fixture example and remains the choice when resource health alone is enough.

The equivalence is native Aspire startup/readiness only. Browser execution, authentication, test data, and billing or monitoring assertions remain downstream responsibilities. The executable resource serves its local `/healthz` path so the packed consumer can exercise the fixture without relying on a remote service.

Aspire allocates the executable's HTTP target port and injects it through `PORT`. The health server binds only to `127.0.0.1` at that port; it does not require port 8080 to be available or listen on external network interfaces.

Prerequisites are a clean committed repository checkout, the .NET 10 SDK, network access to NuGet.org for Aspire dependencies, and an OS-supported Aspire 13.6.5 AppHost/DCP runtime. The earlier recorded 13.4.4 result is historical and does not prove this baseline. This fixture graph contains an executable resource and does not require a container image. The repository script retains the generated feed and restore/build/run logs under `.gstack/tmp/issue-867-readiness-consumers`; use its `packageVersion`, `sourceCommit`, `sourceTree`, and `feed` values for the exact local install:

```sh
dotnet add package ForgeTrust.AppSurface.Aspire.Testing \
  --version "$PACKAGE_VERSION" \
  --source "$PACKAGE_FEED"
```

For the standalone prepared project, copy this directory's `Consumer.csproj.template` to `Consumer.csproj`, replace `{{PACKAGE_VERSION}}` with the reported exact version, copy `Program.cs.fixture` to `Program.cs` and retain `NativeDcpArchitecture.cs`, and use a NuGet config with the reported local feed plus NuGet.org. Run the full proof with:

```sh
scripts/verify-evidence-readiness-consumers.sh
```

The script exports the captured commit with `git archive` and takes every package producer and consumer fixture from that immutable export. It refuses a dirty checkout with exit code 2; commit intended changes before running. A failure reports retained `logs`, `consumerRoot` and `producerRoot` paths. The script's final line includes `sourceSnapshot=git-archive` and is transactional: `EVIDENCE_READINESS_CONSUMERS_COMPLETE status=PASS ...` appears only after both packed consumers restore, build, and run. The typed run emits two `READINESS_GATE_EQUIVALENCE` lines and then a `READINESS_TYPED_CONSUMER_OK` line containing the actual package version, repository commit, clean source-tree state, and gate inputs. Both outputs say `timing=unmeasured`.

Run both neutral and typed packed consumers from the repository root with:

```sh
scripts/verify-evidence-readiness-consumers.sh
```

The script also packs Evidence.Contracts and Evidence.Aspire from a separately restored adapter closure. The typed consumer verifies each first-party nuspec's package version and repository commit, compares each restored first-party package's raw SHA-512 with the fresh local-feed archive and isolated-cache hash, confirms the packed restore graph has no project assets, checks the expected Aspire package versions, and checks the generated native DCP metadata before running both fixture calls. It inspects Evidence.Aspire's nuspec to require exactly [Coverage](../../Coverage/ForgeTrust.AppSurface.Coverage/README.md), Evidence.Contracts and Evidence.Readiness as first-party dependencies, the supported Aspire.Hosting range, and no Aspire.Hosting.Testing dependency. Existing third-party dependencies promoted by central transitive pinning remain permitted; the typed consumer does not reference that adapter. These are executable source-bound equivalence examples; they do not prove Skoolit adoption and do not reproduce browser, authentication, billing, or business assertions. The local executable is a real Aspire-managed process resource, while its HTTP server is local to the consumer proof. Timing remains `unmeasured`.
