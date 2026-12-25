# Test configuration reload baseline for #998

On December 19, 2026, the unchanged [516199df implementation](https://github.com/forge-trust/AppSurface/tree/516199df4a1b56cb06c99246e4535859f49ffe6a) produced **100 native registrations for 100 ordinary hosts**. All 400 default JSON sources had reload enabled. The same workload with an explicit off setting loaded the marker in all 100 hosts, disabled all 400 sources and produced **0 registrations**.

These measurements cover [T1 of the engineering plan](./issue-998-test-configuration-reload.md#implementation-tasks). Both measurement columns use the original code with polling disabled. The explicit-off column tests the effect of setting `DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE=false` explicitly. It cannot prove a new default, host precedence or [issue completion](https://github.com/forge-trust/AppSurface/issues/998).

| Workload | Default registrations | Explicit off | What was exercised |
| --- | ---: | ---: | --- |
| Ordinary | 100 | 0 | 100 sequential create, build and dispose cycles in each process |
| Docs | 1,140 | 547 | 3,801 tests passed and two manual diagnostics skipped |
| Web | 243 | 0 | 739 tests passed |
| RazorWire | 44 | 0 | 553 tests passed |
| Portable package consumer | 4 | 0 | Two configured receipt graphs |
| Package stage probe | 4 | 0 | Plain and configured builders, activation and graph for each |

Ten-host positive controls at the start and end each recorded 10 registrations and 40 enabled sources. The ten-host negative control recorded zero and 40 disabled sources. Every ordinary iteration loaded the marker. The two public Aspire builders each showed four JSON sources during activation and four during graph creation. All 16 sources across the two calls had reload enabled by default and disabled in the off diagnostic.

**What remains unknown.** The counts above identify client processes. A message contains no provider identity. In the [nonparallel 385-host Docs lifecycle test](../../Web/ForgeTrust.AppSurface.Docs.Tests/AppSurfaceDocs920ClosureTests.cs#L51), the initial and repeat default windows each contained 770 registrations and the off window contained 385. No other passing case overlapped those TRX intervals. The repeated host cycle is worth examining further. Keep the residual events unattributed to a particular provider. This observation cannot identify the historic burst's PID or explain the daemon's 39 GB footprint.

### Why Docs still registered file watchers

[RazorWire enables Razor runtime compilation in Development](../../Web/ForgeTrust.RazorWire/RazorWireWebModule.cs#L34). The lifecycle test [requires those file providers](../../Web/ForgeTrust.AppSurface.Docs.Tests/AppSurfaceDocs920ClosureTests.cs#L245) and requests a [Razor view](../../Web/ForgeTrust.AppSurface.Docs.Tests/AppSurfaceDocs920ClosureTests.cs#L259). Its view watches are independent of the JSON reload setting.

A separate diagnostic on the same Mac built three Development web hosts per process with the repository as content root. Polling and JSON reload were off. Each host had four disabled JSON sources. After `AddControllersWithViews`, the treatment applied the [RazorWire MVC callback](../../Web/ForgeTrust.RazorWire/RazorWireWebModule.cs#L37). Both processes called `IViewCompilerProvider.GetCompiler().CompileAsync` for [the fixture view](../../Web/ForgeTrust.AppSurface.Docs.Tests/TestData/AppSurfaceDocs920Closure/compiled-razor.cshtml). Neither called `Watch` directly.

| Probe | PID | Resolved view | Expiration tokens per host | Native registrations |
| --- | ---: | --- | ---: | ---: |
| Runtime compilation enabled | 14374 | Yes | 6 | 3 |
| Runtime compilation omitted | 14270 | No precompiled item | 0 | 0 |

A repeat applied the same RazorWire callback on both sides and varied only the module's environment argument. The host stayed in Development. The module's Development branch produced three events (PID 35051) and its Production branch produced zero (PID 34993), with the same view and token results as above.

One registration per host is consistent with the 385 observed in the lifecycle window. The control could not resolve the fixture, so removing runtime compilation would change what this test exercises. Preserve it. The other 162 Docs registrations fall outside that window and their causes remain open. This probe does not attribute individual suite events or count toward a release comparison.

The [completed comparison](./issue-998-reload-comparison.md) records three fresh matched pairs per suite, the 100-host control and the package-only delta. The [decision rule](./issue-998-test-configuration-reload.md#verification-and-delivery) keeps valid losses, replaces invalid pairs in full and requires a lower median for each suite.

## Measurement record

The two-second idle window at 06:21:31.288–06:21:33.294 UTC saw no matching events. Other rows show the first and last observed times on December 19, 2026, to milliseconds. Testhost parents are the VSTest processes. Parent IDs for directly launched DLLs are their observers. The last three columns are excluded from the target totals. The observer did not retain unrelated process identities.

| Run | Cases | Target PID / parent | Observed UTC | Target | Other in tree | Unconfirmed | Outside sampled tree |
| --- | ---: | --- | --- | ---: | ---: | ---: | ---: |
| `positive` | 10 | 34771 / 34645 | 06:21:43.209–06:21:43.958 | 10 | 0 | 0 | 0 |
| `negative` | 10 | 35567 / 35490 | 06:21:53.445–06:21:53.816 | 0 | 0 | 0 | 0 |
| `ordinary` | 100 | 36229 / 36152 | 06:22:03.835–06:22:09.900 | 100 | 0 | 0 | 0 |
| `razor-1` | 553 | 37438 / 37229 | 06:22:20.634–06:22:46.865 | 44 | 0 | 0 | 0 |
| `web-1` | 739 | 40499 / 40336 | 06:23:00.279–06:23:15.230 | 243 | 0 | 0 | 5 |
| `docs-1` | 3803 | 44307 / 43407 | 06:23:38.051–06:28:05.071 | 1140 | 1 | 1 | 86 |
| `razor-off` | 553 | 58891 / 58481 | 06:28:22.530–06:28:47.155 | 0 | 0 | 0 | 0 |
| `web-off` | 739 | 63057 / 62239 | 06:29:02.808–06:29:11.083 | 0 | 0 | 0 | 0 |
| `docs-off` | 3803 | 73031 / 69249 | 06:29:40.243–06:36:13.318 | 547 | 0 | 0 | 15 |
| `docs-2` | 3803 | 98816 / 97724 | 06:36:34.208–06:40:56.497 | 1140 | 2 | 0 | 17 |
| `hundred-off` | 100 | 25227 / 25176 | 06:41:18.837–06:41:20.095 | 0 | 0 | 0 | 0 |
| `consumer-1` | 2 | 26427 / 26383 | 06:41:37.084–06:41:37.932 | 4 | 0 | 0 | 1 |
| `consumer-off` | 2 | 28811 / 28189 | 06:41:51.700–06:41:51.831 | 0 | 0 | 0 | 0 |
| `stages-1` | 2 | 35108 / 34566 | 06:42:05.411–06:42:05.912 | 4 | 0 | 0 | 0 |
| `stages-off` | 2 | 36600 / 36508 | 06:42:20.420–06:42:20.710 | 0 | 0 | 0 | 0 |
| `positive-end` | 10 | 37270 / 37192 | 06:42:30.886–06:42:31.714 | 10 | 0 | 0 | 0 |

The first Docs run, `docs-1`, remains flagged. A separate child PID 46006 logged an event 3.365 ms before its first sample. It is unconfirmed. PID 45368 produced one confirmed child event. All 1,140 target messages fell between samples of the actual testhost, PID 44307. The fresh `docs-2` observation uses a strict first-to-last target window and reports uncertain non-target events separately. Neither attempt counts toward the final three pairs.

| Suite | Test assembly | Passed / skipped | SHA-256 of sorted names |
| --- | --- | ---: | --- |
| Docs | `ForgeTrust.AppSurface.Docs.Tests.dll` | 3801 / 2 | `45f01e2d06cde725f4e16fb097799e69b16209148a0b0dcbcf7bfe4282830ca1` |
| Web | `ForgeTrust.AppSurface.Web.Tests.dll` | 739 / 0 | `ae3974b49bc591ef360e6b2772896fdd6ffc913694cfb4c09c0d1185501ee53e` |
| RazorWire | `ForgeTrust.RazorWire.Tests.dll` | 553 / 0 | `b28b30e2411e67fcc8486a1fa3f11ca31d7a47a3c71ccea8561fb499a2855284` |

The selection and outcome counts matched across every invocation of each suite. Across the three suites, 5,093 passed, two manual diagnostics were skipped and none failed per selection. Each Release build completed with zero warnings and errors.

## Reproducing the observation

Use the [frozen checkout](https://github.com/forge-trust/AppSurface/tree/516199df4a1b56cb06c99246e4535859f49ffe6a) on macOS 26.7.3 arm64. The selected [SDK](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/global.json) was 10.0.405 and both .NET 10 shared frameworks were 10.0.16. Preserve the actual resolved versions when repeating. Build once outside the trace. Run one project per process, sequentially, with the project's normal test parallelism and an empty results directory for each launch. Run all tests without a filter or evidence reuse. Do not set either [manual Docs diagnostic selector](../../Web/ForgeTrust.AppSurface.Docs.Tests/AppSurfaceDocs920ClosureTests.cs#L41).

```sh
# From the repository root. Use a new output directory and the same N for build and test.
N=ForgeTrust.AppSurface.Docs.Tests
P="Web/$N/$N.csproj"
dotnet build "$P" -c Release
out=$(mktemp -d)
env -u ASPNETCORE_HOSTBUILDER__RELOADCONFIGONCHANGE -u DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE \
  DOTNET_USE_POLLING_FILE_WATCHER=0 \
  dotnet test "$P" -c Release --no-build --no-restore \
  --logger 'trx;LogFileName=tests.trx' --results-directory "$out" \
  --collect 'XPlat Code Coverage' -- RunConfiguration.MaxCpuCount=1 \
  DataCollectionRunSettings.DataCollectors.DataCollector.Configuration.Format=cobertura
```

Use the three assembly names in the table without `.dll`. For the off diagnostic, add `DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE=false` after the removals. Normalize case and doubled underscores when removing inherited aliases. The positive control uses `true`. Scope variables to each child. Keep polling disabled across all measured launches. The ordinary fixture records its polling setting. None of the three suite source trees sets the polling key. The [Aspire test initializer](../../Aspire/ForgeTrust.AppSurface.Aspire.Tests/AssemblyInfo.cs#L12) and [forced-polling package test](../../Aspire/ForgeTrust.AppSurface.Aspire.Testing.Tests/PackedPackageConsumerTests.cs#L584) are outside these windows.

For the ordinary control, build a standalone `net10.0` Web SDK project named `Ordinary` in Release. Put `{ "ControlMarker": "loaded" }` in its working directory's `appsettings.json` and run `dotnet bin/Release/net10.0/Ordinary.dll`. Each iteration calls `WebApplication.CreateBuilder` with the current directory as content root and Production as environment, counts the [default JSON sources](https://github.com/dotnet/runtime/blob/v10.0.16/src/libraries/Microsoft.Extensions.Hosting/src/HostingHostBuilderExtensions.cs) by `ReloadOnChange`, builds, asserts the marker and disposes before the next iteration. No listener starts. Check `appsettings.json`, `appsettings.Production.json`, `Ordinary.settings.json` and `Ordinary.settings.Production.json`. Count sources separately from log messages.

### Attribution and validation

Start the following stream one second before each process, drain through one second after exit, then stop it. A successful idle trace alone cannot prove visibility.

```sh
/usr/bin/log stream --style ndjson --level debug \
  --predicate 'process == "fseventsd" AND eventMessage BEGINSWITH "fsevent_add_client:"'
```

1. Timestamp the launch and exit in UTC. For each suite, follow the launch PID through VSTest to a single testhost. Sample `ps -axo pid=,ppid=,comm=` with a 120 ms delay between iterations. Identify `testhost.dll`, `vstest.console.dll` and `datacollector.dll` with `pgrep -P` scoped to each parent. Confirm the assembly from every TRX test definition and the single-project command. The standalone controls use the directly launched process.
2. Only count the numeric client PID from an exact `fsevent_add_client: no bundle id available for pid N` message. Exclude other clients and any timestamp outside the target's observed window. Keep the raw target event times and a separate count of other events. A sampling gap can hide short children. Treat an ambiguous target, trace errors, unknown message forms or a silent positive control as inconclusive.
3. Require successful exits and compare sorted UTF-8 TRX `UnitTestResult.testName` values including duplicates, each terminated by LF. Verify individual outcomes. Docs lists two `NotExecuted` results even though the aggregate `notExecuted` attribute is zero. Require the exact two opt-in names [here](../../Web/ForgeTrust.AppSurface.Docs.Tests/AppSurfaceDocs920ClosureTests.cs#L98) and [here](../../Web/ForgeTrust.AppSurface.Docs.Tests/AppSurfaceDocs920ClosureTests.cs#L147). Neither runs in this selection.
4. Require a single collector report under a UUID directory, a nonempty Cobertura document with covered lines, and byte identity for every TRX attachment copy. The first recorder flagged the three default suites because it counted the mirror as a second report. Rechecking each original against its attachment, the TRX and the workload output resolved that warning without changing the raw records.

## Isolated packages

The [portable consumer fixture](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/Aspire/ForgeTrust.AppSurface.Aspire.Testing.Tests/Fixtures/PortableConsumer/Program.cs.fixture#L29) ran both receipt scenarios. Its three `CreateAsync` call forms are compile checks. A second, minimal `Stages.dll` consumed the same 94 package libraries and executed both `CreateAsync` and `CreateConfiguredAsync` with empty profiles. Neither test started resources. For each call, record JSON sources in the test module's `ConfigureAppConfiguration` callback during activation and then read `graph.Configuration.Sources` after creation. Assert that both include `appsettings.json`. Reading providers by concrete type misses the [configured path's ownership wrappers](../../Aspire/ForgeTrust.AppSurface.Aspire/AspireProfileActivationHostBuilder.cs#L200).

Use the [package producer and consumer recipe](../../Aspire/ForgeTrust.AppSurface.Aspire.Testing.Tests/PackedPackageConsumerTests.cs#L298) in a new temporary root. Build Debug into isolated artifacts with the actual repository commit. Pack Core, Console, Deployment, Evidence.Readiness, Aspire and Aspire.Testing into a private feed under one unique version. Restore the [consumer project template](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/Aspire/ForgeTrust.AppSurface.Aspire.Testing.Tests/Fixtures/PortableConsumer/Consumer.csproj.template) without project references into its own cache. Use Aspire 13.6.5, Hosting and DependencyInjection 10.0.14 and an isolated SDK selection of 10.0.405. Verify package source, hashes, version and commit. The measured version was `0.0.0-issue998.baseline.s516199df4a1b.r20261219062952`. The Aspire.Testing nupkg SHA-256 was `1ce33d9921aeaec9f852351d17884660c843c48687defecca641aede896c15d8`.

Run the built DLLs directly from their own project directories under the same trace, first with the reload key absent and then with the off diagnostic. Use the private `NUGET_PACKAGES` and `NUGET_HTTP_CACHE_PATH` for the consumer, `ASPIRE_DCP_PATH=dummy`, `ASPIRE_DASHBOARD_PATH=dummy`, `DOTNET_CLI_USE_MSBUILD_SERVER=0`, `MSBUILDDISABLENODEREUSE=1` and `UseSharedCompilation=false` in these processes. Keep the existing two-minute child limit. The commands are `dotnet bin/Debug/net10.0/Consumer.dll` and `dotnet bin/Debug/net10.0/Stages.dll`, using the absolute DLL path in the recorder.

The preparatory `dotnet run` smoke check timed out at 120 seconds. A sandboxed stage probe stalled and was stopped. A direct probe with native watcher access exposed the provider-wrapper mistake. The corrected source probe and direct portable DLL passed before tracing. These checks are separate from measured runs. The installed CLI, explicit opt-in, production isolation and candidate package checks are recorded in [T5–T7](./issue-998-test-configuration-reload.md#implementation-tasks).

## Frozen host inventory

Run this from the root of the baseline checkout. Each location links to its original revision so subsequent edits cannot move the reference.

```sh
git grep -nE '(WebApplication\.CreateBuilder|Host\.CreateApplicationBuilder|Host\.CreateDefaultBuilder|\.CreateHostBuilder)\(' \
  516199df -- ':(icase,glob)**/*.tests/**/*.cs'
```

The scan returns **192 distinct lines in 42 files across 20 test projects**. There are 107 eager `WebApplication.CreateBuilder` calls, 19 deferred `Host.CreateDefaultBuilder` calls, 66 startup `.CreateHostBuilder` calls and no direct `Host.CreateApplicationBuilder` match. Classifications describe the required change at this revision. A helper may run hundreds of times, as in the [385-host Docs test](../../Web/ForgeTrust.AppSurface.Docs.Tests/AppSurfaceDocs920ClosureTests.cs#L38).

| Suite | Disable by default | Already off | Unaffected | Intentional default reload | Total |
| --- | ---: | ---: | ---: | ---: | ---: |
| Docs | 76 | 0 | 0 | 0 | 76 |
| Web | 56 | 0 | 0 | 0 | 56 |
| RazorWire | 5 | 0 | 1 | 0 | 6 |
| Remaining projects | 44 | 2 | 8 | 0 | 54 |
| Total | 181 | 2 | 9 | 0 | 192 |

For eager calls, supply the fallback before creating the builder. For generic and startup calls, insert it at lowest priority before building. Preserve explicit host arguments and run opt-ins. An unaffected builder never reaches default JSON construction. No row requires the automatic defaults for a live-edit test. Keep explicitly added sources and independent change-token tests intact. At Aspire line 665 the [composition path](../../Aspire/ForgeTrust.AppSurface.Aspire.Tests/AspireProfileActivationHostBuilderTests.cs#L639) retains defaults. The [token test](../../Aspire/ForgeTrust.AppSurface.Aspire.Tests/AspireProfileActivationHostBuilderTests.cs#L434) clears the app sources, supplies its own probe and changes the token directly. Only the automatic JSON sources need the fallback.

| Fixture at 516199df | Lines | Disposition |
| --- | --- | --- |
| [AspireProfileActivationHostBuilderTests.cs](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/Aspire/ForgeTrust.AppSurface.Aspire.Tests/AspireProfileActivationHostBuilderTests.cs#L665) | 665 | Disable before startup host build |
| [AppSurfaceDevAuthEndpointTests.cs](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/Auth/ForgeTrust.AppSurface.Auth.AspNetCore.DevAuth.Tests/AppSurfaceDevAuthEndpointTests.cs#L1130) | 1130, 1148, 1166, 1217 | Disable at web creation |
| [ProgramEntryPointTests.cs](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/Cli/ForgeTrust.AppSurface.Cli.Tests/ProgramEntryPointTests.cs#L3462) | 3462 | Unaffected. Module hook receives a builder only |
| [AppSurfaceConfigModuleTests.cs](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/Config/ForgeTrust.AppSurface.Config.Tests/AppSurfaceConfigModuleTests.cs#L144) | 144, 210, 244 | Disable before generic host build |
| [ConfigDeclarationRegistryTests.cs](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/Config/ForgeTrust.AppSurface.Config.Tests/ConfigDeclarationRegistryTests.cs#L290) | 290, 315 | Disable before generic host build |
| [ConfigResourceContractTests.cs](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/Config/ForgeTrust.AppSurface.Config.Tests/ConfigResourceContractTests.cs#L63) | 63 | Disable before generic host build |
| [ConfigTypeRegistrationTests.cs](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/Config/ForgeTrust.AppSurface.Config.Tests/ConfigTypeRegistrationTests.cs#L374) | 374 | Disable before generic host build |
| [AppSurfaceAutofacModuleTests.cs](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/Dependency/ForgeTrust.AppSurface.Dependency.Autofac.Tests/AppSurfaceAutofacModuleTests.cs#L37) | 37 | Disable before generic host build |
| [AppSurfaceAutofacModuleTests.cs](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/Dependency/ForgeTrust.AppSurface.Dependency.Autofac.Tests/AppSurfaceAutofacModuleTests.cs#L56) | 56 | Disable before startup host build |
| [HostContractTests.cs](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/Durable/ForgeTrust.AppSurface.Durable.Templates/content/durable-worker/tests/AppSurfaceDurableWorker.Tests/HostContractTests.cs#L1608) | 1608 | Already off via explicit host argument |
| [ActivationDocumentationExamplesTests.cs](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/examples/durable-external-activation.tests/ActivationDocumentationExamplesTests.cs#L86) | 86, 102 | Disable at web creation |
| [HttpContractTestSupport.cs](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/examples/durable-external-activation.tests/HttpContractTestSupport.cs#L81) | 81 | Disable at web creation |
| [PostgreSqlActivationFixture.cs](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/examples/durable-external-activation.tests/PostgreSqlActivationFixture.cs#L207) | 207 | Already off via explicit host argument |
| [CanaryLabSettingsTests.cs](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/examples/named-canary-lab.Tests/CanaryLabSettingsTests.cs#L149) | 149 | Disable at web creation |
| [NamedCanaryLabEndpointTests.cs](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/examples/named-canary-lab.Tests/NamedCanaryLabEndpointTests.cs#L259) | 259 | Disable at web creation |
| [ProductReadinessReportTests.cs](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/examples/product-readiness-lab.Tests/ProductReadinessReportTests.cs#L113) | 113 | Disable at web creation |
| [PwaVerifierIdentityEndpointTests.cs](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/examples/web-pwa-install.tests/PwaVerifierIdentityEndpointTests.cs#L82) | 82 | Disable at web creation |
| [AppSurfaceStartupTests.cs](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/ForgeTrust.AppSurface.Core.Tests/AppSurfaceStartupTests.cs#L17) | 17, 36, 56, 73, 86, 99, 112, 125, 140 | Disable before startup host build |
| [AppSurfaceStartupTests.cs](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/ForgeTrust.AppSurface.Core.Tests/AppSurfaceStartupTests.cs#L224) | 224, 242 | Unaffected. Only exercises hooks and the dependency graph |
| [DefaultEnvironmentProviderTests.cs](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/ForgeTrust.AppSurface.Core.Tests/DefaultEnvironmentProviderTests.cs#L63) | 63, 85 | Disable before startup host build |
| [AppSurfaceObservabilityRegistrationTests.cs](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/Observability/ForgeTrust.AppSurface.Observability.Tests/AppSurfaceObservabilityRegistrationTests.cs#L267) | 267, 343 | Disable before generic host build |
| [ReleaseToolTests.cs](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/tools/ForgeTrust.AppSurface.Release.Tests/ReleaseToolTests.cs#L6201) | 6201, 6202 | Unaffected. Before and after hooks only |
| [AppSurfaceDocs920ClosureTests.cs](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/Web/ForgeTrust.AppSurface.Docs.Tests/AppSurfaceDocs920ClosureTests.cs#L363) | 363 | Disable before startup host build |
| [AppSurfaceDocsHarvestFailurePreflightServiceTests.cs](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/Web/ForgeTrust.AppSurface.Docs.Tests/AppSurfaceDocsHarvestFailurePreflightServiceTests.cs#L76) | 76 | Disable at web creation |
| [AppSurfaceDocsHarvestShutdownTests.cs](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/Web/ForgeTrust.AppSurface.Docs.Tests/AppSurfaceDocsHarvestShutdownTests.cs#L41) | 41, 188, 385, 1092 | Disable at web creation |
| [AppSurfaceDocsInstancesTests.cs](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/Web/ForgeTrust.AppSurface.Docs.Tests/AppSurfaceDocsInstancesTests.cs#L1589) | 1589, 1632 | Disable at web creation |
| [AppSurfaceDocsVersionAliasIntegrationTests.cs](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/Web/ForgeTrust.AppSurface.Docs.Tests/AppSurfaceDocsVersionAliasIntegrationTests.cs#L568) | 568 | Disable at web creation |
| [AppSurfaceDocsVersionAliasPublicApiConsumerTests.cs](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/Web/ForgeTrust.AppSurface.Docs.Tests/AppSurfaceDocsVersionAliasPublicApiConsumerTests.cs#L234) | 234 | Disable at web creation |
| [AppSurfaceDocsWebModuleRegressionTests.cs](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/Web/ForgeTrust.AppSurface.Docs.Tests/AppSurfaceDocsWebModuleRegressionTests.cs#L46) | 46, 78, 121, 163, 442, 483, 513, 604, 783, 880, 1445, 2607 | Disable before startup host build |
| [AppSurfaceDocsWebModuleRegressionTests.cs](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/Web/ForgeTrust.AppSurface.Docs.Tests/AppSurfaceDocsWebModuleRegressionTests.cs#L1013) | 1013, 1067, 1185, 1286, 1344, 1523, 1571, 1607, 1698, 1753, 1799, 1853, 1907, 1949, 2005, 2102, 2373, 2408, 2444 | Disable at web creation |
| [AppSurfaceDocsWebModuleTests.cs](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/Web/ForgeTrust.AppSurface.Docs.Tests/AppSurfaceDocsWebModuleTests.cs#L1005) | 1005, 1080, 1106, 1139, 1184, 1229, 1274, 1313, 1348, 1387, 1438, 1493, 1531, 1555, 1578, 1608, 1639, 1669, 1688, 1715, 1744, 1786, 1820, 1859, 1897, 1930, 1948, 1977, 2000, 2047, 2089, 2136, 2308, 2772, 3063 | Disable at web creation |
| [AppSurfaceWebOpenApiModuleTests.cs](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/Web/ForgeTrust.AppSurface.Web.OpenApi.Tests/AppSurfaceWebOpenApiModuleTests.cs#L180) | 180, 320 | Disable before startup host build |
| [AppSurfaceWebOpenApiModuleTests.cs](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/Web/ForgeTrust.AppSurface.Web.OpenApi.Tests/AppSurfaceWebOpenApiModuleTests.cs#L254) | 254 | Unaffected. Module hooks only, no host build |
| [AppSurfaceWebOpenApiModuleTests.cs](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/Web/ForgeTrust.AppSurface.Web.OpenApi.Tests/AppSurfaceWebOpenApiModuleTests.cs#L255) | 255, 293 | Disable at web creation |
| [AppSurfaceWebPushEndpointTests.cs](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/Web/ForgeTrust.AppSurface.Web.Push.Tests/AppSurfaceWebPushEndpointTests.cs#L681) | 681 | Disable at web creation |
| [AppSurfaceWebScalarModuleTests.cs](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/Web/ForgeTrust.AppSurface.Web.Scalar.Tests/AppSurfaceWebScalarModuleTests.cs#L189) | 189 | Unaffected. Module hooks only, no host build |
| [AppSurfaceWebScalarModuleTests.cs](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/Web/ForgeTrust.AppSurface.Web.Scalar.Tests/AppSurfaceWebScalarModuleTests.cs#L190) | 190, 314, 332 | Disable at web creation |
| [AppSurfaceWebScalarModuleTests.cs](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/Web/ForgeTrust.AppSurface.Web.Scalar.Tests/AppSurfaceWebScalarModuleTests.cs#L221) | 221, 264 | Disable before startup host build |
| [AppSurfaceCanaryEndpointTests.cs](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/Web/ForgeTrust.AppSurface.Web.Tests/AppSurfaceCanaryEndpointTests.cs#L179) | 179, 707, 825, 1080, 1135, 1432, 1461, 1488, 1906, 1936, 1953, 1970, 1990, 2038, 2055, 2106, 2159, 2284 | Disable at web creation |
| [AppSurfaceCanaryEndpointTests.cs](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/Web/ForgeTrust.AppSurface.Web.Tests/AppSurfaceCanaryEndpointTests.cs#L2073) | 2073, 2302 | Disable before generic host build |
| [AppSurfaceConfigAuditDiagnosticsEndpointTests.cs](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/Web/ForgeTrust.AppSurface.Web.Tests/AppSurfaceConfigAuditDiagnosticsEndpointTests.cs#L441) | 441, 467 | Disable at web creation |
| [AppSurfaceThemeWebIntegrationTests.cs](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/Web/ForgeTrust.AppSurface.Web.Tests/AppSurfaceThemeWebIntegrationTests.cs#L1146) | 1146 | Disable at web creation |
| [BrowserStatusPageTests.cs](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/Web/ForgeTrust.AppSurface.Web.Tests/BrowserStatusPageTests.cs#L604) | 604 | Disable before startup host build |
| [ConventionalExceptionPageTests.cs](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/Web/ForgeTrust.AppSurface.Web.Tests/ConventionalExceptionPageTests.cs#L328) | 328 | Disable before startup host build |
| [HealthEndpointTests.cs](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/Web/ForgeTrust.AppSurface.Web.Tests/HealthEndpointTests.cs#L471) | 471 | Disable before startup host build |
| [PwaEndpointTests.cs](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/Web/ForgeTrust.AppSurface.Web.Tests/PwaEndpointTests.cs#L820) | 820 | Disable before startup host build |
| [WebStartupTests.cs](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/Web/ForgeTrust.AppSurface.Web.Tests/WebStartupTests.cs#L36) | 36, 338, 358, 382, 401, 428, 459, 484, 499, 514, 528, 543, 547, 561, 574, 595, 719, 752, 779, 808, 822, 839, 901, 1255, 1277, 1296, 1316, 1331, 1356 | Disable before startup host build |
| [RazorWireCliModuleTests.cs](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/Web/ForgeTrust.RazorWire.Cli.Tests/RazorWireCliModuleTests.cs#L58) | 58 | Unaffected. Module hooks only, no host build |
| [RazorWireEndpointAuthorizationTests.cs](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/Web/ForgeTrust.RazorWire.Tests/RazorWireEndpointAuthorizationTests.cs#L859) | 859 | Disable at web creation |
| [RazorWireEndpointAuthorizationTests.cs](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/Web/ForgeTrust.RazorWire.Tests/RazorWireEndpointAuthorizationTests.cs#L912) | 912 | Disable before startup host build |
| [RazorWireWebModuleTests.cs](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/Web/ForgeTrust.RazorWire.Tests/RazorWireWebModuleTests.cs#L125) | 125, 157, 191 | Disable at web creation |
| [RazorWireWebModuleTests.cs](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/Web/ForgeTrust.RazorWire.Tests/RazorWireWebModuleTests.cs#L327) | 327 | Unaffected. Module hooks only, no host build |

## Additional paths outside the scan

The scan misses slim builders, wrappers, strings outside test projects, packaged fixtures and callbacks. These cases have separate dispositions. Keep the original denominator at 192.

| Path | Action and reason |
| --- | --- |
| [Aspire activation tests](../../Aspire/ForgeTrust.AppSurface.Aspire.Tests/AspireProfileActivationHostBuilderTests.cs#L55) at 55, 80, 131, 169, 217, 272, 309, 333, 381, 470, 510, 534, 554, 574, 588, 605, 624 | Review all 17 direct `ConfigureDefaults` calls. Disable automatic reload for those that build the defaults, including failure and disposal paths. Lines 80 and 470 replace the app sources with probes before build. Preserve those probes and the [shared startup case](../../Aspire/ForgeTrust.AppSurface.Aspire.Tests/AspireProfileActivationHostBuilderTests.cs#L434) that also clears the sources, including their change tokens. The startup delegate near 668 belongs to the site at 665 in the table. |
| [Activation lease](../../Aspire/ForgeTrust.AppSurface.Aspire/AspireProfileActivationLease.cs#L192) and [test graph](../../Aspire/ForgeTrust.AppSurface.Aspire.Testing/AppSurfaceAspireTestingBuilder.cs#L249) | Verify both stages and both public entry points. Insert the low-priority host source only on test activation. Make the independent graph choice before providers start. Preserve the profile's original arguments and normal startup. |
| [Core startups](../../ForgeTrust.AppSurface.Core.Tests/AppSurfaceStartupTests.cs#L156) at 156, 198 and 210, [Console startups](../../Console/ForgeTrust.AppSurface.Console.Tests/ConsoleAppTests.cs#L19) at 19, 35, 48, 63, 81, 88, 111 and 119, [output contract](../../Console/ForgeTrust.AppSurface.Console.Tests/ConsoleOutputContractTests.cs#L68) | These run through [Core startup](../../ForgeTrust.AppSurface.Core/AppSurfaceStartup.cs#L127) and build real hosts. Apply the deferred fallback in a test module hook. Preserve the command arguments and repeated runs. Core line 180 fails in the root factory. [Web startup](../../Web/ForgeTrust.AppSurface.Web.Tests/WebStartupTests.cs#L52) at 52 and 67 captures arguments without starting a host. |
| [Web startup calls](../../Web/ForgeTrust.AppSurface.Web.Tests/WebStartupTests.cs#L91) at 91, 107, 231, 279, 299 and 319, [multiline generic builder](../../Web/ForgeTrust.AppSurface.Web.Tests/AppSurfaceConfigAuditDiagnosticsEndpointTests.cs#L498) at 498–499 | Cover the actual [resolved startup build](../../Web/ForgeTrust.AppSurface.Web/WebStartup.cs#L205) through its test modules and the Kestrel helper through its builder. Preserve timeouts, failures and cancellation. Web line 259 rejects its invalid timeout before build. The split across lines 498 and 499 bypasses the literal scan. |
| [Theme factory](../../Web/ForgeTrust.AppSurface.Web.Tests/AppSurfaceThemeWebIntegrationTests.cs#L1093) and [RazorWire proof factories](../../examples/auth-web-razorwire-proof.tests/AuthWebRazorWireProofExampleTests.cs#L97) at 97, 114 and 352 | Test code owns these starts. Verify how early the test can provide the fallback and inspect the real sources. Keep the independent entry points and the auth library untouched. The [null and blank input checks](../../Auth/ForgeTrust.AppSurface.Auth.Testing.Tests/AppSurfaceTestAuthHarnessTests.cs#L653) stop before startup. |
| [Packaged Config program](../../tests/config-package-consumer/Program.cs#L20) and [inspection proof](../../tests/config-package-consumer/EnvironmentCandidateInspectionProof.cs#L196) | Supply the existing setting at construction in the test consumer and keep the enumerated environment candidates unchanged. |
| [Concurrency servers](../../Durable/ForgeTrust.AppSurface.Durable.GoogleCloudTasks.Tests/SdkConcurrencyTests.cs#L36) at 36 and 94, [HTTP/2](../../Durable/ForgeTrust.AppSurface.Durable.GoogleCloudTasks.Tests/SdkHttp2Tests.cs#L103), [PWA verifier](../../tests/web-pwa-verifier/ProcessContracts.cs#L199) | Cover `CreateSlimBuilder` before eager default loading. Keep the transport assertions. |
| [PWA protocol sample](../../tests/web-pwa-verifier/ProtocolContracts.cs#L297) and [typed consumer](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/tests/evidence-readiness-typed-consumer/Program.cs.fixture#L114) | Cover the executable generated from the sample and the consumer's local host. Keep them independent of the checkout's test helper. |
| [Static version server](../../Web/ForgeTrust.RazorWire.IntegrationTests/AppSurfaceDocsVersionSwitchStaticHost.cs#L41), [in-process Docs](../../Web/ForgeTrust.RazorWire.IntegrationTests/AppSurfaceDocsInProcessHost.cs#L93) at 93, 110 and 130, [host test](../../Web/ForgeTrust.RazorWire.IntegrationTests/AppSurfaceDocsInProcessHostTests.cs#L64) | Apply the fallback at the test calls through wrappers. Preserve the shared Docs application entry point. |
| [Native Docs fixture](../../tests/fixtures/docs-native-consumer/Shared/Program.cs#L23), [worker tests](../../Durable/ForgeTrust.AppSurface.Durable.Templates/content/durable-worker/tests/AppSurfaceDurableWorker.Tests/FirstDurableWorkTests.cs#L72) at 72 and 600, [host contract](../../Durable/ForgeTrust.AppSurface.Durable.Templates/content/durable-worker/tests/AppSurfaceDurableWorker.Tests/HostContractTests.cs#L213) at 215 and 218 | Already explicitly off. Preserve the worker's separate null-argument rejection at 213 and its observable memory updates. |
| [Auth example](../../examples/auth-aspnetcore-dev-auth.tests/PersonaScopedFixtureActivationHttpTests.cs#L25), [second example fixture](../../examples/auth-aspnetcore-dev-auth.tests/AuthAspNetCoreDevAuthExampleTests.cs#L14), [auth extensions](../../Auth/ForgeTrust.AppSurface.Auth.Testing/AppSurfaceTestAuthWebApplicationFactoryExtensions.cs) | Keep explicit fixture controls. Caller-supplied factories follow the caller outside a managed run. |
| [Bootstrap rejection](../../tests/config-key-compatibility/candidate-bootstrap/Program.cs#L46), [snapshot test](../../Web/ForgeTrust.AppSurface.Docs.Tests/AppSurfaceDocsSnapshotCommitTests.cs#L428), [validation fixture](../../tools/ForgeTrust.AppSurface.Evidence.Validation/fixtures/packed-host/Program.cs#L67) | The first rejects startup before build. The others create empty builders. Eight additional plain `new HostBuilder()` calls in test sources register services or explicit configuration without default JSON, including the [composition helper](../../Config/ForgeTrust.AppSurface.Config.Tests/ConfigCompositionStartupTests.cs#L318). Leave those alone. |
| [Publish preflight](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/scripts/test-publish-preflight.sh#L36) and [file secret verification](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/scripts/file-secret-references-smoke.sh#L186) | Preserve the publish-only input and the legacy compatibility baseline. Keep independent applications under their own startup policy. |

Track the [coverage and evidence launches](./issue-998-test-configuration-reload.md#reuse) separately from C# construction sites. Check inherited settings, builds, discovery, execution and both reuse decisions with installed packages. Keep deliberate provider reload, polling, file edits, manual refresh and memory notifications in the test matrix.
