# Rehearsing the adopted Keycloak graph

Use this [#888](https://github.com/forge-trust/AppSurface/issues/888) fixture to test the boundary between
a one-time operator and a public AppHost. The [operator](#one-time-operator) is confined to the existing
test assembly with internal access. The [AppHost](IntegratedHost.cs) has no such access. Its only startup
path uses ordinary reconciliation. A retained volume or an unmarked name never authorizes adoption.

## Offline checks

Run from the repository root. Execute the built DLL directly to keep the Aspire CLI out of this control.

```sh
FIX=tests/keycloak-identity-feasibility
dotnet test Auth/ForgeTrust.AppSurface.Auth.Keycloak.Tests -m:2 --filter FullyQualifiedName~RealmAdoptionTests
dotnet build "$FIX/integrated-host" -c Release -m:2
DOTNET_ENVIRONMENT=Testing ASPIRE_ALLOW_UNSECURED_TRANSPORT=true \
  dotnet "$FIX/integrated-host/bin/Release/net10.0/IntegratedHost.dll"
python3 -B -m unittest discover -s "$FIX"
```

[Program.cs](Program.cs) registers creation and reuse of the application database, with callbacks that throw
if registration reads credentials. It uses the stock registration control, never builds or starts the app,
and exits zero only on success. [E13](../package-consumer/README.md#clean-nuget-consumer-e13) separately
compiles the public graph against the installed package. Neither check launches the image.

## One-time operator

[RealmTransferRehearsal](../../../Auth/ForgeTrust.AppSurface.Auth.Keycloak.Tests/RealmTransferRehearsal.cs)
uses the [internal adoption operation](../../../Auth/ForgeTrust.AppSurface.Auth.Keycloak/docs/realm-adoption.md)
on a pre-existing synthetic test realm. The only supplied owner is the
[scripted test](../../../Auth/ForgeTrust.AppSurface.Auth.Keycloak.Tests/RealmTransferRehearsalTests.cs).
There is no live owner, authorization store or supported product migration API here. Those decisions remain
[open](../../../docs/plans/issue-888-keycloak-identity-readiness.md#outstanding-decisions-after-956).
Never use the disposable adoption driver on the test volume you intend to preserve.

1. An independently authorized owner must hold the [daemon and volume lease](../../../docs/local-keycloak-volume-identity.md)
   across stopped-writer verification, protected cold backup, tested isolated restore, transfer and verified stop.
   Resolve any retained marker first. Keep the original stamp, issuer, user, application attribute, unrelated
   state digest and the six internal IDs in a private `TransferIdentity`. Include the root device, inode and
   birth time. Use the real 26.8.2 test volume, never a stock or consumer volume.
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
5. `StopAndVerifyAsync` must stop only the pre-held owner's workloads, recheck the unchanged volume and
   verify the stopped inventory under the 30-second deadline, including on cancellation. Only success
   returns the private JSON handoff. Retain the original record privately. Share only hashes and safe
   outcome codes. On uncertainty keep ownership blocked, inspect the original plan, follow
   [guarded recovery](../../../docs/supervised-keycloak-execution.md#shutdown-and-guarded-recovery)
   and seek fresh review. Never replay an interrupted dispatch, delete data or reconstruct approval by name.

## Public host and observer

[IntegratedDriver.RunAsync](IntegratedDriver.cs) is an in-process entry point for a trusted local
[branded inspection host](../branded-image/README.md#register-through-the-public-adapter). Compile it with
`IntegratedHost.cs`, [SeedReceipt.cs](../SeedReceipt.cs), the repository test helpers and the public adapter.
Use an ordinary assembly name. Pass a new private case directory, `CombinedRun`, six private callbacks in
`CombinedBindings`, `InspectedLaunch` and a cancellation token. Return its exit code. Supply neither an
adoption plan nor an operator credential. The host still needs the ordinary typed administrator binding.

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
- Start the driver directly as a dedicated child. Enter [observe_public_host](../combined_acceptance.py)
  with that child, the case, run and lease directories, independent review and stopped transfer dictionaries,
  frozen candidate, two archive paths keyed by package ID and the private admin binding. See the
  [controlled caller](../test_combined_inventory.py) for field casing. Set `databaseCreator` to null and omit
  `originalPostgres` only for creation. For reuse pass both original values. The observer compares the exact
  inspection file and registration including the three independent repair hashes. It publishes only the new
  owner bytes in `start.release` after matching the handoffs. Pin the reviewed operator declaration as
  `adoptedDeclarationSha256`. The worker must report that same `ManagedDigest` and an observed,
  provider-unverified Google configuration at both barriers. For a separately reviewed declaration
  change, pin its exact `workerDeclarationSha256` before launch. Never infer it from worker output.
- The [live inventory](../combined_inventory.py) reads the default local Docker Desktop socket, marker,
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
