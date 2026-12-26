# PostgreSQL and supervised sign-in

The [Release AppHost](host/Program.cs) compiles against the [public PostgreSQL API](../../../docs/supervised-keycloak-execution.md#compose-a-postgresql-application) for [#1007](https://github.com/forge-trust/AppSurface/issues/1007). It uses stock Keycloak 26.7.2 and synthetic data. The [combined replay](../package-consumer/README.md) and package release remain separate. Run this only against a dedicated local test environment.

## Run locally

Use the [shared caches and repository SDK](../../../CONTRIBUTING.md#local-verification) on macOS ARM64, local Linux ARM64 Docker Desktop at the default user socket, Python 3.9+, Node and a compatible Playwright Chromium headless shell. Preload the two [qualified images](../../../docs/supervised-keycloak-execution.md#defaults-and-constraints) and the [pinned PostgreSQL 16.16 image](../../../Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak/SupervisedPostgresDependency.cs). Set `CHROMIUM` to the absolute headless shell executable. From the repository root run

```sh
. ~/.config/developer-caches/env.sh
fixture=tests/keycloak-identity-feasibility/mixed-resource
python3 -B "$fixture/test_replay.py"
dotnet build "$fixture/host/MixedHost.csproj" -c Release
dotnet build "$fixture/host/MixedHost.csproj" -c Release -p:MixedStopControl=true
dotnet build "$fixture/database/Database.csproj" -c Release
dotnet build "$fixture/seed/MixedSeed.csproj" -c Release
dotnet build "$fixture/web/MixedWeb.csproj" -c Release
npm install --prefix "$fixture/host/bin/browser" --ignore-scripts --no-save --no-audit --no-fund playwright@1.65.1
python3 -B "$fixture/replay.py" all --engine "$CHROMIUM"
```

The [driver](replay.py) prints its new private proof directory under `host/bin`. Keep that directory private. A successful scenario records host diagnostics, lifecycle milestones and stopped-state observations. The [Chromium driver](../supervised-browser.mjs) also writes a sanitized receipt for each browser journey. Omitting `--engine` exercises lifecycle checks only. Run `reject`, `restart`, `controls`, `observed`, `uncertain` or `loss` separately to isolate a failure. See the [web checks](web/README.md#focused-checks) and [adapter tests](../../../Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak.Tests/SupervisedPostgresDependencyTests.cs) for focused regressions.

## Execution and boundaries

The `reject` case adds an unrelated second container to the declared group. The original [preparation check](https://github.com/forge-trust/AppSurface/blob/45f124e07a4efbe8815a88483b32678108ed1c7d/Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak/AppSurfaceKeycloakSupervisedRun.cs#L385-L395) produces `ASKEYC028` before leasing, staging or launching anything. A graph-only wait cannot gate containers that Aspire never launches. Letting Aspire run arbitrary migration projects would also reintroduce the [descendant shutdown problem](../../../docs/plans/issue-888-keycloak-identity-readiness.md). Supervising PostgreSQL inside the identity namespace would require a new database image, launcher and recovery profile in the adapter.

The [AppHost](host/Program.cs) calls `WithPostgres` once with named migration, identity seed, mapping and web roles. The seven failure controls, `observed` and `uncertain` use the separately compiled friend assembly in `bin/StopControl`. The public fresh, restart, rejection, owner loss and recovery cases run `bin/Release/net10.0/MixedHost.dll` without access to internal APIs. It requires confidential mode and a named test volume. The [dependency](../../../Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak/SupervisedPostgresDependency.cs) adds exactly one session container to the allowed resource identities. DCP starts and removes that server. The Keycloak supervisor starts the existing anchor, server, readiness worker and four declared workloads. It never stops a database by name or removes database volumes.

1. The owner acquires the existing daemon-and-Keycloak-volume lease. The host uses a fresh random volume name and keeps it, the lease root, credentials, ports and issuer stable across restarts. The database is `school_portal`. The driver chooses a distinct volume ending in `-pg` and retains its original creating owner for `Reuse`. The package checks the `appsurface.postgres` label binding that owner to the two volume names and application database. Each run gets a new socket volume. The host refuses attached or unreviewed storage.
2. PostgreSQL initializes concurrently with Keycloak. Both the Aspire running state and Docker health of the final postmaster are required within 45 seconds of entering the database gate. The temporary initialization server cannot pass the PID 1 check. After the expected server attaches, the supervisor compares the full data volume record with the prepared one before releasing migration. The [migration](database/README.md) waits for this gate and the verified realm worker. Serializing these steps reuses the supervisor's existing finite exit checks. The supervisor checks the same database before each subsequent launch and during monitoring.
3. The [identity seed](seed/README.md) requires worker success and has no database mount. The mapping step consumes its run-bound receipt. This fixture intentionally permits just one issuer and subject for `mixed-resource-app-user`. A different identity cannot replace that account. The [independent observer](../managed-seed-readback.py) compares managed state at migration entry and after committed mapping. Only successful exits and unchanged state release [web](web/README.md). Authenticated state and the proof page require live lookup by validated issuer and subject.
4. Startup credentials travel on private stdin and through typed secret parameters. The migration and mapping receive the same two database bindings. Only PostgreSQL sees its bootstrap file, readable by its UID under the host's owner-only directory. Only web receives the separate reader directory. Socket consumers mount the Unix socket volume read-only. The server disables TCP and requires local SCRAM. No database connection string, host port, password argument or ordinary password environment setting is necessary. Web retains the [sealed OIDC handoff](../../../docs/supervised-keycloak-execution.md#defaults-and-constraints) and has no Aspire package.

## Independent observations

The host closes `<case>/owner.pending` and renames it to `<case>/owner` in the same directory before startup. The driver reads the complete 32-byte owner and resolves `<proof>/runs/<owner>/state`. The [database workload](database/README.md#public-replay-checkpoints) publishes `migration-entered`, `migration-completed` and `mapping-completed` containing exactly the current owner. The driver reads `worker-result.json` and observes Keycloak before publishing `worker-read.release`. After `seed-result.json` and committed mapping it compares managed state and publishes `seed-read.release`. The two exact `unchanged` releases gate successful workload exits. These checkpoints live only in the fixture. The production adapter needs no user callbacks.

The [web proof](web/MixedResourceSubjectProof.cs) uses the validated issuer and subject to query the original row with a restricted reader. The [database workload](database/FixtureDatabase.cs) skips insertion on restart and after recovery. Inspect `<case>/browser/receipt.json` for the confidential browser journey and `<case>/result.json` for the process result, owner, marker retention and measured stop. The instrumented `observed` case additionally writes `<case>/preclean` after verifying exited processes and detached data while the protected files still exist.

## Controls and recovery

Before startup the instrumented host subscribes to the existing launch-intent observation. It records the owner and migration and web intents in `<case>/launch-intents.json` after shutdown. Each failure control requires the migration intent and rejects any web intent, even if shutdown removed the container. The successful `observed` case requires both intents in order. The [synthetic driver checks](test_replay.py) exercise owner publication, these receipts and the timeout budget without Docker.

| Scenario | protects | fails_when | no_claim |
| --- | --- | --- | --- |
| `reject` | Default fail-closed graph | A plain additional container passes preparation | General extra-resource support |
| `restart` with Chromium | Fresh and repeat migration, confidential exchange, mapping and logout | Volume identity, subject, managed fields or browser assertions differ, or the original mapping is missing before web starts | Published-package acceptance |
| `controls` | SQL error, cancellation, timeout, failed seed or mapping and rejected observer releases block web | The expected fault receipt is absent, web creation is attempted, diagnostics leak an input, or verified cleanup fails | Broad database fault tolerance |
| `observed` | Independent pre-clean inventory | DCP remains attached or private inputs disappear before verification | Recovery after host loss |
| `uncertain` | Injected unverifiable stop retains private inputs and marker | A normal restart is admitted or verification starts workloads | Permission to force cleanup |
| `loss` | Live contention, abrupt owner loss, fenced stop and guarded recovery | Contender stages, ingress remains live, database stays attached or recovered restart fails | Recovery of altered or unrelated volumes |

The fixture sets a 60-second per-step timeout and 25-second observer waits. The timeout control gives migration 40 seconds from launch, including the observer wait. After release it requires the `sql-wait` witness and a supervisor timeout during a 50-second SQL sleep. The driver allows 75 seconds for the remaining step, shutdown and result delivery. A failed step reports `ASKEYC031`, timeout or startup cancellation reports `ASKEYC032`, an uncertain stop reports `ASKEYC034`. The supervisor's single 30-second shutdown budget includes the workload fence, Aspire stop, database detachment, stopped inventory and cleanup. A separate [guarded recovery](../../../docs/supervised-keycloak-execution.md#shutdown-and-guarded-recovery) verifies the unchanged owner and clears only its marker. The driver checks the exact database and socket inventory and requires DCP detachment before recovery. It removes only verified stopped test containers and detached test volumes after successful checks. On failure preserve the printed directory, marker and resources. Investigate the owning DCP session before retrying. Never clear a marker by hand or point this fixture at existing application data.

### Stock replay on 2026-12-24

The local source build on macOS ARM64 with Linux ARM64 Docker and Keycloak 26.7.2 passed the scenarios above in separate groups. Chromium completed confidential sign-in, the database-backed proof and logout on fresh, restarted and recovered runs. Their stops took 22.38, 16.30 and 18.36 seconds respectively. All seven failure controls blocked web. The instrumented pre-clean check passed. A live contender returned `ASKEYC028` and retained markers blocked restart with `ASKEYC029` after both host loss and an injected uncertain stop. Both guarded recoveries succeeded. These results predate the final registration and credential rejection checks, which have separate controlled tests.
