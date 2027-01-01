# Rehearsing the adopted Keycloak graph

Use this [#888](https://github.com/forge-trust/AppSurface/issues/888) fixture to test the boundary between
a one-time operator and a public AppHost. The [operator](#one-time-operator) is confined to the existing
test assembly with internal access. The [AppHost](https://github.com/forge-trust/AppSurface/blob/main/tests/keycloak-identity-feasibility/integrated-host/IntegratedHost.cs) has no such access. Its only startup
path uses ordinary reconciliation. A retained volume or an unmarked name never authorizes adoption.

## Offline checks

Run from the repository root. Execute the built DLL directly to keep the Aspire CLI out of this control.

```sh
FIX=tests/keycloak-identity-feasibility
dotnet test Auth/ForgeTrust.AppSurface.Auth.Keycloak.Tests -c Release -m:2 --filter FullyQualifiedName~RealmAdoptionTests
# Native lease checks require macOS ARM64.
dotnet test Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak.Tests -c Release -m:2 --filter FullyQualifiedName~LeasedRealmTransferTests
dotnet build "$FIX/integrated-host" -c Release -m:2
DOTNET_ENVIRONMENT=Testing ASPIRE_ALLOW_UNSECURED_TRANSPORT=true \
  dotnet "$FIX/integrated-host/bin/Release/net10.0/IntegratedHost.dll"
(cd "$FIX" && python3 -B -m unittest test_combined_acceptance test_combined_inventory)
```

[Program.cs](https://github.com/forge-trust/AppSurface/blob/main/tests/keycloak-identity-feasibility/integrated-host/Program.cs) registers creation and reuse of the application database, with callbacks that throw
if registration reads credentials. It uses stock registration, never builds or starts the app,
and checks the initial declaration against the independent [fixture profile](https://github.com/forge-trust/AppSurface/blob/main/tests/keycloak-identity-feasibility/integrated-host/ReviewedProfile.cs) with the
reviewed theme name supplied in memory. It also rejects synthetic image substitutions.
[E13](../package-consumer/README.md#clean-nuget-consumer-e13) separately
compiles the public graph against the installed package. Neither check launches the image.

## One-time operator

[RealmTransferRehearsal](https://github.com/forge-trust/AppSurface/blob/main/Auth/ForgeTrust.AppSurface.Auth.Keycloak.Tests/RealmTransferRehearsal.cs)
uses the [internal adoption operation](../../../Auth/ForgeTrust.AppSurface.Auth.Keycloak/docs/realm-adoption.md)
on a pre-existing synthetic test realm. The [scripted tests](https://github.com/forge-trust/AppSurface/blob/main/Auth/ForgeTrust.AppSurface.Auth.Keycloak.Tests/RealmTransferRehearsalTests.cs)
exercise transport failures on the smaller migration profile. The
[native rehearsal](https://github.com/forge-trust/AppSurface/blob/main/Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak.Tests/LeasedRealmTransferTests.cs)
uses the actual supervised lease and the confidential Skoolit fixture. There is no live owner,
authorization store or supported product migration API here. Those decisions remain
[open](../../../docs/plans/issue-888-keycloak-identity-readiness.md#outstanding-decisions-after-956).
Never use the disposable adoption driver on the test volume you intend to preserve.

### What the native rehearsal checks

The [test owner](https://github.com/forge-trust/AppSurface/blob/main/Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak.Tests/LeasedRealmTransfer.cs)
uses a fresh private test root, a simulated review supplied independently of the request, and a stopped,
in-memory [Admin API fixture](https://github.com/forge-trust/AppSurface/blob/main/Auth/ForgeTrust.AppSurface.Auth.Keycloak.Tests/SyntheticRealm.cs).
It acquires the daemon and volume lock before creating the active marker. The marker is opaque to
the lease and valid only in this isolated test root. Never point this fixture at a shared lease directory.

The cold copy contains JSON fixture data with a masked broker secret. A second private directory and
handler receive the restored bytes. The owner requires matching hashes, independent identities and
a zero-write preflight on that copy before opening the original. The restore proof hashes the UTF-8
JSON object with ordered fields `restoredSha256` and `code`. The test never opens an H2 store.

The owner writes an exclusive spent record for the exact review before the first PUT. That record
survives lease release. The owner rechecks the backup, restore, spent record and active marker at each
write and at stop. Interrupted dispatch retains the marker even if the handler stops. On success a new
lease holder runs ordinary reconciliation against the preserved data and compares the managed digest
with the [initial public declaration](https://github.com/forge-trust/AppSurface/blob/main/tests/keycloak-identity-feasibility/integrated-host/ReviewedProfile.cs). This proves neither a live stop nor an
authorized migration. The public host does not compile or load the operator.

### Requirements for a separately authorized transfer

1. An independently authorized owner must hold the [daemon and volume lease](../../../docs/local-keycloak-volume-identity.md)
   across stopped-writer verification, protected cold backup, tested isolated restore, transfer and verified stop.
   Resolve any retained marker first. Keep the original stamp, issuer, user, application attribute, unrelated
   state digest and the six internal IDs in a private `TransferIdentity`. Include the root device, inode and
   birth time. Use only a separately approved 26.8.4 test volume. The display reference is bound to that
   release and the reviewed manifest. A 26.8.2 reference with the correct manifest and a 26.8.4 reference
   with a different manifest are both explicit stale-input rejection cases.
2. A named operator must independently review the original addresses and complete confidential declaration
   including the two mappers, enabled Google provider, exact origins, callbacks, issuer and theme.
   Construct `TransferReview` from that record, the 40-character source revision and three separate SHA-256
   pins for the protected backup, matching restore proof and `PlanHash(plan)`. Only the declaration and
   addresses enter the plan hash. Keep typed credentials outside it.
3. Call `ExecuteAsync(review, plan, bindings, pinned, token)` once under that owner, with an authenticated
   private binding channel and a redirect-free, proxy-free, certificate-pinned loopback HTTPS client.
   `IRealmTransferOwner.VerifyAsync` must check the review and custody on each call and observe the real
   originals independently. The guard permits only reads and master authentication during preflight,
   the incompatible-ID check and ordinary mapper and broker collision checks. It requires zero writes.
4. Only `ConsumeApprovalAsync` may consume a separately granted, durable one-use approval for this exact
   review. Never infer approval from the target server. The guard rechecks ownership before each PUT
   to the original broker, attribute mapper and note mapper, in that order. The reconciler repeats preflight
   and reads back the whole plan. The operator compares the original identity again. Google remains
   provider-unverified even when configuration matches.
5. `StopAndVerifyAsync(transferVerified, token)` must stop only the pre-held owner's workloads, recheck the unchanged volume and
   verify the stopped inventory under the 30-second deadline, including on cancellation. After the last await,
   check the deadline token immediately before clearing ownership. A late stop must leave the marker in place.
   Only success returns the private JSON handoff. Retain the original record privately. Share only hashes and safe
   outcome codes. On uncertainty keep ownership blocked, inspect the original plan, follow
   [guarded recovery](../../../docs/supervised-keycloak-execution.md#shutdown-and-guarded-recovery)
   and seek fresh review. Never replay an interrupted dispatch, delete data or reconstruct approval by name.

## Public host and observer

[IntegratedDriver.CreateConsumer](https://github.com/forge-trust/AppSurface/blob/main/tests/keycloak-identity-feasibility/integrated-host/IntegratedDriver.cs) returns the callback for a trusted local
[branded inspection host](../branded-image/README.md#register-through-the-public-adapter). Compile it with
`IntegratedHost.cs`, [SeedReceipt.cs](https://github.com/forge-trust/AppSurface/blob/main/tests/keycloak-identity-feasibility/SeedReceipt.cs), the repository test helpers and the public adapter.
Use an ordinary assembly name and the single `InspectedLaunch` declaration in [IntegratedHost.cs](https://github.com/forge-trust/AppSurface/blob/main/tests/keycloak-identity-feasibility/integrated-host/IntegratedHost.cs).
Omit the standalone probe's duplicate record and both offline entry points. Pass a new private case directory,
`CombinedRun`, six private callbacks in `CombinedBindings`, the independent image comparison and cancellation.
The host still needs the ordinary typed administrator binding. Keep transfer authority in the operator.

```csharp
Func<InspectedLaunch, Task<int>> consume = IntegratedDriver.CreateConsumer(
    directory, input, bindings, handoff.GetProperty("imageReviewInputs"), cancellationToken);
// Inside the inspection host, while the captured plan and private directories are still alive
return await consume(new InspectedLaunch(review, plan, inspection, repair, update, context,
    themeDirectory, baselineDirectory));
```

Use the independently pinned handoff for comparison only. Its outer status describes the phase that
produced the file. Check current authorization and the separately signed acceptance record outside this
driver. Bind the independently accepted platform manifest to the display label
`registry.example/harbor/keycloak:26.8.4@<manifest>` for the review and theme only. Never pull or tag
this synthetic reference. Both runtime `Image` and `ImageId` must equal the bare manifest digest.
Keep the image config digest and ordered layer identities separate.

The callback copies the comparison object. It writes the inspection once and compares the hash of those
bytes plus the complete image projection before publishing registration. This includes the input images,
theme, three repair digests and capture `policyDigest`. Keep the update policy and host trust policy
distinct. A release from the observer triggers another context verification before startup.
Return the awaited exit code. A protocol error returns 1 and withholds startup or completion evidence.

- Use absolute stable lease and run roots and the original persistent volume. Provide separate payload
  directories containing the [mixed workloads](../mixed-resource/README.md) `Database.dll`, `MixedSeed.dll`
  and `MixedWeb.dll`. Keep PostgreSQL and reader credentials separate. Create only a new
  `<volume>-pg` for `school_portal` with a null creator. Reuse requires the first creator and checks the
  original mapping without reinserting. Keep the issuer fixed for a reviewed web-port change.
- The default scenario is `normal`. The bounded controls are `migration-failure`, `seed-failure`, `map-failure`,
  `cancel` and `timeout`. Normal finite steps have 60 seconds, with 25-second checkpoint waits. The
  component's SQL timeout control alone uses 40 seconds. Cancellation needs an explicit stop request.
  Capture failure codes, evidence of blocked dependents and stopped state separately.
- Supply the reviewed existing volume and real Harbor template, the same captured ARM64 plan, successful
  in-process inspection, bounded repair, canonical runtime update policy and verified build context.
  Reopen and re-inspect across processes. Bind [Alpine inputs](../../../Auth/ForgeTrust.AppSurface.Auth.Keycloak/docs/alpine-runtime.md)
  locally with empty exact URIs. Retain Maven HTTPS authority, exact paths, coordinates, hashes, sizes,
  TLS and no-redirect observations and independent authorization in separate acquisition receipts.
  Keep the derived API distinct from the pristine input. Reserve `runtime-update-policy` for host trust.
- Start the driver directly as a dedicated child. Enter [observe_public_host](https://github.com/forge-trust/AppSurface/blob/main/tests/keycloak-identity-feasibility/combined_acceptance.py)
  with that child, the case, run and lease directories, independent review and stopped transfer dictionaries,
  frozen candidate, two archive paths keyed by package ID and the private admin binding. See the
  [controlled caller](https://github.com/forge-trust/AppSurface/blob/main/tests/keycloak-identity-feasibility/test_combined_inventory.py) for field casing. Set `databaseCreator` to null and omit
  `originalPostgres` only for creation. For reuse pass both original values. The observer compares the exact
  inspection file and registration including the three independent repair hashes. It publishes only the new
  owner bytes in `start.release` after matching the handoffs. Pin the reviewed operator declaration as
  `adoptedDeclarationSha256`. The worker must report that same `ManagedDigest` and an observed,
  provider-unverified Google configuration at both barriers. For a separately reviewed declaration
  change, pin its exact `workerDeclarationSha256` before launch. Never infer it from worker output.
- The [live inventory](https://github.com/forge-trust/AppSurface/blob/main/tests/keycloak-identity-feasibility/combined_inventory.py) reads the default local Docker Desktop socket, marker,
  actual containers, volume metadata, image layers, entrypoint and ordered settings before and after each
  [managed read](../package-consumer/acceptance.md#combined-barriers). The supervisor's read-only volume
  observation supplies the physical root stamp. Compare it to the independent operator record. Docker volume
  inspect alone cannot supply that inode. Preserve the two private checkpoint receipts and the original
  PostgreSQL stamp across restarts.
- The context yields after mapping release. Perform the real [browser journey](../supervised-web/README.md)
  inside that scope after web readiness. Check the original validated issuer and subject, reader-only SQL
  lookup, confidential exchange and logout. Leaving the scope signals the dedicated child and waits for its
  result. A rejected observation withholds the next release. Preserve any failure, marker and stopped evidence.
  Use separate instrumented stop controls. A clean result alone cannot establish stop-before-clean ordering.

No live image, browser, operator, provider, tunnel or publication acceptance follows from these controls.
Use the [candidate checklist](../package-consumer/README.md#final-candidate-replay) for the remaining evidence.
