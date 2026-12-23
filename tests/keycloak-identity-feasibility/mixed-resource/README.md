# PostgreSQL and supervised sign-in

[Issue #1007](https://github.com/forge-trust/AppSurface/issues/1007) asks whether a single Aspire application can keep the [supervised Keycloak lifecycle](../../../docs/supervised-keycloak-execution.md) while adding a database. This source-built experiment uses a friend assembly and synthetic data. The public supervised overload still rejects additional containers, executables and projects. The [coordinated replay](../README.md), API acceptance and package release remain separate.

## Run locally

Use the [shared caches and repository SDK](../../../CONTRIBUTING.md#local-verification) on macOS ARM64, local Linux ARM64 Docker Desktop at the default user socket, Python 3.9+, Node and a compatible Playwright Chromium headless shell. Preload the two [qualified images](../../../docs/supervised-keycloak-execution.md#defaults-and-constraints) and the [pinned PostgreSQL 16.16 image](../../../Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak/SupervisedPostgresDependency.cs). Set `CHROMIUM` to the absolute headless shell executable. From the repository root run

```sh
. ~/.config/developer-caches/env.sh
fixture=tests/keycloak-identity-feasibility/mixed-resource
dotnet build "$fixture/host/MixedHost.csproj" -c Release
dotnet build "$fixture/database/Database.csproj" -c Release
dotnet build "$fixture/seed/MixedSeed.csproj" -c Release
dotnet build "$fixture/web/MixedWeb.csproj" -c Release
npm install --prefix "$fixture/host/bin/browser" --ignore-scripts --no-save --no-audit --no-fund playwright@1.65.1
python3 -B "$fixture/replay.py" all --engine "$CHROMIUM"
```

The [driver](replay.py) prints its new private proof directory under `host/bin`. Keep that directory private. A successful scenario records host diagnostics, lifecycle milestones and stopped-state observations. The [Chromium driver](../supervised-browser.mjs) also writes a sanitized receipt for each browser journey. Omitting `--engine` exercises lifecycle checks only. Run `reject`, `restart`, `controls`, `uncertain` or `loss` separately to isolate a failure. See the [web checks](web/README.md#focused-checks) and [adapter tests](../../../Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak.Tests/SupervisedPostgresDependencyTests.cs) for focused regressions.

## Execution and boundaries

The baseline `reject` case adds a PostgreSQL container to the regular supervised graph. The original [preparation check](https://github.com/forge-trust/AppSurface/blob/45f124e07a4efbe8815a88483b32678108ed1c7d/Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak/AppSurfaceKeycloakSupervisedRun.cs#L385-L395) produces `ASKEYC028` before leasing, staging or launching anything. A graph-only wait cannot gate containers that Aspire never launches. Letting Aspire run arbitrary migration projects would also reintroduce the [descendant shutdown problem](../../../docs/plans/issue-888-keycloak-identity-readiness.md). Supervising PostgreSQL inside the identity namespace would require a new database image, launcher and recovery profile in the adapter.

The [compiled AppHost](host/Program.cs) instead calls the internal `ComposePostgres()` once after registering migration, identity seed, mapping and web in order. It requires confidential mode and a named test volume. The [dependency](../../../Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak/SupervisedPostgresDependency.cs) adds exactly one session container to the allowed resource identities. DCP starts and removes that server. The Keycloak supervisor starts the existing anchor, server, readiness worker and four declared workloads. It never stops a database by name or removes database volumes.

1. The owner acquires the existing daemon-and-Keycloak-volume lease. The host uses a fresh random volume name and keeps it, the lease root, credentials, ports and issuer stable across restarts. PostgreSQL uses a distinct data volume ending in `-pg`. Each owner gets a new socket volume. The host refuses an attached database volume.
2. PostgreSQL initializes concurrently with Keycloak. Both the Aspire running state and Docker health of the final postmaster are required within 45 seconds of entering the database gate. The temporary initialization server cannot pass the PID 1 check. The [migration](database/README.md) waits for this gate and the verified realm worker. Serializing these steps reuses the supervisor's existing finite exit checks. The supervisor checks the same database before each subsequent launch and during monitoring.
3. The [identity seed](seed/README.md) requires worker success and has no database mount. The mapping step consumes its run-bound receipt. This fixture intentionally permits just one issuer and subject for `mixed-resource-app-user`. A different identity cannot replace that account. The [independent observer](../managed-seed-readback.py) compares managed state before the first workload and after mapping. Only successful exits and unchanged state release [web](web/README.md). Authenticated state and the proof page require live lookup by validated issuer and subject.
4. Startup credentials travel on private stdin and through typed secret parameters. The migration and mapping receive the same two database bindings. Only PostgreSQL sees its bootstrap file, readable by its UID under the host's owner-only directory. Only web receives the separate reader directory. Socket consumers mount the Unix socket volume read-only. The server disables TCP and requires local SCRAM. No database connection string, host port, password argument or ordinary password environment setting is necessary. Web retains the [sealed OIDC handoff](../../../docs/supervised-keycloak-execution.md#defaults-and-constraints) and has no Aspire package.

## Controls and recovery

| Scenario | protects | fails_when | no_claim |
| --- | --- | --- | --- |
| `reject` | Default fail-closed graph | A plain additional container passes preparation | General extra-resource support |
| `restart` with Chromium | Fresh and repeat migration, confidential exchange, mapping and logout | Volume identity, subject, managed fields or browser assertions differ, or the original mapping is missing before web starts | Published-package acceptance |
| `controls` | SQL division by zero, cancellation and timeout of a connected migration, and an injected seed failure block web | The expected fault receipt is absent, web creation is attempted, diagnostics leak an input, or verified cleanup fails | Broad database fault tolerance |
| `uncertain` | Injected unverifiable stop retains private inputs and marker | A normal restart is admitted or verification starts workloads | Permission to force cleanup |
| `loss` | Live contention, abrupt owner loss, fenced stop and guarded recovery | Contender stages, ingress remains live, database stays attached or recovered restart fails | Recovery of altered or unrelated volumes |

The normal per-step timeout is 30 seconds. The timeout control uses three seconds against a longer SQL sleep. A failed step reports `ASKEYC031`, timeout or startup cancellation reports `ASKEYC032`, an uncertain stop reports `ASKEYC034`. The supervisor's single 30-second shutdown budget includes the workload fence, Aspire stop, database detachment, stopped inventory and cleanup. A separate [guarded recovery](../../../docs/supervised-keycloak-execution.md#shutdown-and-guarded-recovery) verifies the unchanged owner and clears only its marker. The driver checks the exact database and socket inventory and requires DCP detachment before recovery. It removes only verified stopped test containers and detached test volumes after successful checks. On failure preserve the printed directory, marker and resources. Investigate the owning DCP session before retrying. Never clear a marker by hand or point this fixture at existing application data.
