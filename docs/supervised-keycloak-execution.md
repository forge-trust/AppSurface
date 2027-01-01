# Supervised local Keycloak execution candidate

This page describes the current local candidate for running a required seed and one web workload with AppSurface Keycloak. The candidate entry point is the normal `AddAppSurfaceKeycloak` overload with typed credentials and `SupervisedExecution`; it is not a publication or supported-platform declaration. Both `ForgeTrust.AppSurface.Auth.Keycloak` and `ForgeTrust.AppSurface.Auth.Aspire.Keycloak` remain publication-held pending explicit coordinated release authorization. No real downstream consumer adoption, external identity-provider/broker adoption, or tunnel adoption is established by this profile.

The [approved #888 plan](plans/issue-888-keycloak-identity-readiness.md) records the supervised-boundary decision, reviewer concerns, and acceptance gates. Its [feasibility results](plans/issue-888-keycloak-identity-readiness.md#feasibility-results) give the source commit, measured outcomes, and retained evidence.

## Candidate boundary

The current profile is specifically a **macOS ARM64 AppHost with a Linux ARM64 Docker environment**. The .NET runtime and Keycloak images are digest-pinned. Other host operating systems, host architectures, Docker architectures, remote daemons, and image revisions are outside this candidate’s qualification boundary. A source-level macOS check does not establish ARM64 support by itself.

Treat this as a provisional qualification profile for this supervised fixture only. It does not change the existing local default policy or qualify legacy registration paths. The default remains the disposable public-client local proof; confidential identity, persistent volume ownership, required identity seeding, or supervised composition must be selected explicitly. The [Auth adoption ladder](../start-here/auth-adoption-ladder.md) helps choose between this candidate, DevAuth, Auth.Testing, and host-configured OIDC.

Aspire still has explicit-start resource handles for Keycloak readiness, seed completion, and web diagnostics. The package publishes their observed states into the Aspire resource graph. It creates and supervises the actual containers through the selected local Docker socket; DCP is not the executor for these workloads. The placeholder executable resources are handles for ordering and observation, not commands for DCP to launch as the workload.

The profile supports public PKCE and confidential Keycloak clients. Set `RequireIdentitySeed = true` and clear package-provisioned seeded users. Register one or more finite required seed workloads ahead of exactly one web workload. The implementation permits at most eight seed/web workload handles in total. Use the typed supervised overload and keep extra host `ProjectResource`, container, and executable workloads out of this AppHost.

## Register and run

The supervised overload is declared on [`AppSurfaceKeycloakHostingExtensions`](../Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak/AppSurfaceKeycloakHostingExtensions.cs):

```csharp
AddAppSurfaceKeycloak(
    string name,
    IResourceBuilder<ParameterResource> adminUsername,
    IResourceBuilder<ParameterResource> adminPassword,
    AppSurfaceKeycloakCredentialBindings credentials,
    Action<AppSurfaceKeycloakOptions> configure)
```

It returns the ordinary [`AppSurfaceKeycloakResource`](../Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak/AppSurfaceKeycloakResource.cs). Its `SupervisedRun` property exposes the `AppSurfaceKeycloakSupervisedRun` helper for this candidate. Registration snapshots declarations and typed parameter identities; it does not resolve credential values or create run directories, imports, containers, or volumes. Credential values are resolved only after the run has acquired its owner lease.

Use `RealmReady()` for the supervised reconciliation completion gate. The legacy `Readiness` and `RealmImportFile` properties throw `InvalidOperationException` on a supervised resource because that mode manages the realm through reconciliation.
Keep the [dedicated worker payload](../Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak/README.md#realm-ready-worker-package-payload)
with the AppHost output when using a package or project reference. Supervised startup stages that worker directory
for the owner fence and reconciliation containers.

This example assumes `builder`, `payloadDirectory`, and `volumeName` are supplied by the local AppHost. The payload directory must contain the complete portable publish closure for both assemblies. The seed and web arguments shown are nonsecret paths understood by those consumer programs.

```csharp
using System.Collections.Immutable;
using Aspire.Hosting.ApplicationModel;
using ForgeTrust.AppSurface.Auth.Aspire.Keycloak;
using ForgeTrust.AppSurface.Auth.Keycloak;

var adminUsername = builder.AddParameter("keycloak-admin-user", "local-admin");
var adminPassword = builder.AddParameter("keycloak-admin-password", secret: true);
var clientSecret = builder.AddParameter("keycloak-client-secret", secret: true);
var seedPassword = builder.AddParameter("fixture-user-password", secret: true);

var execution = new AppSurfaceKeycloakSupervisedOptions();
var keycloak = builder.AddAppSurfaceKeycloak(
    "identity",
    adminUsername,
    adminPassword,
    new AppSurfaceKeycloakCredentialBindings { ClientSecret = clientSecret },
    options =>
    {
        options.Realm = "local-proof";
        options.ClientId = "local-web";
        options.ClientMode = KeycloakClientMode.Confidential;
        options.RequireIdentitySeed = true;
        options.SeededUsers.Clear();
        options.PersistentVolumeName = volumeName;
        options.SupervisedExecution = execution;
    });

var run = keycloak.SupervisedRun!;
run.WithPublicInputs(new Dictionary<string, string>
{
    ["FixtureLabel"] = "local"
});

run.WithSeed(new AppSurfaceKeycloakSupervisedWorkload(
    "identity-seed", payloadDirectory, "IdentitySeed.dll",
    ["/proof/public/config.json", "/proof/private/input.json"])
{
    PrivateInputs = new Dictionary<string, IResourceBuilder<ParameterResource>>
    {
        ["AdminUsername"] = adminUsername,
        ["AdminPassword"] = adminPassword,
        ["UserPassword"] = seedPassword
    }.ToImmutableDictionary()
});

run.WithWeb(new AppSurfaceKeycloakSupervisedWorkload(
    "web-proof", payloadDirectory, "WebProof.dll",
    ["/proof/public/config.json"]));

var app = builder.Build();
var result = await run.RunAsync(app, cancellationToken);
return result.ExitCode;
```

`WithPublicInputs`, `WithSeed`, and `WithWeb` return the supervised helper or an Aspire executable resource handle. Register all inputs and workloads before the AppHost starts. `WithSeed` adds a required finite workload to the completion chain; each seed must exit successfully before the next starts. `WithWeb` adds the single web workload after the last seed. The web receives public configuration and the public certificate/reference files, but it cannot receive `PrivateInputs`. Seed credentials belong in same-AppHost typed parameter bindings, never in public inputs, command arguments, or ordinary environment settings. Keep `Environment` values nonsecret as well.

Call `RunAsync` with the `DistributedApplication` built from the same builder and return its `ExitCode` from the AppHost entry point. It starts the app and remains active until cancellation, host shutdown, or a required failure. It then owns teardown and returns a process-level result. Do not replace this call with `app.RunAsync()` when the caller needs the supervised teardown result. `ActiveRetained` is true when this run's marker remains or its absence cannot be verified after a reservation attempt. `OwnerId` identifies the run. Guarded recovery also requires the matching owner marker and stopped-state proof.

Poll the supervised run's `DiagnosticCode` for readiness. It reports `Pending` through startup, `Ready` after startup succeeds, or the first latched failure code. Once `RunAsync` finishes, it reports the terminal result code.

## Compose a PostgreSQL application

Use [WithPostgres](../Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak/AppSurfaceKeycloakSupervisedRun.cs) once in place of the preceding `WithSeed` and `WithWeb` calls. This profile requires a confidential client, `RequireIdentitySeed`, empty `SeededUsers` and an explicit `PersistentVolumeName` for Keycloak. The default isolated path still works for either client mode. The [compiled example](https://github.com/forge-trust/AppSurface/blob/main/tests/keycloak-identity-feasibility/mixed-resource/host/Program.cs) uses the public API in Release.

Supply four [portable workloads](#defaults-and-constraints) and two separate same-builder secret parameters. Select creation **only** on deliberate first use. Save the creating run's `OwnerId` in durable application settings **before** calling `RunAsync`. Startup can fail after the volume has been created. Keep the original ID across all restarts. If it is missing or a first attempt was interrupted, stop and investigate [ownership and recovery](#shutdown-and-guarded-recovery) before proceeding.

```csharp
var data = initializeNewDatabase
    ? AppSurfaceKeycloakPostgresVolume.Create("portal-dev-data")
    : AppSurfaceKeycloakPostgresVolume.Reuse("portal-dev-data", originalCreatorOwnerId);
run.WithPostgres(new()
{
    DatabaseName = "school_portal",
    DataVolume = data,
    DatabasePassword = builder.AddParameter("database-owner", secret: true),
    ReaderPassword = builder.AddParameter("database-reader", secret: true),
    Migration = migration,
    IdentitySeed = identitySeed,
    SubjectMapping = subjectMapping,
    Web = web
});
return (await run.RunAsync(builder.Build(), cancellationToken)).ExitCode;
```

The [declaration](../Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak/AppSurfaceKeycloakSupervisedPostgres.cs) requires an application database name of 1–63 lowercase ASCII letters, digits or underscores beginning with a letter. `postgres`, `template0` and `template1` are reserved. Use distinct physical volume names (2–128 Docker name characters) and unique workload names. The adapter reserves `app-postgres` for the single Aspire session container. Preload [PostgreSQL 16.16 at the exact digest](../Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak/SupervisedPostgresDependency.cs) on the same local daemon used by Aspire and the supervisor. Pulling, persistent server processes, custom images, external endpoints and additional graph resources beyond parameters are excluded.

### Move an existing project-based AppHost

Select a separate supervised profile **before** composing the existing resource graph. Keep the old profile for ordinary development until the application proves its data migration and new connection policy. The adapter does not run host project processes or infer a role from a project name, a reference or a wait annotation.

| Existing responsibility | Explicit supervised equivalent |
| --- | --- |
| Profile selects web and recursively adds dependencies | Select this complete group. Omit the old server, database, migration, seed and web registrations from this branch. |
| Persistent Aspire PostgreSQL server and `PostgresDatabaseResource` | Carry the logical application database name into `DatabaseName`. Use a separate dedicated volume. DCP starts a session server for each run. |
| Migration project that waits for the database | Publish the framework-dependent project and declare its output, DLL and nonsecret switches as `Migration`. Provision the application login and minimum grants in that migration. |
| Realm reconciliation and founder setup | Leave [managed realm state](../Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak/README.md#identity-credential-bindings) to the packaged worker. Put application-specific identity work in `IdentitySeed`, then validate its issuer, subject and run id and bind the existing account in `SubjectMapping`. Reject conflicting rows. |
| Web project with a connection reference and completion waits | Supply a portable `Web` payload. Build a local socket connection in memory using the application login. Keep [OIDC](../Auth/ForgeTrust.AppSurface.Auth.AspNetCore.Oidc/README.md) and data access in the runtime, with no Aspire dependency. |

**Existing data requires an application decision.** `Create` refuses existing volumes. `Reuse` requires the original creation label binding the creator, Keycloak volume, PostgreSQL volume and database name. Missing, unrelated, attached or unlabelled volumes fail preparation. The label identifies a local test volume under a trusted daemon. It cannot authenticate a backup, detect edits within the database, or authorize importing a legacy data directory. Leave existing data untouched. If preservation is required, stay on the old profile until a reviewed logical export, restore to separate storage, role conversion and account verification have been arranged by the consumer. The [downstream migration](https://github.com/forge-trust/skoolit/issues/608) owns these choices.

### Ordering and private connections

The supervisor waits for the [realm worker](../Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak/README.md#realm-ready-worker-package-payload) to exit zero. It then requires both Aspire running state and healthy final postmaster within 45 seconds. Once the expected server is attached and healthy, the supervisor checks the prepared volume identity again. A missing or replaced volume blocks migration, even if Docker created a healthy new database under the same name. Migration, identity seed and subject mapping each have the configured `LocalSeedTimeout` and must exit zero in that order before web. Health is checked before every launch and during monitoring. Startup failure or cancellation prevents dependent launches. Loss after readiness fails the run.

| Consumer | Access |
| --- | --- |
| PostgreSQL | Password file for bootstrap, explicit `POSTGRES_DB`, SCRAM over Unix socket only, no TCP listener or published port. Keep the owner password stable on reuse. |
| Migration and subject mapping | Adapter-supplied `DatabasePassword` and `ReaderPassword` in `/proof/private/input.json`. Connect as `postgres` on `/var/run/postgresql`, port 5432, using adapter-supplied `PGDATABASE`. |
| Identity seed | Its own typed `PrivateInputs` only. No socket. Write a run-bound, nonsecret receipt in `/proof/state` for the mapping step. |
| Web | Same socket and `PGDATABASE`, reader password in `/proof/database/password`, read-only shared state and the normal sealed client handoff. The application selects the login and privileges. |

Use distinct identity, database and reader credentials. Keep credentials out of arguments, environment, public configuration, shared receipts and logs. Only the identity seed may declare private inputs. The [example migration and mapping](https://github.com/forge-trust/AppSurface/blob/main/tests/keycloak-identity-feasibility/mixed-resource/database/README.md) illustrate an application-owned schema and receipt format. The supervisor enforces sequencing and successful exit. It cannot verify arbitrary application SQL or identity semantics.

## Defaults and constraints

[`AppSurfaceKeycloakSupervisedOptions`](../Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak/AppSurfaceKeycloakSupervisedOptions.cs) supplies these defaults:

| Option | Default | Constraint or purpose |
| --- | --- | --- |
| `LeaseRoot` | `LocalApplicationData/AppSurface/Keycloak/leases` | Shared private owner state. Keep the resolved path stable across sibling worktrees and recovery attempts. |
| `RunRoot` | `Path.GetTempPath()/appsurface-keycloak-runs` | Private parent for per-owner directories at `RunRoot/OwnerId`. Keep it stable across worktrees and recovery attempts. |
| `DockerEndpoint` | `unix://<UserProfile>/.docker/run/docker.sock` | Local Unix socket. The candidate accepts this user socket or `unix:///var/run/docker.sock`; it does not accept an arbitrary remote endpoint. |
| `RuntimeImage` | `mcr.microsoft.com/dotnet/sdk@sha256:de4fe90a98845d75910b9769662465c84de1a934665c431279d1382b2bddc02b` | Pinned Linux ARM64 runtime image. |
| `KeycloakImage` | `quay.io/keycloak/keycloak@sha256:831330513f55695572286e521f94fcd3c7e285250ed5b848090265a33192f669` | Pinned Keycloak image for this profile. |
| `TransportReadyTimeout` | 120 seconds | Must be greater than zero and at most 10 minutes. |
| `LocalSeedTimeout` | 120 seconds per seed | Must be greater than zero and at most 10 minutes. |

Both paths must be fully qualified and cannot contain control characters or commas. Both image references must use a lowercase 64-character SHA-256 digest. For an invalid path, image, or timeout, the `ASKEYC027` diagnostic names the execution option and describes the accepted format or range. The Docker endpoint, lease root, run root, image digests, and exact physical volume name are part of the owner/recovery context; keep them unchanged when recovering a retained owner.

Registration uses the same `ASKEYC027` code for an unsupported resource name, seed declaration, issuer, or supervised theme mount. Use the setting named in the diagnostic to correct the configuration. The message omits the supplied value.

Before reserving persistent ownership, startup verifies that both pinned images are available on the selected local daemon. Load a missing pinned image into that daemon before retrying; launch still checks the image identity again when each container is created.

Reconciliation has a 120-second execution budget that also limits retry admission. The adapter allows five
additional seconds for receipt publication and process exit. The worker requires a nonblank realm ID before
client reconciliation and verifies the selected realm and client IDs during final readback. After an uncertain
realm create, only confirmed absence permits a retry. After an uncertain update, readback must identify the
selected realm before the worker can confirm the write or retry it. Inspect the realm before retrying an
`UnknownWriteOutcome`. After the worker and each required seed, the adapter requires an exited container with
zero PID and exit code zero before starting the next workload.

The worker sets `result.ManagedDigest` after successful effective readback and the login challenge. The value is the
lowercase SHA-256 of the UTF-8 JSON desired declaration with `AllowPublicDowngrade` cleared. A failed reconciliation
result has a null digest.

A configured worker result reports `reconciliationSeconds` for the reconciliation call alone. A worker boundary
failure reports `workerExecutionSeconds` from the start of the configured command through failure detection, including
input qualification and credential resolution. Each receipt keeps `elapsedSeconds` as an alias for its named
duration. The acceptance replay applies its 30-second reconciliation limit to `reconciliationSeconds` and reads
`elapsedSeconds` from older result receipts.

The worker writes each complete receipt to a new file in the receipt directory, then replaces the destination
entry. An existing receipt remains readable until publication, and a final symlink is replaced without writing
to its target.

The worker opens protected inputs without following a final symlink. It checks the opened file and reads the
bounded JSON from that same handle, so replacing a pathname cannot redirect the read after qualification.

Each [`AppSurfaceKeycloakSupervisedWorkload`](../Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak/AppSurfaceKeycloakSupervisedOptions.cs) uses an absolute payload directory and a simple `.dll` assembly filename. Payload files are copied after ownership acquisition; symlinks/reparse points are rejected and the copy is bounded to 4,096 entries. Arguments are nonsecret, bounded to 32 entries, and each must be at most 4,096 characters. Nonsecret environment has bounded names and values. Workload names must be unique lowercase Docker-style names from 3 to 63 characters. `PrivateInputs` are typed parameters from the same AppHost; secret parameters must be secret, except the same registered admin username may be bound under `AdminUsername`. The admin username is limited to 256 UTF-16 code units. Passwords and secret values retain the 4,096-code-unit limit, including workload private inputs.

Registration captures one workload snapshot. Staging and launch use that snapshot and the paths derived from its
name and role for the payload, private inputs, and state mount permissions.

`WithSeed` and `WithWeb` reject the reserved names `anchor`, `keycloak`, `worker`, `observation`, `initialization`, `initialize`, and `observe-` followed by a 32-digit hexadecimal GUID. These names belong to package-owned containers or their recorded roles. Use a workload-specific name such as `required-seed` or `app-web`.

The adapter sets `NUGET_PACKAGES` to the read-only empty cache mount and `HOME` to a directory under the container's temporary filesystem. `WithSeed` and `WithWeb` reserve those exact environment keys. Before creating a workload container, the adapter checks arguments and environment names and values for resolved secrets. Use a different key for consumer-specific settings and private typed bindings for credentials.

`WithPublicInputs` accepts at most 32 string fields, with keys up to 128 characters and values up to 4,096 characters. Startup compares consumer keys with generated identity, path, and transport fields case-insensitively and rejects collisions before contacting Docker or reserving ownership. The owner resolves and validates bindings, then checks public keys and values for resolved secrets, including seed-only secrets, before writing credential files. The public document uses the same consumer snapshot that passed screening. Keep arbitrary consumer text free of secrets as well.

The required seed and secret administrator password apply to both client modes. For `Public`, leave `ClientSecret` unset in the typed bindings. The generated public workload configuration has `ClientMode` set to `"Public"` and `ReferencePath` set to null. Configure the web OIDC handler for PKCE without a client secret. For `Confidential`, supply a same-AppHost typed client-secret parameter. The configuration has `ClientMode` set to `"Confidential"` and a nonsecret `ReferencePath` to the sealed credential reference shared by the worker and web. In either mode, enabled identity-provider aliases require exactly matching same-AppHost typed secret bindings.

The registration overload is allowed only during Aspire `Run` in `Development`, `Test`, or `Testing` by default. Additional local environment names must be explicitly configured. This is a local proof path; it is not a production host or unattended deployment mode.

Required seeds must preserve the generic realm, client, mapper and broker settings established by the readiness
worker. Consumer acceptance can compare those settings after the seeds and before releasing the web workload.
The normal adapter fixture exercises that comparison against Keycloak's Admin API using a separate read-only
observer. The proof measures state at those two points and does not grant authority to repair seed changes.
The acceptance fixtures exercise this ordering on loopback with a neutral public client and a confidential
Skoolit configuration.

To rehearse a reviewed 26.8.4 server, call [`UseBrandedImage`](https://github.com/forge-trust/AppSurface/blob/main/tests/keycloak-identity-feasibility/branded-image/README.md#register-through-the-public-adapter)
on the supervised options before registration. Supply the approved profile, live captured plan, inspection and
two-class repair result. Only the reviewed launcher receives the three derived public links. Use a matching
login theme and baseline and separate approval for existing test data. Live qualification remains pending.

Treat earlier approvals as history. A 26.8.2 inspection cannot authorize a 26.8.4 launch. Review the new
source, template and [runtime policies](../Auth/ForgeTrust.AppSurface.Auth.Keycloak/docs/alpine-runtime.md)
for each platform. Preserve the accepted receipt and package version floors when updating an existing scope.
The separate stock 26.7.2 fixture and the retired 26.8.2 image fall within the affected range of
[CVE-2026-127227](https://github.com/advisories/GHSA-rhfc-r2wr-85hh). Keep them out of real brokered sign-ins.

## Legacy volume migration

Reusing the volume preserves the database. Ordinary startup still rejects unmarked same-name mappers and
brokers. See [existing local realm adoption](../Auth/ForgeTrust.AppSurface.Auth.Keycloak/docs/realm-adoption.md)
for the separate internal proof, review requirements and recovery procedure. The supervised worker has no
automatic adoption mode.

The supervised typed overload supports `UsePersistentDataVolume = true` with no explicit name only when the exact
volume produced by Aspire's `WithDataVolume()` naming logic already exists. Aspire includes the AppHost path in
that name. Check the old app's exact volume before moving the AppHost. If the generated volume cannot be established,
startup fails with `ASKEYC028` before bootstrap or credential resolution. Set `PersistentVolumeName` to the existing
name to keep it after a move. Set a new explicit name when you intend to create a volume. Both paths use the same
daemon-and-volume lease. Keep persistent data and use [guarded recovery](#shutdown-and-guarded-recovery) for a retained owner.
Explicit volume names must be 2–128 characters long and start with an ASCII letter or digit. The remaining characters may
also include periods, underscores, and hyphens.

For the pinned Keycloak 26.7.2 image, a read-only observer checks the volume root and the existing H2 data
file under the volume lease. The adapter uses `1000:0` when the root and database have that owner, or when
the root has that owner and the database is absent. The volume root can have the image’s UID even when the
host UID created the database. That case uses the host UID so Keycloak can reopen the existing data file.
The adapter leaves existing ownership and modes on disk alone. Only Keycloak
receives the read-only server input mount. Its files are readable by the container UID, and an owner-only
host run directory protects them on the host. The active record binds this server identity before create so
that normal stop and guarded recovery verify the same identity. The caller must supply the existing realm's
working typed administrator credentials. This path applies to the qualified pinned image and root ownership
pair. See the [volume-root identity contract](local-keycloak-volume-identity.md).

Docker can acknowledge creation of a same-named volume that appeared after preflight. The adapter labels a
new Keycloak volume with `appsurface.volume-creator` and requires the current run ID on inspection before
and after observing its root. An unverified creation stops before initialization. The label stays on the
volume and grants no authority for later reuse.

For a newly created volume, the adapter passes the [recorded root identity](local-keycloak-volume-identity.md)
from the read-only observer to the writable initializer. The initializer checks the mounted root against
that identity before changing its owner or permissions and checks the identity again after the writes.
A mismatch stops startup before Keycloak launches. The initializer and observer both require Docker's
successful wait result to agree with a final inspect of the exact helper showing an exited container,
zero PID, and exit code zero. A normal run removes the helper's entry
from the active marker after Docker acknowledges removal. Unconfirmed removal keeps the entry available for verification.

## Local theme edits and approved HTTPS issuers

To try a live theme, set [`LoginTheme`](../Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak/AppSurfaceKeycloakThemeOptions.cs)
to a live source with `Platform = "linux/arm64"` and the supervised Keycloak image's exact repository and
digest. Registration validates the source and the image pin together. To check the configuration before
registration, call [`AppSurfaceKeycloakOptions.Validate()`](../Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak/AppSurfaceKeycloakOptions.cs)
with both `LoginTheme` and `SupervisedExecution` configured. The standalone theme `Validate()` method and
`AppSurfaceKeycloakThemeBuildContract.Create()` require `linux/amd64` for
[exact-image release qualification](../Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak/README.md#theme-quickstart).

The adapter mounts the source read-only and disables Keycloak's theme template, theme, and static-resource caches.
The source remains editable on the host during the run. The initial manifest digest identifies the source snapshot
validated at registration.

For a public-looking local OIDC authority, add its exact HTTPS origin to `ApprovedHttpsOrigins`, set `Authority`
to its `/realms/<realm>` URI, and declare the corresponding exact callback, signed-out callback, and web origins.
Keycloak advertises the configured browser issuer. The reconciler and administrator probes use the owned
`https://localhost:<KeycloakPort>` transport with the generated leaf pin. Configure the web workload and browser
with the local route and trust needed to reach the exact issuer. Origin approval is a URI declaration and supplies
neither a route nor a trust certificate.

## Shutdown and guarded recovery

Normal shutdown through `RunAsync` starts one fixed **30-second shared deadline** before requesting workflow cancellation. The same deadline covers cancellation callbacks, closing the heartbeat connection, fencing the namespace, verifying stopped ownership and volume identity, removing verified stopped containers and private inputs, and clearing the active marker last. Cleanup requires verified stopped state. If cancellation or the workflow is still settling when the deadline expires, shutdown fails and the lease stays held until that work settles, with the active marker retained.

Aspire host stop and disposal share that deadline. Disposal starts only after the host stop call finishes. If the host sequence is still running at the deadline, `RunAsync` fails without clearing the active marker or cleaning up the owned containers and private inputs.

The adapter verifies the active marker's file identity and exact bytes after the stopped observation and before dispatching each container or private-directory removal. A mismatch fails shutdown with `ASKEYC034` and preserves the marker and remaining inputs.

Private-directory cleanup checks the deadline before listing the directories and before each deletion. A synchronous filesystem call already in progress can outlast the timer. The owner lease stays held through the call, and an overrun fails shutdown with the active marker retained.

The adapter creates each owner-specific run directory exclusively. A path that already exists stays intact. If the directory acquired by the current run is replaced before cleanup, shutdown fails with `ASKEYC034` and retains the active marker for inspection.

The AppHost preserves the first failure reported before shutdown begins. Caller cancellation during preparation returns `ASKEYC032` after verified cleanup. If owned shutdown cannot be verified, `RunAsync` returns `ASKEYC034` in place of the earlier failure code.

The terminal error log includes `First failure phase` to distinguish transport readiness, realm reconciliation, required seed execution, web startup, and monitoring. Preparation, owner fencing, and AppHost failures have their own phase labels. A shutdown failure with no earlier failure reports `Shutdown`. The log uses fixed labels and omits supplied values and raw exception details.

The candidate now binds the anchor to one AppHost-owned TCP heartbeat connection, published only on an exact
loopback port. A nonsecret listener-ready file precedes connection setup. The initial accept plus exact GUID frame
share an eight-second deadline, and no second owner connection is accepted. A confidential anchor publishes the
sealed capture before acknowledging. A public anchor runs the same fence without a client input mount or credential
reference. AppHost records `OwnerFenceEstablished` only after receiving the acknowledgement. It sends a
33-byte run-id frame every second. EOF, invalid frames or a missing frame for eight seconds causes the anchor to exit,
which terminates members of its PID namespace, including detached session children. A twelve-second initial timer
covers pre-acknowledgement capture/publication; an atomic transition arbitrates timer expiry versus protocol handoff.
These bounds start at worker entry/listener setup; the external proof measures whole namespace stop from AppHost loss.
A retained marker can coexist with running containers; verify their state before recovery.

The rendered container command, including generated options and environment entries, must fit 128 arguments and
64 KiB of UTF-8 argument text. The AppHost validates the command locally before persisting `LaunchUncertain` and
dispatching it to Docker. It clears the flag only after an acknowledged response and a successful marker update.
An interrupted response or failed marker update leaves the AppHost using the prior
committed ownership snapshot. When Docker has returned an anchor ID, the AppHost can use that exact ID to fence the
anchor while its marker update is pending. A pending anchor ID blocks cleanup until it is committed. Neither controlled
cleanup nor recovery clears a launch-uncertain reservation from an instantaneous absent/stopped census because the
daemon-side operation may still commit later. Marker schema 3 also
requires the established owner fence when an anchor is recorded; historical schemas are rejected conservatively.
The [branded fixture](https://github.com/forge-trust/AppSurface/blob/main/tests/keycloak-identity-feasibility/branded-image/README.md#image-and-launch-handoff)
switches to schema 4 when it records a branded server intent. Recovery then requires the wrapper and public link
digest. Isolated stock runs stay on schema 3. [PostgreSQL composition](#compose-a-postgresql-application)
records schema 5 at the end of staging and keeps any branded launch evidence. Readers that do not recognize a
schema must refuse to clear it. DCP stops PostgreSQL inside the same 30-second deadline. Cleanup and guarded
recovery require the original labelled volume identity, no remaining database attachments and no foreign socket
consumers. If the host stopped between container creation and recording its ID, recovery accepts the ID resolved by exact name only after verifying the owner, execution profile, socket mount and stopped state. The supervisor never removes the database or socket volume and never kills an attached server.
Each run can leave a named socket volume (`mixed-socket-<OwnerId>`). The owner can retire that exact temporary
volume only after verifying a clean stop, its original identity and zero attachments. Preserve it on uncertainty.
If DCP is still attached after host loss, investigate the owning session before attempting recovery. Use the
failed run's owner id for recovery and the original creator id for subsequent database reuse.
Unknown in-flight operations and unsupported failure windows retain state for further investigation rather than
granting a manual clear or replay. The no-reconnect heartbeat assumes the qualified host and daemon; it is not
an authentication mechanism against either principal or protection from a frozen/failed Docker VM.

If stop, inventory, volume identity, cleanup, or the deadline is uncertain, `RunAsync` returns nonzero and retains the active marker. Do not delete that marker or its lock files by hand. The retained record blocks another run from taking the same owner key. On a persistent-volume run, the exact Docker volume name and returned `OwnerId` are inputs to guarded recovery.

An interruption while creating a new persistent volume can leave the reservation without a recorded volume identity, even if Docker created the volume. Guarded recovery requires both the recorded identity and completed staging. An incomplete reservation stays active and requires owner investigation.

Run [`AppSurfaceKeycloakSupervisedRun.VerifyStoppedAndClearAsync`](../Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak/AppSurfaceKeycloakSupervisedRun.cs) in a separate recovery-only branch **before creating the normal Aspire builder or registering resources**:

```csharp
var recovery = await AppSurfaceKeycloakSupervisedRun.VerifyStoppedAndClearAsync(
    execution,
    exactRecordedVolumeName,
    exactExpectedOwnerId,
    cancellationToken);

if (recovery.Kind != "RecoveryOnlyCompleted" || recovery.WorkloadsStarted || !recovery.Cleared)
    return 1;

return 0; // Exit. Remove the one-shot recovery request before a normal run.
```

The call needs the same Docker socket, shared `LeaseRoot`, stable `RunRoot`, pinned `RuntimeImage`, exact physical volume
name, and exact expected owner ID as the retained record. These settings can be validated independently of
`KeycloakImage`, `TransportReadyTimeout`, and `LocalSeedTimeout`, which apply to normal startup. The run directory must
still pass private-directory validation. Recovery validates the recorded AppHost process incarnation and container
roster before observing the volume. Expected verification refusals report `AppSurfaceKeycloakException` with
code `ASKEYC033` and a safe reason in the message, such as `VolumeChanged` or `MarkerChanged`.

Recovery has its own bounded 30-second verification-and-clear attempt. It does not resolve admin, client, provider,
or seed credentials and it never continues into ordinary startup. Its success result has `Kind == "RecoveryOnlyCompleted"`,
`WorkloadsStarted == false`, and `Cleared == true`. A stale request, identity mismatch, unavailable inventory, cancellation,
or timeout fails without authorizing a clear. Caller cancellation and recovery deadline expiry retain their cancellation
or timeout exceptions.

Recovery performs metadata-only Docker inventory and may launch a short-lived package observer container to read the mounted persistent-volume root stamp. That observer uses a read-only mount at `/volume`; the [`volume-root identity contract`](local-keycloak-volume-identity.md) describes the `statx` stamp and its caller-side requirements. Recovery does **not** issue application/workload `start`, `stop`, or `kill` operations. If observation cannot establish the exact stopped owner and unchanged volume identity, it leaves the marker active. Recovery clears only the marker after verification; it is not a general stale-container cleanup or data-reset command, and it cannot stop containers still running after an unqualified failure or uncertain daemon operation.

Recovery journals the observer's launch under the held lease. The observer's successful wait must agree with a final
inspect that shows an exited container with zero PID and exit code zero. After removing that exact observer,
recovery restores the original active record bytes before comparing the observed volume identity and checking its
attachments. If observer completion is uncertain, its intent remains in the record. A missing or replaced volume
blocks clear. The lease reads the marker identity and contents from the same opened file and checks that the marker
name still refers to that file. An edit during verification or an identical-byte file replacement can invalidate
the verified record. Keep the active marker and the volume in place after a refusal.

The marker must explicitly record whether launch was uncertain. Recovery rejects missing required fields and duplicate JSON properties before observing the volume.

Marker clearance and volume availability are separate results. A fresh run checks the volume's attachments,
including stopped containers, and rejects an unexpected attachment. Retain the recorded ownership details for
diagnosing a blocked restart after recovery.

## Trust and qualification limits

The lease and Docker observations assume a trusted same-user account, host root/administrators, and selected Docker daemon. They are not isolation from those principals. Process, container, mount, and metadata checks are bounded observations of a changing local system; they cannot revoke a value already read or prevent a trusted principal from changing state after an observation. The volume-root stamp is supporting replacement evidence, not a clock-derived generation label or anti-root guarantee. It must be combined with exact daemon, volume, mountpoint, read-only observer mount, and lease checks.

This remains a local candidate only. The proof described by the linked records does not authorize package publication or establish actual Skoolit adoption. The legacy `AddAppSurfaceKeycloak` paths and their existing host-owned seed/resource arrangements are **not qualified by this supervised-execution proof**. Keep their evidence and behavior separate; do not transfer this candidate’s stop, recovery, or platform claims to them. See the package [README](../Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak/README.md) for the established legacy local proof and seed APIs.
