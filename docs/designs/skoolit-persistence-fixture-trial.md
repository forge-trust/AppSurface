# Skoolit Persistence fixture extraction

**Include the [PostgreSQL testing package](../../PostgreSql/ForgeTrust.AppSurface.PostgreSql.Testing/README.md) in the next coordinated public preview.** The Linux trial against [Skoolit at c582b076](https://github.com/forge-trust/skoolit/tree/c582b07661da5bd81e242a43a52241456cbe9ce0) passed the cleanup and performance criteria. Skoolit can delegate the database lifecycle to AppSurface while preserving observed suite performance and isolation. Adoption in Skoolit is a separate change.

## Compatibility and preview scope

AppSurface owns compatibility for the [PostgreSQL testing package](../../PostgreSql/ForgeTrust.AppSurface.PostgreSql.Testing/README.md) under the [pre-1.0 upgrade policy](../../releases/upgrade-policy.md). The supported boundary covers database identity, cloning, the advisory lock protocol, cancellation and cleanup. Skoolit owns its schema, per-project key assignments, server provisioning and host receipts.

The [current Skoolit fixture](https://github.com/forge-trust/skoolit/blob/c582b07661da5bd81e242a43a52241456cbe9ce0/tests/Skoolit.Tests.Shared/PostgresTestSupport.cs) changed after the original measurements. It selects [WAL_LOG on Linux servers](https://github.com/forge-trust/skoolit/blob/c582b07661da5bd81e242a43a52241456cbe9ce0/docs/testing/postgres-clone-tail.md#ordinary-disk-on-linux) and [separate catalog keys](https://github.com/forge-trust/skoolit/blob/c582b07661da5bd81e242a43a52241456cbe9ce0/docs/testing/postgres-catalog-lock-performance.md) for Web and Persistence Integration. AppSurface now supports those choices and coordinates cluster readers with role initialization across the keys. The [1 GiB memory-backed data directory](https://github.com/forge-trust/skoolit/blob/c582b07661da5bd81e242a43a52241456cbe9ce0/docs/testing/core-postgres-tmpfs-decision.md) is a host setting. Durability settings stay enabled.

The package suite passed all 90 tests on Linux ARM64 with PostgreSQL 17.5 on a 1 GiB tmpfs and on macOS ARM64 with PostgreSQL 17.12. Server logs recorded 28 clone statements per run, all `WAL_LOG` on Linux and all `FILE_COPY` on macOS. Both catalogs returned to the three built-in databases. This verifies the two server paths independently of the consumer measurements.

## Linux acceptance on 23 December 2026

The [Skoolit cleanup procedure](https://github.com/forge-trust/skoolit/blob/c582b07661da5bd81e242a43a52241456cbe9ce0/docs/testing/postgres-template-cleanup.md#focused-proof-commands) passed on Linux ARM64. The test host restored `ForgeTrust.AppSurface.PostgreSql.Testing` version `0.2.0-rc.fixture.2` from a local feed. The restored archive matched SHA-256 `659f2e900cad529ee386bf69630ff5331ca6604fa8a4ac8f3a36ddf444d7ab6c`. This version identifies the local proof only. Install the [coordinated preview](../../packages/README.md) once released.

The consumer used .NET SDK 10.0.405, Npgsql 10.0.4 and disposable PostgreSQL 16.16 on a 1 GiB tmpfs with fsync, synchronous commit and full-page writes enabled. The temporary adapter retained Skoolit's EF initialization, project keys and receipt writer. It delegated fresh databases, clones, cluster locks and teardown to the installed package. The parent executed once with both process-proof switches and required PostgreSQL enabled. All five child scenarios completed in 26.38 seconds of parent test time. Success, assertion failure and xUnit timeout produced the expected cleanup receipts and coverage. The missing-completion and pre-start cases produced the expected missing records. Only `postgres`, `template0` and `template1` were present before and after.

The parent also passed against PostgreSQL 17.10 on Linux ARM64 with the same five scenarios and unchanged database inventory. Both runs set `SKOOLIT_TEMPLATE_CLEANUP_PROCESS_PROOF=1`, `SKOOLIT_REQUIRE_TEMPLATE_CLEANUP_PROCESS_PROOF=1` and `SKOOLIT_REQUIRE_POSTGRES_TESTS=1`. The child processes collected XPlat coverage. These fault-injection runs were separate from timing.

The separate [Persistence Integration project](https://github.com/forge-trust/skoolit/tree/c582b07661da5bd81e242a43a52241456cbe9ce0/tests/Skoolit.Persistence.Integration.Tests) also passed 2,228 of 2,228 tests on both fixtures, with identical case names and outcomes. The adapter replaced tests of private helper internals with observable database and lock behavior. Each arm used an isolated PostgreSQL 17.10 cluster, paired two host receipts, removed all three registered templates and returned to its initial database inventory. The final catalogs matched. These runs checked compatibility only.

## Linux performance on 23 December 2026

The [performance criterion](#performance-criterion) passed. The ratio of medians was 0.9924, a 0.76% decrease. Four of five pairs stayed within the 5% slowdown limit. The first pair exceeded it. Variation across runs makes this evidence for preserved performance, with no clear speedup.

| Pair | First to run | Skoolit fixture (s) | AppSurface fixture (s) | Change |
| ---: | --- | ---: | ---: | ---: |
| 1 | Skoolit | 91.120 | 99.333 | +9.01% |
| 2 | AppSurface | 126.823 | 121.749 | −4.00% |
| 3 | Skoolit | 112.139 | 107.724 | −3.94% |
| 4 | AppSurface | 106.685 | 108.271 | +1.49% |
| 5 | Skoolit | 108.544 | 107.392 | −1.06% |
| **Median** | | **108.544** | **107.724** | **−0.76%** |

Each arm used a fresh PostgreSQL 17.10 cluster with a 1 GiB tmpfs, a 2 GiB server container limit and the durability settings above. Both used the same SDK and Npgsql version as the acceptance runs. After an uncounted warm-up per arm, the [coverage command](#performance-criterion) ran with AppSurface CLI `0.2.0-preview.15`. Elapsed time includes coverage and teardown and excludes cluster preparation. Median absolute deviations were 3.595 seconds for Skoolit, 0.546 seconds for AppSurface and 0.0288 for paired ratios.

Both warm-ups and all ten measured runs passed all 456 cases in the current `Skoolit.Persistence.Tests` project. The JUnit case and outcome fingerprint was `5c4096ea6394922e9ef294759e00eeed5f0b87c3992860d56d9a704571f39072`. Each run matched two host start/completion pairs and verified removal of three templates. Database inventories were unchanged. Final roles, memberships and schemas matched across arms, with no remaining test clients. Persistence Integration now has a separate project, so these times only compare fixtures within the current suite.

Two earlier attempts were discarded in full. The first lost the baseline server to a 1 GiB container memory limit. The second found different inheritance flags on three recovery roles after initialization. For the final series, each disposable cluster started with `skoolit_recovery_authority_owner`, `skoolit_recovery_curation_handoff` and `skoolit_recovery_evidence_reader` set to `NOLOGIN NOINHERIT`. Both warm-ups and all five pairs ran again with those identical preconditions. This setup is confined to the benchmark.

## Original macOS adoption decision

The original control was [Skoolit at 858cdf74](https://github.com/forge-trust/skoolit/tree/858cdf74bca123d36ce205fc6528a6fad9a566ba). The earlier [Durable Work and Flow experiment](https://github.com/forge-trust/AppSurface/issues/931) compared template clones with fresh databases in a different workload.

**Adopt the AppSurface lifecycle for Skoolit Persistence, subject to the normal Linux release checks.** The final consumer removes 523 lines from its shared helper and 400 net lines of downstream C# including tests. The five-pair local trial met both predeclared speed criteria. The median changed from 415.6 to 411.6 seconds, 0.95% faster. Run-to-run variation was much larger than that difference. The reason to adopt is transferring lifecycle maintenance while preserving observed suite performance and database isolation.

## Original macOS wall time

Each row compares one run of the existing optimized Skoolit fixture with one run of the final AppSurface consumer. Times include the coverage runner and host teardown. Negative values mean the candidate completed sooner.

| Pair | First to run | Skoolit fixture (s) | AppSurface fixture (s) | Change |
| ---: | --- | ---: | ---: | ---: |
| 1 | Skoolit | 830.8 | 497.6 | −40.1% |
| 2 | AppSurface | 463.9 | 411.6 | −11.3% |
| 3 | Skoolit | 415.6 | 370.1 | −10.9% |
| 4 | AppSurface | 370.6 | 412.3 | +11.3% |
| 5 | Skoolit | 355.1 | 358.4 | +0.9% |

The candidate-to-baseline ratio of medians was 0.9905. Four of five paired ratios were at or below 1.05. Across runs, the median absolute deviations were 48.3 seconds for the baseline, 41.5 seconds for the candidate, and 0.1186 for the paired ratios. Every observation was retained. The uncounted warm-ups took 366.6 seconds and 540.2 seconds, respectively. The final series used a dedicated on-disk PostgreSQL instance after a host restart. Earlier attempts, including a disk-full interruption, contributed no samples.

Both warm-ups and all ten measured runs exited successfully with all 2,230 JUnit cases passing and identical case/outcome fingerprints (`8abec7dbef890c058cf0caf248c99df083b27169e3d53d87cc881f05cdadb4f3`). Two host start/completion pairs matched per run. Seven templates were registered and removed in each run. Independent catalog queries found zero residual databases, extra schemas or client sessions. The 39-role inventory and four memberships matched the baseline after initialization. The dedicated server shut down cleanly. The [child-process proof](#child-process-cleanup) ran separately with its fault-injection flags enabled.

## What moves

The [AppSurface package](../../PostgreSql/ForgeTrust.AppSurface.PostgreSql.Testing/README.md) owns database naming, physical cloning, template reuse, catalog and cluster advisory locks, and cleanup that can report partial failure and be retried. Each linked Skoolit test assembly owns one fixture instance. Skoolit supplies its connection configuration, EF model or migration setup and validation, per-case action, and the EvidenceHost start and completion receipts. A fresh-database entry point supports tests that deliberately exercise an empty database.

## Reproducing the trial dependency

The original macOS trial used source commit `1ad8236004a8317aff49768b29e64dbdff4b9efa`. From a checkout of that commit with the AppSurface GitHub origin, use the pinned .NET 10.0.402 SDK and a new output directory.

```sh
dotnet pack PostgreSql/ForgeTrust.AppSurface.PostgreSql.Testing -c Release \
  -p:Version=0.1.0-skoolit.4 -p:ContinuousIntegrationBuild=true \
  -p:DeterministicTimestamp=2026-11-22T07:30:42Z -o ./artifacts/fixture-feed
```

Two independent checkouts produced identical package bytes. The SHA-256 of `ForgeTrust.AppSurface.PostgreSql.Testing.0.1.0-skoolit.4.nupkg` is `46ba0fee50e2c8238abf0a40885a6478fe84c3adf18494791bdae7f69ccc43bf`. Supply the absolute feed directory as `RestoreAdditionalProjectSources` when restoring Skoolit. The package remains a local trial dependency.

## Performance criterion

The predeclared bound permits at most a 5% increase in median elapsed time for the complete Skoolit Persistence test project. At least four of five alternating pairs must also fall within that bound. Each arm gets an uncounted warm-up. The benchmark uses real PostgreSQL, Release binaries, the same case inventory and outcomes, and the same coverage collector. Each run must clean its owned templates and disposable databases.

The original macOS comparison used the [Skoolit benchmark runbook](https://github.com/forge-trust/skoolit/blob/858cdf74bca123d36ce205fc6528a6fad9a566ba/docs/testing/issue1002-coverage-benchmark.md), PostgreSQL 17.12 and AppSurface CLI `0.2.0-preview.14`. After independent Release builds and tool restore in each checkout, run the collector against the full project. Set `SKOOLIT_REQUIRE_POSTGRES_TESTS=1` and point `SKOOLIT_POSTGRES_TEST_CONNECTION` at the dedicated instance. Use a fresh output directory and cleanup-receipt request for every run.

```bash
dotnet tool run appsurface -- coverage run \
  --test-project tests/Skoolit.Persistence.Tests/Skoolit.Persistence.Tests.csproj \
  --coverage-driver collector --configuration Release --no-restore --no-build \
  --test-argument "/p:RunSettingsFilePath=$PWD/coverage.runsettings" \
  --logger 'console;verbosity=normal' \
  --heartbeat-interval 30s --no-progress-timeout 180s --watchdog fail \
  --test-results junit --slow-test-diagnostics --output "$run_directory"
```

## Downstream code removed

The Skoolit consumer commit is `16f9b9522f3a41f83d578e4c40bdff68c832769c` on `codex/appsurface-postgresql-fixture`. The control is Skoolit main at `858cdf74`.

| Scope | Result |
| --- | ---: |
| Skoolit shared PostgreSQL helper | 923 → 400 lines, 523 fewer (56.7%) |
| All changed Skoolit C#, including regression tests | 458 added, 858 removed, 400 fewer |
| Entire Skoolit change, including package references, lock files and instructions | 646 added, 876 removed, 230 fewer |
| AppSurface fixture implementation, excluding tests and documentation | 464 C# lines |
| AppSurface test cases and test support | 1,480 C# lines |

The Skoolit test changes replace access to private implementation details with checks against a real PostgreSQL catalog. All five projects that compile the linked helper reference the trial dependency. The application-specific EF schema helper is unchanged. These are physical line counts from `wc -l` and `git diff --numstat`, including comments and blank lines. They measure how much code moves out of the application and the cost of retaining its regression coverage.

The initial candidate warm-up exposed an argument-name regression in the unsafe-prefix test. The corrected package reports the public parameter name and supports the same validation before Skoolit reads its database configuration. A subsequent warm-up passed all 2,230 cases but exited unsuccessfully because a synthetic receipt test replaced the real test host’s start identity. The final consumer gives that test an independent receipt writer. A focused run with live receipt requests verified two correctly paired host start/completion records. Both failed warm-ups are excluded from timing.

## Package verification

The [AppSurface test project](../../PostgreSql/ForgeTrust.AppSurface.PostgreSql.Testing.Tests/ForgeTrust.AppSurface.PostgreSql.Testing.Tests.csproj) ran 44 cases with zero failures or skips against its owned PostgreSQL 17.5 container. The suite covers independent seed data and DDL, simultaneous clones, owners with identical prefixes, cancellation after acquiring a catalog lock, retry after failed initialization and rollback, and real child-process exit cleanup. Scoped coverage of the fixture package was 271/283 lines (95.75%) and 50/56 branches (89.28% reported). Locked restore, formatting, and package-index verification passed.

## Child-process cleanup

On the final Skoolit revision, the selected Persistence process-proof test passed on macOS arm64 with PostgreSQL 17.12. The parent deliberately exercised success, an exception in the test, an xUnit timeout, missing completion receipts, and failure before host startup. The execution hosts published the expected evidence for each case, including the deliberately missing records. Across all five scenarios the before-and-after PostgreSQL catalogs matched byte for byte. Only `postgres`, `template0`, and `template1` remained. The parent command took 34.432 seconds outside the paired timing series. The [consumer's cleanup guide](https://github.com/forge-trust/skoolit/blob/858cdf74bca123d36ce205fc6528a6fad9a566ba/docs/testing/postgres-template-cleanup.md) specifies the Linux release-acceptance procedure.
