# ForgeTrust.AppSurface.Auth.Aspire.Keycloak

`ForgeTrust.AppSurface.Auth.Aspire.Keycloak` adds an AppHost-only local Keycloak proof for AppSurface OpenID Connect authentication. It builds on the official Aspire Keycloak hosting integration and keeps Keycloak, containers, and Aspire hosting dependencies out of runtime web app packages.

Use this package when you want a five-minute real OIDC login proof without signing up for SaaS, hand-configuring Keycloak, or copying fragile container setup between sample apps.

Use the [AppSurface Auth adoption ladder](../../start-here/auth-adoption-ladder.md) when deciding whether this local real-provider proof, DevAuth, OIDC, Auth.Testing, or host-owned ASP.NET Core authentication is the right rung.

Do not use this package for production Keycloak administration, tenant authority, user provisioning, social identity providers, confidential-client secret lifecycle, app-user mapping, token storage, or provider SDK abstractions. Use `ForgeTrust.AppSurface.Auth.AspNetCore.DevAuth` for fake local personas and `ForgeTrust.AppSurface.Auth.AspNetCore.Oidc` when a web host already chose its OIDC provider.

## Identity Credential Bindings

The #888 candidate declaration APIs separate [immutable identity configuration](../../docs/identity-configuration.md)
from typed execution bindings. `AppSurfaceKeycloakOptions.CreateDesiredConfiguration()` freezes client mode, exact
issuer/callback/origin declarations, mappers, Google-provider declarations and explicit removals. Snapshot creation
validates these fields without resolving credentials. The default remains a public client with loopback callbacks.

`AppSurfaceKeycloakCredentialBindings.ClientSecret` declares the confidential client's separate secret
`IResourceBuilder<ParameterResource>`. `IdentityProviderSecrets` maps exactly the declared enabled provider aliases
to secret parameters. Each parameter must belong to the same AppHost and must differ from administrator parameters;
a provider binding must also differ from the client binding. Missing, extra, nonsecret and cross-host bindings fail
with `ASKEYC027` before value resolution. Public client mode has no client-secret binding. Neither options nor the
[web configuration projection](AppSurfaceKeycloakConfigurationProjection.cs) contains credential values.

This branch exposes these declarations through the typed public registration overload when an explicit
`SupervisedExecution` profile is supplied. It validates the bindings at registration and resolves values only after
the run owns its resources. The ordinary overload remains the public-client baseline and does not enable configured
reconciliation. This is still a candidate pending the separate acceptance, API commitment, publication, and downstream
adoption gates recorded in the [approved #888 plan](../../docs/plans/issue-888-keycloak-identity-readiness.md).

The pure [credential reference](../../docs/client-credential-reference.md) describes one captured run/client identity.
Its reader has the documented macOS ARM64, expiry, filesystem and trusted-ancestor constraints. Do not replace it
with a credential in ordinary configuration or infer another platform's support from portable assembly metadata.

## Five-Minute Real Login

The focused repository proof uses a Keycloak AppHost and a paired web app:

```bash
AUTH_ASPIRE_KEYCLOAK_ENABLE_LOCAL_SEEDS=true aspire run --project examples/auth-aspire-keycloak-apphost/AuthAspireKeycloakAppHost.csproj -- local
```

The web proof listens on `http://localhost:5059`. Sign in with one of the local-only seeded users:

| User | Password | Purpose |
| --- | --- | --- |
| `admin` | `appsurface-admin-local-only` | Shows the admin AppSurface proof role. |
| `viewer` | `appsurface-viewer-local-only` | Shows the viewer AppSurface proof role. |

The generated local users include a deterministic non-deliverable email address and surname. This satisfies Keycloak's
default profile requirements, so the proof redirects directly after password sign-in instead of asking developers to
complete a profile. These fields exist only in the disposable local realm and are not runtime configuration.

Run the noninteractive proof when a local container runtime is available:

```bash
AUTH_ASPIRE_KEYCLOAK_ENABLE_LOCAL_SEEDS=true aspire run --project examples/auth-aspire-keycloak-apphost/AuthAspireKeycloakAppHost.csproj -- verify
```

## AppHost Shape

```csharp
var keycloak = builder.AddAppSurfaceKeycloak();

var web = builder.AddProject<Projects.AuthAspireKeycloakWeb>("web")
    .WithHttpEndpoint(targetPort: AppSurfaceKeycloakDefaults.WebProofPort, env: "ASPNETCORE_HTTP_PORTS");

keycloak.Configuration.ApplyTo(web)
    .WithReference(keycloak.Resource)
    .WaitFor(keycloak.Resource);
```

`AddAppSurfaceKeycloak(...)` generates a deterministic realm import, calls the official Aspire `AddKeycloak(...)` API, mounts the realm import directory with `WithRealmImport(...)`, and returns an `AppSurfaceKeycloakResource` wrapper whose `Resource` property exposes the underlying `IResourceBuilder<KeycloakResource>` for normal Aspire APIs.

The [direct realm generator](AppSurfaceKeycloakRealmGenerator.cs) produces this legacy import format for public clients.
Mapper and provider declarations, including removal lists, require [supervised reconciliation](../../docs/supervised-keycloak-execution.md).
The direct generator raises `ASKEYC001` for these declarations before producing JSON or writing a file.

## Supervised identity-readiness candidate

For a local confidential client with application data, use [WithPostgres](../../docs/supervised-keycloak-execution.md#compose-a-postgresql-application) once to declare migration, identity seed, subject mapping and web. The [compiled AppHost](https://github.com/forge-trust/AppSurface/blob/main/tests/keycloak-identity-feasibility/mixed-resource/host/Program.cs) uses an explicit application database and a dedicated PostgreSQL 16 volume. Existing host projects and unrelated containers remain outside this profile.

The local #888 candidate adds public PKCE and typed confidential-client modes with `SupervisedExecution` to the normal
`AddAppSurfaceKeycloak` entry point. Its [registration and recovery guide](../../docs/supervised-keycloak-execution.md)
explains copied container seed/web payloads, the explicit `SupervisedRun.RunAsync` lifetime, stable persistent ownership
and verification-only recovery. Recovery uses the shared ownership settings and the pinned observer runtime.
Aspire exposes completion and diagnostic handles while the package supervises Docker execution. The
[#888 feasibility results](../../docs/plans/issue-888-keycloak-identity-readiness.md#feasibility-results)
record the tested profiles and source commit, including heartbeat fencing and launch uncertainty controls.
The legacy host-project seed API has its own lifecycle contract.

For an independently reviewed 26.8.4 test image, call
[`SupervisedExecution.UseBrandedImage(review, plan, evidence, repair)`](https://github.com/forge-trust/AppSurface/blob/main/tests/keycloak-identity-feasibility/branded-image/README.md#register-through-the-public-adapter)
before registration and supply its matching Linux ARM64 login theme and upstream baseline.
The adapter pins the source index and ARM64 manifest, checks exact source JAR observations and permits only the three
OpenTelemetry replacements plus the Corretto Alpine runtime operation. Guava and MariaDB remain unchanged at their
measured source bytes. New branded launches using 26.8.2 are rejected. The default stock server stays at 26.7.2.
The adapter derives only three public links and requires separate approval for existing test data. This preparation
does not establish live image qualification.

## Ordered Local Seed Projects

Use `RealmReady()` and `WithLocalSeed(...)` when a local AppHost needs a small number of finite, consumer-owned
startup stages after the generated Keycloak baseline is genuinely usable. Typical stages create a local identity
provider alias, write an application-owned identity map, or load an application fixture. The package establishes only
the completion graph and safe bindings; each consumer project owns its Keycloak client, administration calls, retries,
mutations, idempotence, state store, output hygiene, timeout, and exit code.

```csharp
var adminUsername = builder.AddParameter("keycloak-admin-username", "admin", secret: false);
var adminPassword = builder.AddParameter("keycloak-admin-password", secret: true);

var keycloak = builder.AddAppSurfaceKeycloak("auth", adminUsername, adminPassword, options =>
{
    options.UsePersistentDataVolume = true;
});

var identity = keycloak.WithLocalSeed(
    "identity-bootstrap",
    seed => builder.AddProject<Projects.IdentityBootstrap>(seed.ResourceName)
        .WithEnvironment("LOCAL_SEED_ADMIN_USERNAME", adminUsername)
        .WithEnvironment("LOCAL_SEED_STORE_PATH", ".appsurface/local-identity.json"),
    options => options.WithRequiredSecretParameter("LOCAL_SEED_ADMIN_PASSWORD", adminPassword));

var fixture = keycloak.WithLocalSeed(
    "candidate-fixture",
    seed => builder.AddProject<Projects.CandidateFixture>(seed.ResourceName)
        .WithEnvironment("LOCAL_SEED_STORE_PATH", ".appsurface/local-identity.json"),
    options => options.After(identity));

var web = builder.AddProject<Projects.Web>("web")
    .WaitForCompletion(fixture.Resource);
```

`RealmReady()` is lazy and cached per `AppSurfaceKeycloakResource`. It adds one finite package-owned executable that
waits for Keycloak health, then verifies metadata, the generated realm baseline, and the public authorization
challenge. The worker receives only safe expected values, never administrator credentials or seeded-user passwords.
Every first seed waits for that handle; every later seed must call `After(...)` with the immediately previous seed from
the same wrapper. The resulting graph is intentionally linear:

```text
Keycloak healthy -> RealmReady -> identity-bootstrap -> candidate-fixture -> web
```

### Realm-ready worker package payload

The [package build](ForgeTrust.AppSurface.Auth.Aspire.Keycloak.csproj) publishes the existing finite worker as a
framework-dependent `net10.0` DLL, with no apphost, self-contained runtime or single-file bundling. The
[worker project](realm-ready/ForgeTrust.AppSurface.Auth.Aspire.Keycloak.RealmReadyWorker.csproj) references
[Auth.Keycloak](../ForgeTrust.AppSurface.Auth.Keycloak/README.md), [Console](../../Console/ForgeTrust.AppSurface.Console/README.md),
[Core](../../ForgeTrust.AppSurface.Core/README.md) and [CliFx](https://github.com/Tyrrrz/CliFx).
Its assembly name retains `Aspire.Keycloak` for resolver compatibility. The worker has no dependency on the
adapter or Aspire libraries. The adapter packages the
complete publish directory under `tools/net10.0/any/realm-ready/`, including dependency assemblies, satellite
resources and runtime-specific subdirectories. The worker host must provide a compatible `Microsoft.NETCore.App` 10 runtime; see [.NET framework-dependent deployment](https://learn.microsoft.com/en-us/dotnet/core/deploying/).
The `any` directory describes the portable payload layout, and does not establish support on every platform.
The [shipped build properties](buildTransitive/ForgeTrust.AppSurface.Auth.Aspire.Keycloak.props) define the worker assembly
name, the package-relative payload path, the consumer output directory, and the suffix for each required entry-point role.
The package build and installed targets use the same [payload validation target](buildTransitive/RealmReadyWorkerPayload.targets).
It enumerates the complete payload and checks the entry points after the caller resolves the source publish directory
or the installed package directory. The runtime resolver and supervised launcher use filenames generated from the
same layout declarations.

The [build-transitive target](buildTransitive/ForgeTrust.AppSurface.Auth.Aspire.Keycloak.targets) copies that tree
to `$(OutDir)appsurface-keycloak-realm-ready/`, preserving relative paths. It runs after `CopyFilesToOutputDirectory`
and fails with `ASKEYC022` before copying if the payload is empty or the worker DLL, dependency manifest or runtime
configuration is missing. Packing also rejects those missing inputs. Preserve the entire directory when moving an
AppHost output; copying only the worker DLL or the previous four-file payload can omit a dependency needed later.
The build replaces the package-owned worker subdirectory after validating the new payload. This removes obsolete
files when a consumer upgrades in place. `dotnet clean` removes the copied worker files recorded by the build.
The resolver prefers the dedicated worker directory beside the adapter in consumer output. Direct package lookup
uses the worker under the package root when the adapter is loaded from the shipped lib/net10.0 directory.
The resolver's three-file existence check is not a complete dependency integrity check. Runtime-host failures such
as malformed configuration or an unavailable framework occur before worker entry and have .NET host diagnostics.
Framework-dependent `dotnet publish` output carries the same recursive worker directory beside the AppHost.
Publish refreshes its package-owned worker directory even when two package versions have identical file timestamps.
For a single-file AppHost, keep that external directory beside the executable, including when
`IncludeAllContentForSelfExtract=true`. The self-extracting AppHost can resolve the external worker beside its
native executable even when the adapter assembly is loaded from the extraction cache. Executable-relative lookup
supports renamed AppHosts. To distinguish a `dotnet`-named AppHost from the shared muxer, the resolver compares the
process executable with the managed entry path; an unrelated `host/fxr` directory beside an AppHost does not block
worker resolution.

The Keycloak evidence job uses one real adapter archive for the [two-version consumer check](https://github.com/forge-trust/AppSurface/blob/main/tests/keycloak-identity-feasibility/verify-worker-consumer.py)
and the [packed single-file smoke](https://github.com/forge-trust/AppSurface/blob/main/tests/keycloak-identity-feasibility/verify-packed-worker-single-file.py).
The upgrade check exercises build, publish, and clean with local fixture packages that carry the candidate's packed
MSBuild assets and worker files with identical timestamps across versions. Run it from the repository root with
`python3 tests/keycloak-identity-feasibility/verify-worker-consumer.py --dotnet <absolute-dotnet-host>`.
The single-file smoke supplies a conflicting worker assembly name at pack time and requires the package-defined
files in both offline consumer layouts,
including lookup from another directory and `ASKEYC022` when the external runtime configuration is missing.
It also checks a self-extracting AppHost named `dotnet` and rejection of a complete worker placed beside a private
copy of the shared muxer.

`RestoreRealmReadyWorker` restores the worker during the adapter's explicit Restore phase. `BuildRealmReadyWorker`
publishes into a fresh subdirectory of the SDK's intermediate output path for that pack. A `pack --no-restore` therefore
uses the worker assets from an earlier restore and does not initiate another restore. The parent pack build supplies
the referenced project outputs first. The nested worker publish disables project-reference builds to reuse that matching
output. The worker no longer has a reference back to its adapter. Use a normal build-enabled pack after source changes.
A `--no-build` pack requires matching, previously built project-reference outputs.

The [native coverage jobs](https://github.com/forge-trust/AppSurface/blob/main/.github/workflows/build.yml) set
`AppSurfaceKeycloakWorkerBuildRoot` to keep worker build outputs outside the checkout. The worker maps the relocated
intermediate directory to `realm-ready/obj/` in its debug symbols so [coverage fan-in](../../guides/coverage-fan-in.md)
can resolve CliFx-generated sources under the repository root. The files stay in the external build directory.

AppHosts that reference the adapter project get the same worker publish payload under
`appsurface-keycloak-realm-ready/` through the SDK's project-reference output and publish copy steps.
Supervised startup requires a dedicated worker directory so container staging copies only that payload.
The flat worker-file lookup remains available for the legacy readiness command.

### Internal worker protocol

Use the AppHost APIs to launch the worker. The [entry point](realm-ready/Program.cs) translates the exact
case-sensitive `--appsurface-keycloak-` prefix and mode into a [Console command](realm-ready/WorkerCommands.cs).
The adapter passes the remaining arguments positionally. Even `--help` in a path position is a literal filename.
The worker runs one command without starting a Generic Host. Only the two metadata commands write stdout,
each as one JSON line. Safe diagnostics go to stderr. Unknown modes and wrong argument counts exit `1` silently.

| Mode after the prefix | Positional arguments in order | Outcome |
| --- | --- | --- |
| `realm-ready` | None | Read environment inputs and verify the public baseline within 120 seconds. |
| `reconcile` | Desired file, bindings file, receipt file | Report ready with exit `0`, a non-ready result with `20`, or a boundary failure with `70`. |
| `memory-anchor` | Input file, ready file | Hold the [sealed reference](../../docs/sealed-client-credential-reference.md) until normal cancellation, then exit `0`. |
| `fenced-memory-anchor` | Input file, ready file, port, owner ID | Hold the reference under the owner heartbeat. |
| `owner-fence` | Ready path, port, owner ID | Publish the listening marker without creating a credential. |
| `volume-incarnation` | None | Read the [root identity](../../docs/local-keycloak-volume-identity.md) at `/volume`. |
| `volume-ownership` | None | Report the root identity and owner, plus the pinned database owner when present. |
| `initialize-volume` | UID, optional root identity JSON | Initialize an empty mount for a nonzero UID below `uint.MaxValue`. Only legacy fixtures omit the identity. |

Success exits `0` and ordinary failure exits `1`. Fenced modes exit `71` on owner loss or initial fence expiry.
SIGTERM and Ctrl+C cancel asynchronous commands. Cancellation that reaches the entry point exits `124`.
When reconciliation returns a cancellation result, it follows the usual non-ready receipt path.
The [volume commands](realm-ready/AppSurfaceKeycloakVolumeCommands.cs) and the dispatcher's fallback report
ordinary failures without printing exception messages or private paths. Out-of-memory, stack overflow and
access violation exceptions bypass these handlers. A missing diagnostic alone never indicates success.

The default `RealmReady()` gate verifies the read-only public-client baseline. Configured registration checks
same-AppHost administrator, client, and enabled provider secret bindings before resolving any values.
Ownership precedes private staging and worker execution. The
[supervised execution guide](../../docs/supervised-keycloak-execution.md#defaults-and-constraints)
describes the separate public and confidential custody paths, post-seed observation, and volume recovery.

The worker's optional `APPSURFACE_KEYCLOAK_CA_CERTIFICATE_FILE` is a nonsecret path to the expected server
certificate. The qualified self-signed profile pins SHA-256 and checks hostname and validity. With the option
unset, the worker uses platform TLS validation.

Configured mode uses `--appsurface-keycloak-reconcile <desired.json> <private-bindings.json> <result.json>`
internally. The private bindings carry administrator and provider credentials and, for confidential clients,
a credential reference. Arguments identify files, and public OIDC configuration carries only nonsecret
values. The worker rejects directory destinations and probes the parent before loading configuration.
It uses [PathUtils.PathUnder](../../ForgeTrust.AppSurface.Core/PathUtils.Lexical.cs) for exclusive temporary
files in that directory. The existing receipt stays readable until the complete sibling replaces its directory
entry, including when that entry is a symlink. A
boundary failure returns exit `70` and reports `WorkerBoundaryFailure` on stderr, including the
`receipt-publication` stage when publication fails. When the qualified destination accepts a failure receipt,
it contains the code, stage, exception type, and timing. The command and receipt shape are internal.

### Local-only policy and opt-out

Seed registration is fail-closed. It is legal only for Aspire `Run` in `Development`, `Test`, or `Testing` by default,
matched case-insensitively. `Publish` and every other operation are denied before the factory, realm-ready resource, or
consumer project is materialized—even if an allowed-environment list contains a deployment-looking value. An explicit
local host may extend `AllowedEnvironmentNames`, but that never permits publish.

Do not model an optional integration as an optional secret. Instead, use an explicit nonsecret local option and call
`WithLocalSeed` only when the integration should exist. When it is off, no seed is registered, no consumer mutation is
attempted, and the application should wait on the last required predecessor rather than a missing stage.

The factory must return the one `ProjectResource` named by `seed.ResourceName`; returning `null`, a project from another
AppHost, or a differently named resource fails registration. The project must be finite: exit `0` only after it has
completed its own idempotent work, and exit nonzero for capability, validation, or mutation failure. A hung project has
no completion signal, so dependent resources stay blocked until the AppHost is canceled.

### Safe context and required secrets

`AppSurfaceKeycloakLocalSeedContext` contains only `ResourceName`, `Authority`, `RealmName`, and `PublicClientId`.
It deliberately excludes external subjects, claims, tokens, provider responses, user passwords, administrator
credentials, and application records. A seed can bind a required credential only with
`WithRequiredSecretParameter(environmentVariableName, parameter)`. The parameter must be a secret `ParameterResource`
from the same AppHost; binding names and parameters cannot be duplicated or reused by another seed in that wrapper.
AppSurface validates metadata and applies Aspire's typed environment reference to that returned project only. It never
calls `Value`, `GetValueAsync`, logs, serializes, or otherwise resolves the secret value.

Generated manifests can contain the framework-required parameter name/reference, but never its value. AppSurface's
projection, diagnostics, and evidence likewise contain no seed secret. Consumer projects are still responsible for
their own stdout, stderr, dashboard logs, and provider-client logs; never print credentials, tokens, or remote response
bodies from a seed worker.

The original `AddAppSurfaceKeycloak(name, configure)` overload remains the smallest option for the five-minute login
proof and intentionally has no administrator parameter resources. Choose the explicit-parameter overload only when a
consumer-owned local seed genuinely needs the Keycloak Admin API. Its password parameter must be typed as
`secret: true`; a non-secret password parameter is rejected with `ASKEYC001` before the Keycloak resource is added.

Both registration overloads are local Run-only APIs and accept `Development`, `Test`, or `Testing` by default.
Registration now fails with `ASKEYC023` before writing the realm import or adding graph resources when Aspire is
publishing or the environment is outside that allowlist. This is a policy change for hosts that previously registered
the default proof in other operations or environments. Keep the call behind the host's Aspire Run-operation check;
publish hosts should configure their external identity dependency separately. A genuinely local custom environment can
be enabled with `options.AdditionalLocalEnvironmentNames.Add("LocalProof")`; that opt-in does not enable Publish.

### Do not confuse this with DevAuth personas

Local seeds run once during AppHost startup and gate resource launch. They are for finite convergence work against a
real local provider and application-owned state. They are not request-time authentication, persona selection, or a
replacement for browser sign-in. For visible fake personas selected while handling local requests, use
[`ForgeTrust.AppSurface.Auth.AspNetCore.DevAuth`](../ForgeTrust.AppSurface.Auth.AspNetCore.DevAuth/README.md) instead.
For real web authentication, continue to configure
[`ForgeTrust.AppSurface.Auth.AspNetCore.Oidc`](../ForgeTrust.AppSurface.Auth.AspNetCore.Oidc/README.md) in the web host.

## Theme Quickstart

The original no-theme path stays the fastest proof. Opt into a local application-owned login theme only after pinning the Keycloak image you intend to test:

```csharp
var themeSource = Path.GetFullPath("../Identity/KeycloakTheme", AppContext.BaseDirectory);
var loginTheme = AppSurfaceKeycloakThemeOptions.Login(
    name: "application",
    sourceDirectory: themeSource,
    baseImage: AppSurfaceKeycloakImageReference.Parse(
        "quay.io/keycloak/keycloak:26.6@sha256:<64-lowercase-hex-digest>"));
loginTheme.RequiredThemeProperties.Add("parent");
loginTheme.RequiredResourcePaths.Add("login/resources/css/site.css");

var keycloak = builder.AddAppSurfaceKeycloak("auth", options => options.LoginTheme = loginTheme);
```

Relative theme paths are resolved against the AppHost process base directory. Resolve them explicitly, as shown, or copy
the theme into the AppHost output tree before registration.

The source root contains `login/theme.properties` and is mounted read-only at `/opt/keycloak/themes/application`. The local AppHost disables only Keycloak's theme and template caches. The mount intentionally reflects source edits for local development, while `keycloak.Theme` evidence captures the registration-time manifest only. It selects `loginTheme` in the generated disposable realm import and returns safe evidence containing the name, image reference, platform, and source-manifest digest. That evidence never exposes the source-machine path, property values, realm JSON, bootstrap credentials, or token material.

`LoginTheme` is optional. When it is absent, resource image configuration, realm JSON, and the existing five-minute local login behavior remain unchanged. The initial exact-image proof platform is `linux/amd64`; a different value is rejected instead of being silently presented as release evidence.

## Source Policy

A theme source is a bounded regular-file tree rooted at `login/theme.properties`. The validator rejects missing roots, symbolic links/reparse points, traversal, unsupported files, more than 256 files or directories, individual files larger than 1 MiB, and trees larger than 8 MiB. Allowed files are Keycloak theme resources: `.properties`, `.ftl`, CSS, JavaScript, standard image formats, and common font formats.

For [reviewed branded runs](https://github.com/forge-trust/AppSurface/blob/main/tests/keycloak-identity-feasibility/branded-image/README.md#review-the-complete-profile) only, an inspected plan can also pin the exact public asset catalog at `login/resources/img/assets.json`. Other JSON paths and unreviewed catalogs are rejected.

The manifest sorts slash-normalized relative paths ordinally and records each file's byte length and SHA-256 digest; its digest is independent of machine-local source paths and file enumeration order. `RequiredThemeProperties` checks only property names, never serializes their values. `RequiredResourcePaths` and `DevelopmentOnlyResourcePaths` must resolve inside the manifest. The complete source manifest retains development-only assets as local evidence, while `AppSurfaceKeycloakThemeBuildContract.PackagedManifest` excludes them from the immutable image context and packaged-content proof. `login/theme.properties` cannot be development-only because a packaged Keycloak theme requires it.

## Template Overrides

An assets-only theme needs no template baseline. A theme that copies a FreeMarker (`.ftl`) file must set `TemplateBaselineDirectory` to a reviewed, bounded upstream baseline containing the same slash-relative template paths. The registration records the baseline digest alongside the image and source-manifest digests, and rejects any copied template that is not present in that baseline. This detects unexpected template overrides before packaging; review and refresh the baseline whenever the pinned Keycloak image changes.

The baseline is evidence, not automatic migration. AppSurface never edits a FreeMarker template, changes Keycloak-owned form semantics, or claims a newer Keycloak image is compatible without a reviewed baseline and exact-image verification.

## Build Contract

Use `AppSurfaceKeycloakThemeBuildContract` to create the consumer-owned immutable image context:

```csharp
var buildContract = AppSurfaceKeycloakThemeBuildContract.Create(loginTheme);
var buildContext = buildContract.Write("artifacts/keycloak-theme");

// Application or CI owns this command, image tag, registry, and rollout.
// docker build --file "$buildContext/Containerfile" --tag application-keycloak:local "$buildContext"

buildContract.VerifyPackagedTheme(Path.Join(buildContext, "themes", "application"));
```

The fresh output directory contains a source snapshot under `themes/<name>` without development-only assets, a `Containerfile`, and an `appsurface-keycloak-theme-manifest.json` evidence file containing both source and packaged manifests. `Digest` binds the registration, both manifests, platform, base image, and template baseline. The Containerfile labels the theme name, source and packaged manifests, build-contract digest, base image, and platform. `VerifyPackagedTheme` fails if content is missing, added, or changed. The package does not build or push the image, mutate a production realm, deploy infrastructure, or automate rollout/rollback; those remain application and operations responsibilities.

For a mutable source, recreate the build contract immediately before packaging. A source change after registration makes build-context materialization fail before it copies an unproven file into the image context.

## Release Evidence

After an application-owned CI build produces its digest-pinned theme image, bind it to the validated source and
packaged manifests before any realm selection:

```csharp
var releaseEvidence = AppSurfaceKeycloakThemeReleaseEvidence.Create(
    buildContract,
    "registry.example/appsurface-keycloak-theme:1.0@sha256:<64-lowercase-hex-digest>");
releaseEvidence.Write("artifacts/keycloak-theme-evidence.json");
```

The atomically written tuple records the theme name, source and packaged-manifest digests, build-contract digest,
pinned Keycloak base image, final image, platform, and optional template-baseline digest. It excludes realm JSON,
credentials, property values, source-machine paths, and image layers. Applications should publish the tuple with
their CI artifact, then select the matching realm theme only after the image is available. Call `Verify(...)` before
reusing a tuple to reject a changed image or build contract.

## Theme Verification

There are two distinct proofs. The local AppHost proof mounts mutable source read-only and disables only development
theme caches; it is for fast iteration and never release evidence. The immutable proof builds a fresh context,
checks the image labels and exact theme subtree, starts a disposable Linux/amd64 Keycloak realm, reads back
`loginTheme`, renders an authorization challenge, and hash-checks a declared same-origin resource. The package owns
the deterministic inputs and evidence format. Application CI owns Docker, image publication, and the disposable
runtime invocation.

An assets-only theme inherits Keycloak's templates and form semantics. A copied FreeMarker template remains subject
to the reviewed baseline policy, and a Keycloak-image change always requires the [upgrade procedure](docs/theme-upgrade.md).

## CI Evidence

The repository's required `keycloak-theme-evidence` job proves the checked-in sample against
`quay.io/keycloak/keycloak:26.6@sha256:22c8cf9e79af88d320499c93994bb2c319ca255092d8ae7c7a45dd46d68192e2` on
Linux/amd64. It uploads a `keycloak-theme-evidence` artifact with `pass`, `fail`, or `not-run` status, safe manifest
and build-contract digests, a candidate OCI manifest digest, and no credentials, realm import, source path, or image
layer. `not-run` and `fail` are release-gate failures. A consuming release must replace the candidate image digest
with its pushed immutable registry reference before calling `AppSurfaceKeycloakThemeReleaseEvidence.Create`.

This job is deliberately not production automation. It neither pushes the image nor mutates a production realm.
Use the compatible tuple and order in the [upgrade and rollback procedure](docs/theme-upgrade.md) for those
application-owned operations.

## Upgrade and Rollback

Treat the theme name, source manifest, packaged manifest, build-contract digest, final image digest, pinned
Keycloak base image, platform, and template baseline as one compatible tuple. Publish and health-check the new image
before selecting its theme. To roll back, restore the earlier verified image first, select the theme from its matching
tuple, read back the selection and declared resource, record rollback evidence, then retain the former image until
the rollback window closes. See the ordered [upgrade and rollback procedure](docs/theme-upgrade.md) for the full
checklist and template-baseline requirements.

## Defaults

| Setting | Default |
| --- | --- |
| Keycloak resource | `keycloak` |
| Realm | `appsurface-dev` |
| Public client id | `appsurface-web` |
| Keycloak port | `8080` |
| Web proof port | `5059` |
| Callback path | `/signin-appsurface-oidc` |
| Signed-out callback path | `/signout-callback-appsurface-oidc` |
| Keycloak data | disposable by default |

The paired web app receives only:

```json
{
  "Authentication:Oidc:Authority": "https://localhost:8080/realms/appsurface-dev",
  "Authentication:Oidc:ClientId": "appsurface-web",
  "Authentication:Oidc:CallbackPath": "/signin-appsurface-oidc",
  "Authentication:Oidc:SignedOutCallbackPath": "/signout-callback-appsurface-oidc",
  "Authentication:Oidc:RequireClientSecret": "false"
}
```

The local Keycloak authority is HTTPS because Aspire publishes its browser-facing Keycloak endpoint over TLS, while the
paired web proof remains HTTP on its fixed loopback port.

Admin credentials, seeded user passwords, raw realm JSON, tokens, client secrets, provider response bodies, and raw claims are never projected into runtime app configuration.

## Persistent-data Recovery

Disposable data is the default because Keycloak startup realm import is deterministic on repeat runs. `UsePersistentDataVolume = true` keeps Keycloak data outside the container lifecycle; it also preserves admin credentials and imported realm state. If you change users, redirect URIs, or admin credentials while persistent data is enabled, delete the volume before expecting startup import to recreate the realm.

## Diagnostics

Diagnostics use `ASKEYC001+` codes and follow Problem/Cause/Fix/Docs wording. Common failures:

| Code | Problem | Fix |
| --- | --- | --- |
| `ASKEYC001` | Invalid local realm, client, user, path, URI, or port option. | Use lowercase deterministic local proof values or override the matching option. |
| `ASKEYC002` | Fixed local port is occupied. | Stop the other process or override `KeycloakPort` / `WebProofPort`. |
| `ASKEYC003` | OpenID metadata is unavailable. | Confirm Docker/container runtime, port availability, and Keycloak startup logs. |
| `ASKEYC004` | Metadata issuer does not match the expected realm. | Verify realm import and authority configuration. |
| `ASKEYC005` | Generated realm evidence is missing expected client, redirect, or users. | Regenerate realm import and reset stale persistent data. |
| `ASKEYC006` | Authorization endpoint rejected the configured client or redirect URI. | Reset stale data or update callback path and web proof port together. |
| `ASKEYC010` | Login-theme name, immutable image reference, platform, or declared path is invalid. | Use an explicit lower-case name, a digest-pinned image, `linux/amd64`, and theme-relative paths. |
| `ASKEYC011` | Theme source is missing, unsafe, unsupported, or outside deterministic bounds. | Restore a regular source tree rooted at `login/theme.properties`. |
| `ASKEYC012` | Theme source entries collide after slash or case normalization. | Rename one of the colliding files so the theme is portable across supported hosts. |
| `ASKEYC013` | A required theme property name or resource is absent. | Correct the declaration or source without adding sensitive values to evidence. |
| `ASKEYC014` | A copied FreeMarker template has no reviewed upstream baseline. | Record the matching baseline for the pinned Keycloak image before packaging. |
| `ASKEYC015` | The pinned Keycloak archive layout is unsupported. | Stop and review the exact image layout before template compatibility work. |
| `ASKEYC016` | The live source changed after its manifest was generated. | Regenerate the manifest and build contract before packaging. |
| `ASKEYC017` | Build context or packaged content differs from the validated manifest. | Create a fresh build context and rebuild from the same source/image evidence tuple. |
| `ASKEYC018` | Image identity, labels, or packaged theme content differs from evidence. | Rebuild the matching image from the validated build contract. |
| `ASKEYC019` | The Linux/amd64 runtime proof was unavailable or timed out. | Run the named CI job; `not-run` is not release success. |
| `ASKEYC020` | Disposable-realm readback did not select the expected login theme. | Reset only disposable proof data and rerun the matching tuple. |
| `ASKEYC021` | A required login resource was missing, cross-origin, redirected, oversized, or hash-mismatched. | Repair the declared same-origin resource and rebuild the image. |
| `ASKEYC022` | The finite realm-ready worker cannot be resolved, or its required package files are missing before copying. | Restore the complete AppHost package and rebuild. See [worker payload requirements](#realm-ready-worker-package-payload); pre-entry .NET runtime-host errors have separate diagnostics. |
| `ASKEYC023` | Local seed registration was attempted outside permitted local execution. | Use Aspire `Run` in an explicitly allowed local environment; publish is always denied. |
| `ASKEYC024` | A local seed name, predecessor, project factory, or typed secret binding is invalid. | Use one correctly named finite project, name the immediate predecessor, and bind each required secret parameter once. |

If the Aspire CLI is missing, install it before running the AppHost. If local development certificates block startup, run `aspire certs trust` or `dotnet dev-certs https --trust` from an interactive shell.

## Escape Hatches

Use the underlying Aspire resource for ordinary local customization, a consumer-owned Containerfile for an
application-owned image pipeline, or an assets-only theme for the smallest supported themed path. Non-amd64 and
alternative runtimes may run deterministic source tests, but they cannot replace the named Linux/amd64 release proof.
Production Keycloak, image publication, realm mutation, rollout, and rollback remain operator-owned and unsupported
by this package.

<!-- appsurface-release-guidance: begin -->
## Release Guidance

This AppHost-oriented package follows the coordinated AppSurface release policy.
Before using a prerelease build in an AppHost, development, or test environment,
check the [package chooser](https://github.com/forge-trust/AppSurface/blob/main/packages/README.md) and [release hub](https://github.com/forge-trust/AppSurface/blob/main/releases/README.md) for publication status,
compatibility guidance, and readiness.
<!-- appsurface-release-guidance: end -->

---

[Back to Auth List](../ForgeTrust.AppSurface.Auth/README.md) | [Back to Root](../../README.md)

## Captured security recipes

The shared [Keycloak recipe package](../ForgeTrust.AppSurface.Auth.Keycloak/README.md) captures explicit source/runtime/material pins, executes supported alignment/runtime/archive operations and inspects actual immutable images. It has no Aspire dependency. AppHost projects retain the local theme loop described above.

`AppSurfaceKeycloakThemeReleaseEvidence` remains a declaration tuple. `VerifyObservedImage` accepts only evidence returned by `KeycloakSecurity.InspectAsync` and checks that its actual platform manifest, platform, exact named-theme inventory, and every packaged theme file hash match this tuple; it does not convert a declaration into inspected evidence. Include the complete packaged theme and its reviewed baseline in the captured recipe, then inspect the final host-composed image. Scan, CLI, browser, upgrade/restore and authorized publication remain separate [release gates](../ForgeTrust.AppSurface.Auth.Keycloak/docs/api-and-contracts.md).

`VerifyObservedImage` accepts either a theme-only or security recipe observation when the immutable image identity, platform, exact named-theme inventory, and every expected theme member hash match this release tuple. This comparison establishes this tuple’s theme-file facts; it does not transfer the security recipe’s policy authority or turn a theme-only tuple into security release approval.

Release evidence publication uses the same internal create-if-absent filesystem implementation as the [captured recipe SDK](../ForgeTrust.AppSurface.Auth.Keycloak/docs/api-and-contracts.md). Concurrent writers to one absent path produce exactly one complete winner; every later writer receives a build-contract diagnostic. Staging and destination must be on the same local filesystem with hard-link support on Unix. Existing evidence remains immutable.
