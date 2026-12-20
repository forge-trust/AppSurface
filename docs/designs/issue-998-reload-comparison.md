# Native test configuration reload comparison for #998

On December 20, 2026, 100 ordinary test hosts produced **100 native registrations before the change and zero after it**. Both versions loaded the initial JSON marker 100 times. All 400 default JSON sources had automatic reload enabled in the baseline and disabled in the candidate. The application still uses its normal defaults when it starts independently. The candidate control uses the [test-owned web builder](../../tests/ForgeTrust.AppSurface.Testing/TestHostDefaults.cs).

## Matched suite results

The measurements below used [`b11c1238`](https://github.com/forge-trust/AppSurface/tree/b11c12386c47def0c33696a1ad266cbb21781bf9). [T7](https://github.com/forge-trust/AppSurface/commit/b6a6bb995600242e8033996e296dbb4437dc648e) added consumer checks and recorded the results. It left the measured Docs, Web and RazorWire code, the 100-host control and the Aspire packages' implementation unchanged. These counts describe the measured revision.

Each number counts `fsevent_add_client` messages for one testhost PID during its observed lifetime. Pairs appear in observation order. The [decision rule](./issue-998-test-configuration-reload.md#verification-and-delivery) requires a lower candidate median in **each** suite.

| Suite | Baseline pairs 1, 2, 3 | Median | Candidate pairs 1, 2, 3 | Median |
| --- | ---: | ---: | ---: | ---: |
| Docs | 1,140 / 1,140 / 1,140 | 1,140 | 547 / 547 / 547 | 547 |
| Web | 243 / 243 / 243 | 243 | 0 / 0 / 0 | 0 |
| RazorWire | 44 / 44 / 44 | 44 | 0 / 0 / 0 | 0 |

**All three medians fell.** Docs recorded 593 fewer registrations per run (52.0%). Web and RazorWire each reached zero. These are process-level counts. They cannot establish what caused the original daemon memory growth.

In every Docs pair, the [385-host lifecycle test](../../Web/ForgeTrust.AppSurface.Docs.Tests/AppSurfaceDocs920ClosureTests.cs) accounted for a window of 770 baseline and 385 candidate registrations. No other passing test overlapped that interval. One remaining registration per host is consistent with the [separate Razor runtime compilation diagnostic](./issue-998-reload-baseline.md#why-docs-still-registered-file-watchers). The remaining 162 candidate registrations fell outside that interval. The log identifies a process, so their providers remain unknown.

## Installed packages

The [portable consumer](https://github.com/forge-trust/AppSurface/blob/516199df4a1b56cb06c99246e4535859f49ffe6a/Aspire/ForgeTrust.AppSurface.Aspire.Testing.Tests/Fixtures/PortableConsumer/Program.cs.fixture) created two configured receipt graphs. A second process called both [typed builders](../../Aspire/ForgeTrust.AppSurface.Aspire.Testing/README.md#configuration-reload-in-typed-tests), observing the activation and graph JSON sources separately. Both processes produced **4 registrations with baseline packages, 0 with candidate packages and 4 with the candidate opted in**. The stage probe reported 16 JSON sources across its four observations, all enabled, all disabled and all enabled respectively.

Each arm used the [same consumer and stage source](./issue-998-reload-baseline.md#isolated-packages). We reused the isolated baseline installation after checking its archives and built a fresh candidate feed. The provenance checks matched all six AppSurface archives to the expected commit, version and restored package hashes. Each consumer resolved 94 packages with no project references. These were fresh direct DLL runs with polling off. The [portable integration test](../../Aspire/ForgeTrust.AppSurface.Aspire.Testing.Tests/PackedPackageConsumerTests.cs) separately checks the public factories with polling on.

| Aspire.Testing package version | SHA-256 |
| --- | --- |
| `0.0.0-issue998.baseline.s516199df4a1b.r20261219062952` | `1ce33d9921aeaec9f852351d17884660c843c48687defecca641aede896c15d8` |
| `0.0.0-issue998.candidate.sb11c12386c47.r20261220112259` | `a95093910354b2d9d9e2f52bacea131d87866f93da4de12016294d060f7a84c4` |

## How to repeat the comparison

Use the [frozen baseline](https://github.com/forge-trust/AppSurface/tree/516199df4a1b56cb06c99246e4535859f49ffe6a) and [candidate](https://github.com/forge-trust/AppSurface/tree/b11c12386c47def0c33696a1ad266cbb21781bf9) in separate clean checkouts. Both used the same arm64 Mac on macOS 26.7.3 with SDK 10.0.405 and .NET and ASP.NET Core 10.0.16. Use the [baseline build, capture and attribution procedure](./issue-998-reload-baseline.md#reproducing-the-observation), including the same Release configuration, XPlat collector, one project per launch, `RunConfiguration.MaxCpuCount=1` and normal test parallelism. Set `DOTNET_USE_POLLING_FILE_WATCHER=0` in every child. Remove both reload variables and their aliases for the default windows. For opt-in and negative controls set only `DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE` to `true` and `false` respectively.

To keep the original workload, insert `--filter` and the relevant single argument below before `--logger` in the [test command](./issue-998-reload-baseline.md#reproducing-the-observation) on **both** revisions. This excludes four new regression tests only from this comparison. Check the sorted test names including duplicates against the [frozen assembly names and hashes](./issue-998-reload-baseline.md#measurement-record). Each arm of each pair must match exactly.

| Suite | Filter argument | Passed | Skipped |
| --- | --- | ---: | ---: |
| Docs | `FullyQualifiedName!~DevelopmentLifecycle_UsesInvocationChoiceForDefaultJson` | 3,801 | 2 |
| Web | `FullyQualifiedName!~CreateHostBuilder_UsesInvocationReloadChoiceOrTestDefault&FullyQualifiedName!~RepeatedStarts_PreserveIndependentExplicitReloadChoices` | 739 | 0 |
| RazorWire | `FullyQualifiedName!~EndpointFixture_DefaultJsonHonorsWebInvocation` | 553 | 0 |

For the ordinary control, keep the [original loop](./issue-998-reload-baseline.md#reproducing-the-observation) intact. In the candidate, reference [the repository test helpers](../../tests/ForgeTrust.AppSurface.Testing/ForgeTrust.AppSurface.Testing.csproj) and replace only the `WebApplication.CreateBuilder(options)` call with `TestHostDefaults.CreateWebBuilder(options)`. Neither arm supplies a reload argument. Run the same 10-host opt-in with each builder to verify visibility.

## Observation windows

The two-second idle window ran from 11:26:53.883 to 11:26:55.889 UTC. It saw six registrations from unrelated processes. Each suite pair had a 10-host reload-on control before and after it. We reversed the order in pair 2. Every accepted window had a successful exit and an intact trace. We verified individual TRX outcomes, the two expected manual Docs skips and byte identity of each collector report and its attachment copies.

All nine pairs qualified on the first attempt. All 22 positive controls produced ten registrations, and the ten-host negative control produced zero. Across 50 windows, we excluded 3,311 events outside the observed trees, 11 confirmed events from other processes inside the trees and one unconfirmed event. In `a-docs-2-base`, a message for child PID 55624 preceded its first sample by 1.806 ms. It belonged to a different PID from the measured testhost. No testhost events fell outside the observed lifetime.

Times are UTC on December 20. For suites, the parent is VSTest. For controls and package DLLs, the parent is the recorder. `base` and `new` identify the two revisions. `positive` and `end` are reload-on controls for the baseline and candidate. `consumer` and `probes` identify the two isolated package processes, with `on` marking candidate opt-in. Only the target column enters the comparison. The next columns count confirmed events in other processes in the same tree, events outside a sampled process lifetime and events from unrelated PIDs.

| Window | Cases | Target PID / parent | Observed UTC | Target | Other in tree | Unconfirmed | Outside tree |
| --- | ---: | --- | --- | ---: | ---: | ---: | ---: |
| `a-positive` | 10 | 76688 / 76614 | 11:26:58.316–11:26:59.882 | 10 | 0 | 0 | 2 |
| `a-negative` | 10 | 76958 / 76852 | 11:27:02.340–11:27:02.646 | 0 | 0 | 0 | 1 |
| `a-ordinary-base` | 100 | 77173 / 77047 | 11:27:05.514–11:27:15.389 | 100 | 0 | 0 | 37 |
| `a-ordinary-new` | 100 | 77933 / 77863 | 11:27:17.782–11:27:20.782 | 0 | 0 | 0 | 4 |
| `a-end` | 10 | 78363 / 78274 | 11:27:23.253–11:27:24.469 | 10 | 0 | 0 | 5 |
| `ap-positive` | 10 | 78625 / 78494 | 11:27:26.859–11:27:28.008 | 10 | 0 | 0 | 4 |
| `ap-consumer-base` | 2 | 78893 / 78778 | 11:27:30.339–11:27:30.848 | 4 | 0 | 0 | 3 |
| `ap-consumer-new` | 2 | 79216 / 79028 | 11:27:33.064–11:27:33.306 | 0 | 0 | 0 | 1 |
| `ap-consumer-on` | 2 | 79417 / 79323 | 11:27:35.614–11:27:36.120 | 4 | 0 | 0 | 2 |
| `ap-probes-base` | 2 | 79665 / 79516 | 11:27:38.629–11:27:39.193 | 4 | 0 | 0 | 2 |
| `ap-probes-new` | 2 | 80115 / 79869 | 11:27:41.460–11:27:41.713 | 0 | 0 | 0 | 1 |
| `ap-probes-on` | 2 | 80452 / 80281 | 11:27:44.428–11:27:45.524 | 4 | 0 | 0 | 2 |
| `ap-end` | 10 | 80763 / 80659 | 11:27:47.943–11:27:48.782 | 10 | 0 | 0 | 1 |
| `a-razor-1-positive` | 10 | 81061 / 80945 | 11:27:51.142–11:27:52.207 | 10 | 0 | 0 | 2 |
| `a-razor-1-base` | 553 | 82651 / 81724 | 11:28:00.724–11:28:31.322 | 44 | 0 | 0 | 145 |
| `a-razor-1-new` | 553 | 88795 / 88420 | 11:28:39.441–11:29:05.603 | 0 | 0 | 0 | 142 |
| `a-razor-1-end` | 10 | 92086 / 91897 | 11:29:08.845–11:29:09.710 | 10 | 0 | 0 | 4 |
| `a-web-1-positive` | 10 | 92474 / 92360 | 11:29:11.873–11:29:12.581 | 10 | 0 | 0 | 0 |
| `a-web-1-base` | 739 | 93049 / 92807 | 11:29:17.088–11:29:34.126 | 243 | 0 | 0 | 0 |
| `a-web-1-new` | 739 | 95446 / 95208 | 11:29:40.882–11:29:47.734 | 0 | 0 | 0 | 0 |
| `a-web-1-end` | 10 | 96655 / 96504 | 11:29:50.935–11:29:51.647 | 10 | 0 | 0 | 0 |
| `a-docs-1-positive` | 10 | 96938 / 96827 | 11:29:53.827–11:29:54.571 | 10 | 0 | 0 | 0 |
| `a-docs-1-base` | 3,803 | 97876 / 97357 | 11:30:02.348–11:38:35.170 | 1,140 | 2 | 0 | 468 |
| `a-docs-1-new` | 3,803 | 49795 / 48956 | 11:38:49.857–11:44:53.112 | 547 | 2 | 0 | 49 |
| `a-docs-1-end` | 10 | 84490 / 84354 | 11:44:58.783–11:44:59.815 | 10 | 0 | 0 | 0 |
| `a-razor-2-positive` | 10 | 84760 / 84667 | 11:45:02.147–11:45:03.062 | 10 | 0 | 0 | 0 |
| `a-razor-2-new` | 553 | 85346 / 85070 | 11:45:08.845–11:45:35.612 | 0 | 0 | 0 | 0 |
| `a-razor-2-base` | 553 | 88513 / 88231 | 11:45:43.227–11:46:11.586 | 44 | 0 | 0 | 0 |
| `a-razor-2-end` | 10 | 92474 / 92333 | 11:46:14.865–11:46:15.770 | 10 | 0 | 0 | 0 |
| `a-web-2-positive` | 10 | 92866 / 92745 | 11:46:18.025–11:46:19.317 | 10 | 0 | 0 | 0 |
| `a-web-2-new` | 739 | 93816 / 93287 | 11:46:26.915–11:46:34.665 | 0 | 0 | 0 | 0 |
| `a-web-2-base` | 739 | 95987 / 95608 | 11:46:41.410–11:46:57.527 | 243 | 0 | 0 | 0 |
| `a-web-2-end` | 10 | 99528 / 99283 | 11:47:01.353–11:47:02.094 | 10 | 0 | 0 | 0 |
| `a-docs-2-positive` | 10 | 345 / 99980 | 11:47:04.273–11:47:05.049 | 10 | 0 | 0 | 0 |
| `a-docs-2-new` | 3,803 | 2258 / 1368 | 11:47:11.681–11:54:06.134 | 547 | 2 | 0 | 242 |
| `a-docs-2-base` | 3,803 | 55029 / 54322 | 11:54:19.361–12:00:07.866 | 1,140 | 1 | 1 | 105 |
| `a-docs-2-end` | 10 | 87049 / 86913 | 12:00:13.309–12:00:14.232 | 10 | 0 | 0 | 0 |
| `a-razor-3-positive` | 10 | 87373 / 87189 | 12:00:16.409–12:00:17.438 | 10 | 0 | 0 | 0 |
| `a-razor-3-base` | 553 | 88181 / 87819 | 12:00:22.543–12:00:52.505 | 44 | 0 | 0 | 0 |
| `a-razor-3-new` | 553 | 91389 / 91136 | 12:00:58.609–12:01:24.078 | 0 | 0 | 0 | 38 |
| `a-razor-3-end` | 10 | 94328 / 94121 | 12:01:27.209–12:01:28.040 | 10 | 0 | 0 | 0 |
| `a-web-3-positive` | 10 | 94692 / 94538 | 12:01:30.204–12:01:31.005 | 10 | 0 | 0 | 0 |
| `a-web-3-base` | 739 | 95304 / 95074 | 12:01:35.609–12:01:51.748 | 243 | 0 | 0 | 2 |
| `a-web-3-new` | 739 | 98077 / 97616 | 12:01:57.596–12:02:04.558 | 0 | 0 | 0 | 0 |
| `a-web-3-end` | 10 | 463 / 99967 | 12:02:07.475–12:02:08.230 | 10 | 0 | 0 | 0 |
| `a-docs-3-positive` | 10 | 1264 / 970 | 12:02:10.397–12:02:11.387 | 10 | 0 | 0 | 0 |
| `a-docs-3-base` | 3,803 | 3145 / 1886 | 12:02:19.099–12:07:48.142 | 1,140 | 2 | 0 | 809 |
| `a-docs-3-new` | 3,803 | 41266 / 40433 | 12:08:09.492–12:13:16.610 | 547 | 2 | 0 | 1232 |
| `a-docs-3-end` | 10 | 73501 / 73347 | 12:13:20.985–12:13:21.761 | 10 | 0 | 0 | 2 |
