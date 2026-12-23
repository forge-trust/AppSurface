# Adopting existing local realm configuration

[Issue #1008](https://github.com/forge-trust/AppSurface/issues/1008) adds an internal reconciliation proof for the
[supervised local candidate](../../../docs/supervised-keycloak-execution.md). Ordinary startup still returns
`UnmanagedCollision` for a declared mapper or broker without the package marker. Removing it by name fails too.
Volume reuse alone grants no permission to claim configuration. This proof adds no public API, worker argument,
environment switch for startup, or production administration path.

## When to use it

Use [the internal adoption operation](../RealmAdoption.cs) only for a previously reviewed local confidential
client whose managed settings already match. A plan can contain one user-attribute mapper, one session-note
mapper and one enabled Google provider, in any nonempty combination. Use ordinary
[reconciliation](../RealmReconciliation.cs) to provision new resources or update existing package-owned ones.
Never use ordinary startup as a dry run. It may reconcile realm or client settings before encountering a collision.

## Operator procedure for an authorized integration

1. Stop all writers and verify stopped state under the [existing volume ownership contract](../../../docs/supervised-keycloak-execution.md#legacy-volume-migration).
   Confirm the original daemon, physical volume identity, owner and image. Retain an access-controlled cold backup
   and verify that it restores in isolation. Keep its contents and credentials out of diagnostics. Resolve any
   [retained owner](../../../docs/supervised-keycloak-execution.md#shutdown-and-guarded-recovery) first.
2. Independently review the intended [declaration](../../../docs/identity-configuration.md), including issuer,
   origins, exact callback and logout destinations, mapper source, claim and token flags, broker settings and
   display name. Record the original realm and client internal IDs, each mapper name and ID, and each broker
   alias and `internalId`. Record users, their application subject mapping and unrelated state separately under
   host policy. Never construct approval from a fresh lookup of the colliding names.
3. Have the exclusive local owner reopen that same volume and keep other administrators and dependents out.
   In the trusted caller, construct `RealmAdoptionPlan(Reviewed, RealmId, ClientInternalId, Mappers, Brokers)`.
   Use immutable lists of `RealmAdoptionTarget(Name, InternalId)` in declaration order, including empty lists
   for omitted kinds. IDs must be 1–128 ASCII letters, digits, hyphens or underscores. Supply the existing
   administrator and client credentials and the intended Google secret separately through private bindings.
   Reject all-asterisk placeholders. The [Google provider rule](../../../docs/identity-configuration.md#mappers-and-google-identity-providers)
   permits an omitted issuer or exactly `https://accounts.google.com`. Any other issuer or an endpoint override
   blocks the whole plan before transfer. Resolve the mismatch independently, then repeat preflight.
4. Call `RealmReconciler.PreflightAdoptionAsync(http, plan, credentials, cancellationToken)` with the pinned
   loopback HTTPS transport. Require `AdoptionPreflightPassed`, zero writes, no digest and `Ready == false`.
   Authentication and the login challenge can create temporary sessions. No Admin configuration write occurs.
   Check the operator's recorded identities and backup before approving the transfer.
5. Explicitly invoke `AdoptAsync` with those same inputs. It repeats all checks within the normal 120-second
   reconciliation budget. Only the original addresses receive PUTs. Each adds the package marker
   `appsurface.issue888.managed=generic-feasibility` in place. Google also receives its explicitly bound secret.
   If included, the broker goes first. The complete plan is read back after each successful transfer.
   If the server introduces an incompatible field during the broker write, the broker may already be marked but no mapper PUT
   follows the mismatch. Require `Ready`, matching IDs, managed digest
   and the expected provider assurance. Discard the approval after verification.
6. Run ordinary startup without the plan. Gate the required application seed on generic readiness. Compare
   identities, subject mappings and unrelated state, and verify unchanged generic configuration across the
   seed. Exercise login, token claims, callback and logout from clean cookies. Restart on the same physical
   volume and repeat the checks before admitting dependents.

## Failure and recovery

Invalid or incomplete bindings, mismatched IDs, unexpected configuration, duplicate targets and foreign
markers fail closed. Realm names `.` and `..` cannot match the normalized issuer path, so declaration validation
returns `InvalidConfiguration` before any request. `InvalidAdoptionPlan` rejects the `master` realm, broker aliases
`.` and `..`, and other unsupported scopes or target lists. `AdoptionMismatch`
means an expected identity or representation did not match. `AmbiguousIdentity` rejects duplicate lookups or IDs.
The operation checks the managed realm and client fields, including the client secret.
It requires exact mapper and provider representations apart from supported server defaults and the expected
marker. Google flags `addReadTokenRoleOnCreate`, `authenticateByDefault` and `hideOnLogin` may be omitted
or explicitly false. Missing or whitespace-only secret readback blocks transfer. A declaration cannot combine
transfer with downgrade, creation or removal.

Omit a provider and its secret to leave it alone. Disabled or incomplete Google configurations cannot be
adopted. A missing provider is never created during transfer. If the host explicitly intends removal, review
that separately and use the ordinary managed removal list only after verified ownership. Review any linked
identities before considering that separate operation. A masked Google value cannot establish credential
validity. Even on success the assurance is `ConfigurationObservedProviderUnverified`. Verify real provider
authorization separately.

A sequence of Admin API PUTs is not atomic. Keycloak addresses a broker by mutable alias, so no other
administrator may rename or replace it while the exclusive owner works. Check the stable ID before and
after transfer. An observed adoption failure after a PUT requires `InspectBeforeRetry`. On partial failure,
interruption, `UnknownWriteOutcome` or changed
state, keep startup blocked. Retain the lease or follow guarded recovery. Inspect the whole original plan
and application IDs before rerunning preflight. Never automatically replay an uncertain transfer. A matching
marked mapper at its original ID can be skipped. The Google credential is reasserted on an explicitly authorized
retry. A masked value cannot confirm an uncertain Google write. Resolve drift by independent review or restore
the verified cold backup under exclusive ownership. Never drop the volume, recreate users, clear ownership
markers or substitute newly discovered IDs to get past a rejection.

## Local proof

The [driver] exercises the internal reconciler directly on the [pinned stock image][pin].
Use a macOS ARM64 host with Linux ARM64 Docker Desktop, the image already cached, Python 3, OpenSSL
and the repository SDK. From the repository root, build once before running the desired controls.

```sh
dotnet build Auth/ForgeTrust.AppSurface.Auth.Keycloak.Tests
APPSURFACE_COLLISION_ONLY=1 python3 -B tests/keycloak-identity-feasibility/run-realm-adoption.py
APPSURFACE_FRESH_GOOGLE_ONLY=1 python3 -B tests/keycloak-identity-feasibility/run-realm-adoption.py
python3 -B tests/keycloak-identity-feasibility/run-realm-adoption.py
```

Each invocation creates fresh synthetic credentials, a loopback TLS port and its own labeled volume. The driver
accepts no existing volume, data or credential arguments. It sends the bootstrap password only on first start
and supplies the TLS key on every start through the verified container's standard input. The key stays on
container tmpfs. Each test phase receives its credentials through a one-use Unix socket in the private run
directory. The host retains only the public certificate and nonsecret fixture records if cleanup fails.
Keycloak stores realm state in the disposable volume. Treat any retained volume as sensitive.

The [live test](../../ForgeTrust.AppSurface.Auth.Keycloak.Tests/RealmAdoptionLiveTests.cs)
primes a synthetic unmarked realm, reopens the volume and independently checks both mapper collisions and the
broker collision. The full run first rejects a plan with the wrong broker client ID without writing. It then
preflights the matching plan, adopts all three resources, verifies ordinary startup and checks a required seed
against stable accounts and application subjects. The test compares complete configuration before and after
the seed, including issuer presence. Local PKCE login, claim, callback and logout checks run before and after
another restart. Neither control initiates external authentication.

The fresh Google control first requires a missing realm. It calls ordinary reconciliation without any adoption
plan. On stock 26.7.2 the former absence-only rule returned `ReadbackMismatch` at `effective-readback`.
Both the provider list and the direct GET showed `canonical,absent,absent,absent,absent` in the order issuer,
authorization, token, user info and logout. The corrected control requires `Ready`, matching observations
and stable configuration after repeat startup. Both live paths require just one repeat write to reassert the
private provider binding. The [scripted tests](../../ForgeTrust.AppSurface.Auth.Keycloak.Tests/RealmAdoptionTests.cs)
cover omitted and malformed fields, other issuers, endpoint overrides, interrupted writes and re-entry.
Run them with `dotnet test Auth/ForgeTrust.AppSurface.Auth.Keycloak.Tests --filter FullyQualifiedName~RealmAdoptionTests`.
The live test skips outside its driver.

The driver checks daemon, creation time, mountpoint, owner label and container identity across restarts. After
a stopped census it removes only its own resources. If cleanup is uncertain it retains a private directory and
ownership record for inspection. Keep them private. Never use a blanket Docker cleanup.

The packaged worker, supervisor lease, host authorization channel, supervised browser and hardened image still
require [combined qualification under #888](https://github.com/forge-trust/AppSurface/issues/888).

[driver]: https://github.com/forge-trust/AppSurface/blob/main/tests/keycloak-identity-feasibility/run-realm-adoption.py
[pin]: https://github.com/forge-trust/AppSurface/blob/main/tests/keycloak-identity-feasibility/replay_environment.py
