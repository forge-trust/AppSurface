# Running the coordinated Keycloak rehearsal

Use these test drivers with synthetic identities in a private workspace. Keep the
[release checklist](README.md) open. A controlled test verifies the observer's decisions only.
A local package run exercises the actual installed worker against loopback fixtures. A stock replay uses
real local Keycloak and Chromium. The combined replay also needs the one-time operator phase,
PostgreSQL and the inspected branded image. None of these grants approval.

## Measure first use

Before reading the [quickstart](../../../Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak/README.md), have the
checkout, SDK, engine and private inputs available. Record one reader per directory. Pass measured provisioning
seconds separately, using zero when already provisioned. Keep exact versions, network conditions, cache details,
mistakes and corrections in the accompanying sanitized session notes.

```sh
FIX=tests/keycloak-identity-feasibility
python3 -B "$FIX/first_use.py" --output "$OUT/reader" read --commit "$COMMIT" --reader human \
  --cache mixed --network online --docker-version "$DOCKER_VERSION" --browser-version "$BROWSER_VERSION" \
  --tooling-seconds "$TOOLING_SECONDS" --provider-seconds "$PROVIDER_SECONDS"
# At the start of each phase set EVENT to configure, restore, pull, then start.
# Mark mistake and retry as they happen. Use understood-login at the first understood real login.
python3 -B "$FIX/first_use.py" --output "$OUT/reader" "$EVENT"
```

The [recorder](https://github.com/forge-trust/AppSurface/blob/main/tests/keycloak-identity-feasibility/first_use.py) accepts human or agent, cold/mixed/warm cache and offline/online/constrained
network. It reports monotonic elapsed seconds, including retries, and retains UTC and wall seconds for
comparison. Mark a cache hit at the corresponding step. Keep one machine and boot session. A backwards
clock stops recording. After a reboot or clock discontinuity preserve the incomplete session, explain
the interruption and keep any repeat separate from first use. Attach the independent
login and browser observations. The final event is the reader's observation. There is no time threshold.
The prepared cold group starts after setup and cannot substitute for this clock.

## Freeze and replay stock

Use the [local NuGet rehearsal](README.md#clean-nuget-consumer-e13) and
[extracted preparations](../README.md) from one clean committed checkout. Set absolute receipt paths
`CONSUMER`, `COMPOSITION` and `PREPARATION`. Choose a fresh absolute `BUNDLE` outside the checkout.
Preload the two [stock images](../../../docs/supervised-keycloak-execution.md#defaults-and-constraints).
Only run the following on the authorized local macOS ARM64 host with Linux ARM64 Docker Desktop.

```sh
PIN="$(python3 -B "$FIX/candidate_replay.py" freeze --commit "$COMMIT" --consumer "$CONSUMER" \
  --composition "$COMPOSITION" --preparation "$PREPARATION" --output "$BUNDLE")"
cd "$BUNDLE/drivers"
# Set GROUP individually to cold, neutral, skoolit, tunnel, legacy-uid1000,
# baseline, post-seed-clean, drift-client, drift-mapper and drift-broker.
python3 -B candidate_replay.py run --pin "$PIN" --group "$GROUP"
# After inspecting a successful attempt and confirming the stopped test-owned resources
python3 -B cleanup-stopped-normal.py --receipt "$BUNDLE/$GROUP/run/receipt.json" \
  --evidence "$BUNDLE/$GROUP/cleanup"
# After all ten attempts
python3 -B candidate_replay.py inventory --pin "$PIN"
```

Retain the printed SHA-256 separately. The [runner](https://github.com/forge-trust/AppSurface/blob/main/tests/keycloak-identity-feasibility/candidate_replay.py) verifies the clean source,
package graph, worker and browser, then stages the external drivers and preparation receipt. It leaves
the checked, prepared runtime directories in place. A manifest identifies inputs and provides no
authentication. Trust the reviewed host, operator, drivers and private evidence directory. Keep the exact
pack, preparation and E13 commands alongside the bundle. Repack and regenerate on change. Use a new bundle
after failure. Never combine attempts from different candidates or restore paths.

Each run records the command, UTC window, local image IDs, exit and hashes of the underlying evidence.
The inventory rechecks the group and case lists, daemon, images, seed bindings and evidence bytes.
It requires a successful stopped cleanup receipt tied to each original run, with no active marker left. Keep
the browser, managed, negative and stopped receipts, legacy bootstrap, live theme observation and cleanup
receipts. Investigate missing or failed evidence in place. The runner never performs cleanup. Follow
[guarded recovery](../../../docs/supervised-keycloak-execution.md#shutdown-and-guarded-recovery) for
uncertain stops. The stock tunnel group uses approved origins routed to loopback. Keep real tunnel approval
and human Google evidence separate. Do not follow a provider redirect in automation.

## Operator and image handoffs

[Realm adoption](../../../Auth/ForgeTrust.AppSurface.Auth.Keycloak/docs/realm-adoption.md) is internal at the
[base revision](https://github.com/forge-trust/AppSurface/commit/01eadc027c2f69680fb2a0dbc1dd3a008146a2d9).
A trusted one-time operator must hold exclusive ownership across the backup, verified isolated restore,
reviewed preflight and explicit transfer. Supply credentials through private bindings. Require a pre-existing
synthetic Skoolit-profile realm, two mappers, Google and the seeded identity. Record the original physical
volume, IDs, issuer, approved addresses and unrelated state before mutation. Re-read after transfer and stop
the owner before ordinary public startup on that same volume. A mismatch or interrupted write requires
inspection before retry. Never discover approvals from colliding names or recreate the volume.

The [combined observer](https://github.com/forge-trust/AppSurface/blob/main/tests/keycloak-identity-feasibility/combined_acceptance.py) accepts independent inputs from the operators.
Use the [one-time rehearsal](../integrated-host/README.md#one-time-operator) to test the private handoff.
The [native synthetic rehearsal](../integrated-host/README.md#what-the-native-rehearsal-checks) uses
the real macOS ARM64 lease around a private JSON backup and isolated restore. The live authorization,
exclusive owner and a tested H2 restore remain separate prerequisites. The
[controlled caller](https://github.com/forge-trust/AppSurface/blob/main/tests/keycloak-identity-feasibility/test_combined_acceptance.py) shows the provisional Python dictionaries and exact
field casing. Retain full original receipts privately and hash only nonsecret projections.

| Handoff | Required record |
| --- | --- |
| Operator | Reviewed identity with daemon, volume stamp, original realm/client/mapper/broker/user IDs, issuer and unrelated-state hash. Pin the backup, restore proof and plan. Match before/after, ordinary collision rejection, zero writes on incompatibility and preflight, successful adoption and verified stop. |
| [Runtime](../../../Auth/ForgeTrust.AppSurface.Auth.Keycloak/docs/alpine-runtime.md) | Pin the reviewed source revision, index, selected platform manifest, config, ordered diff IDs, input images, recipe, policy, plan, update policy, resolution, context and exact [inspection](https://github.com/forge-trust/AppSurface/blob/main/Auth/ForgeTrust.AppSurface.Auth.Keycloak/Inspection.cs) file. Use separate native Linux AMD64 and ARM64 records. Only the ARM64 result feeds this launch. |
| [Branded launch](../branded-image/README.md) | Supply the live plan and verified evidence **in process** to the public registration. Match the actual launched manifest, wrapper, three-link launch digest, inspected theme baseline and reviewed volume. The serialized inspection is comparison material only. Replace the synthetic Harbor baseline with the real upstream template. Keep Java original, replacement and derived hashes, rendered links, live CSS and recovery evidence. |
| [Mixed host](../mixed-resource/README.md) | Use public registration without friend access and the approved confidential Skoolit profile. Declare migration, required seed, subject mapping and web. The data volume is `<Keycloak volume>-pg`. Reuse with the original creator after first startup. Keep credentials and socket mounts separate. |

## Combined barriers

At integration, use the [compiled public host](../integrated-host/README.md#public-host-and-observer) with `DatabaseName = "school_portal"`, explicit persistent volume,
required identity seed, no scaffold users and the reviewed Google binding. Use a 60 s local seed timeout for
the observer run. Keep the existing 25 s checkpoint waits and one shared 30 s shutdown deadline. The [integrated driver](https://github.com/forge-trust/AppSurface/blob/main/tests/keycloak-identity-feasibility/integrated-host/IntegratedDriver.cs)
registers the adopted profile and inspected launcher in the same process as the inspection. Await its
[consumer callback](../integrated-host/README.md#public-host-and-observer) under the original plan lifetime.
Supply the same independently reviewed `imageReviewInputs` fields at the top level of the observer's
`review`. Compare the registration's `inputImages` and `theme` as well as the inspection, config,
manifest, ordered layers, capture policy and runtime update policy. Keep the host trust decision separate.

1. Build `CombinedObserver(execution_run_root, owner, review, transfer, inspection, candidate=manifest, observe_launch=inventory)`
   with the new owner and the exact [receipt snapshot](https://github.com/forge-trust/AppSurface/blob/main/tests/keycloak-identity-feasibility/replay_environment.py). The callback must read the
   actual package hashes by package ID and Git source, schema 5 marker, daemon, owned containers, database
   health, volume inspect and launched image independently. Read `sourceImage`, including ordered `DiffIds`,
   from the actual plan. Compare its PostgreSQL binding against the exact `appsurface.postgres` label
   `v1:<Keycloak volume>:<data volume>:school_portal:<original creator>`. Retain the first PostgreSQL
   stamp as `originalPostgres` on every subsequent run.
2. On `migration-entered`, call `checkpoint("migration-entered", admin_password)`. Worker success and database
   health must precede migration. The observer reads the original user and managed state over pinned local TLS
   while seed and web are absent. Successful verification publishes exactly nine ASCII bytes `unchanged` in
   `worker-read.release` under `<run root>/<owner>/state` via an exclusive atomic publication.
3. Require `migration-completed` after commit, seed success and the committed issuer/subject mapping. On
   `mapping-completed`, call `checkpoint("mapping-completed", admin_password)`. All three markers must contain
   exactly the 32 ASCII owner bytes. The observer compares the worker, seed, managed and identity records and
   rechecks web absence before publishing `seed-read.release`. Save both returned observations. Any exception
   must cancel the host with no further release. Preserve the original failure and stopped evidence.
4. Require real confidential login, callback, token claims, a database lookup by validated issuer and subject,
   the original application ID, logout and a fresh challenge. Repeat with the same volumes after restart,
   guarded recovery and an explicitly reviewed configuration change. Keep the issuer fixed for the same mapping.
   Run migration, seed and mapping failure, timeout, cancellation, loss, contention, volume and marker replacement
   and managed drift controls. Verify blocked startup and untouched unrelated workloads. Retain a separate
   instrumented stop-before-clean proof. Do not use a friend assembly to qualify the public consumer.

The [public host and controlled operator](../integrated-host/README.md) now exercise registration and the
[observer protocol](https://github.com/forge-trust/AppSurface/blob/main/tests/keycloak-identity-feasibility/test_combined_inventory.py) offline. The live owner and approved operator run, real
image launch, browser and full platform qualification still require their own evidence.
Record their exact revisions and receipt hashes alongside the stock inventory. Repeat with the
[authorized published pair](README.md#first-use-and-release-gates) before handing off to the consumer.
