# Keycloak combined acceptance and release checklist

[Issue #888](https://github.com/forge-trust/AppSurface/issues/888) remains open. This is a runbook for the acceptance owner. All boxes start **unverified**. Use synthetic identities, private scratch space, fresh receipts and test-owned resources. Keep the [publication holds](../../../packages/package-index.yml) on both libraries until the release owner explicitly acts. The worker ships inside the adapter.

## Evidence inventory after [#1043](https://github.com/forge-trust/AppSurface/pull/1043)

The earlier [merged candidate](https://github.com/forge-trust/AppSurface/pull/956) has a [passing PR build](https://github.com/forge-trust/AppSurface/actions/runs/50581779805). The [historical archive](../../../docs/plans/issue-888-keycloak-identity-readiness.md#feasibility-results) instead describes source `37f3346d` with 19 cases, 10 Chromium journeys, a longest stop of 15.36 s and 29 Linux ARM64 worker tests. Its 20.68 s login and 30.16 s login/logout began **after preparation**. The separate live-edit result dates to November 22. Preserve those records under their original identities. None qualifies the final candidate.

| Original criteria | Available now for rehearsal | Required again on the integrated revision |
| --- | --- | --- |
| 1–6, 11–12 | [Identity declarations](../../../docs/identity-configuration.md), typed bindings, [reconciler](../../../Auth/ForgeTrust.AppSurface.Auth.Keycloak/RealmReconciliation.cs), failure tests and synthetic package smoke below | Public defaults, immutable snapshot and explicit overrides, invalid origins before mutation, secret redaction including nested errors, fresh/repeat/change/removal, actual issuer, effective client/mappers, challenge and confidential exchange. Verify 401, 429, uncertain-write readback, cancellation, one 120 s budget and at most two retries after 0.5 and 1 s. Check safe code, stage, effect, recovery, correction and correlation for every failure. Record diagnostic gaps. |
| 7–10 | [Supervisor and recovery](../../../docs/supervised-keycloak-execution.md) and [volume identity](../../../docs/local-keycloak-volume-identity.md). The legacy UID 1000 group uses a neutral realm. [Existing unowned names collide](../../../Auth/ForgeTrust.AppSurface.Auth.Keycloak/RealmReconciliation.cs). | Bind daemon and volume independently of realm. Prove contention in both orders, unsupported host refusal, loss, verified recovery and the combined migration, seed and database sequence below. File ownership alone cannot establish realm adoption. |
| 13 | [Single-file and upgrade checks](../verify-packed-worker-single-file.py), extracted closure, new isolated package consumer | Repeat on the final pack. Repeat from the authorized public feed and match the installed worker to the release inventory. |
| 14–16 | [Synthetic seed and web](../supervised-web/README.md), five groups, [theme lifecycle](../../../Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak/docs/theme-upgrade.md). The current supervised graph rejects extra containers and projects. | Real browser, mixed graph, migrated subjects and qualified image in one run. Verify updated package guides, [adoption ladder](../../../start-here/auth-adoption-ladder.md), compiled example, migration, unsupported combinations and recovery against the final APIs. |
| 17–18 | Prepared timing and [decision record](../../../docs/plans/issue-888-keycloak-identity-readiness.md) | Measure first use separately. Record both owners' decisions, authorization, coordinated release and independent published consumers. |

## Clean NuGet consumer (E13)

[package_consumer.py](../package_consumer.py) runs the same test against either a complete local folder feed or nuget.org. It requires Python 3.9+, the exact [SDK pin](../../../global.json), Unix file modes, `/usr/bin/openssl` with `req -addext`, and a free ephemeral IPv4 loopback port. Run on the qualified macOS ARM64 host. Supply trusted packages only. SDK restore executes package build logic. This harness checks provenance and does not sandbox malicious packages.

For rehearsal, set `FEED` to a new absolute folder, `VERSION` to one exact normalized lowercase version and `OUT` to a fresh private evidence root. From the repository root, pack the adapter, pure library, OIDC and all their packable AppSurface project dependencies. At this revision those dependencies are Core, Console, Deployment, Aspire, Auth and Auth.AspNetCore. Use normal shared caches for these packs. Start with a clean checkout at the independently selected 40-character `COMMIT`. Require both package nuspecs to identify that exact Git revision, the repository and the coordinated version. Repeat this command with `PROJECT` set to each project path. Never pack the internal worker separately.

```sh
# Put the intended host first on PATH. Check its SDK against global.json before packing.
DOTNET="$(command -v dotnet)"
"$DOTNET" --version
"$DOTNET" pack "$PROJECT" -c Release -p:Version="$VERSION" -p:PackageVersion="$VERSION" \
  -p:RestoreLockedMode=true -m:1 --disable-build-servers -o "$FEED"
```

Copy third-party archives into the same flat folder. For each `type: package` library in those projects' and the worker's `obj/project.assets.json`, use the recorded package folder, library path and lowercase `id.version.nupkg`. Verify the NuGet content hashes, reject conflicting copies and freeze the folder. Use `shasum -a 256` on the final pure and adapter archives to set `PURE_SHA256` and `ADAPTER_SHA256`. A repack can change the archive hash even when DLL bytes match. Use a fresh inventory and run after any repack.

```sh
FIX=tests/keycloak-identity-feasibility
python3 -B -m unittest discover -s "$FIX"
node --test "$FIX/supervised-browser.test.mjs"
python3 -B "$FIX/package_consumer.py" --dotnet "$DOTNET" --feed "$FEED" \
  --source-commit "$COMMIT" --version "$VERSION" --pure-sha256 "$PURE_SHA256" --adapter-sha256 "$ADAPTER_SHA256" \
  --evidence "$OUT/local"
```

The [sample](Program.cs) references only the [adapter](../../../Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak/README.md) and calls the transitive [pure library](../../../Auth/ForgeTrust.AppSurface.Auth.Keycloak/README.md). It also compiles the [combined public registration](../integrated-host/IntegratedHost.cs) against those same installed packages. E13 never starts the supervised graph or includes the [test-only inspection driver](../integrated-host/IntegratedDriver.cs). A separate web project references only that pure package and [OIDC](../../../Auth/ForgeTrust.AppSurface.Auth.AspNetCore.Oidc/README.md). Both use exact NuGet ranges, separate new caches and one source with cleared fallbacks. The smoke verifies restore metadata, build and local SDK publish outputs, then discards the build trees. It checks recursive worker hashes against the adapter and resolves runtime assets from the worker's dependency manifest. It removes the runtime configuration from the disposable installation and requires a failed rebuild with `ASKEYC022` and unchanged worker output. The web graph must stay free of Aspire, Console and CliFx. Core may already be present via Auth.

The driver checks that the web rejects invalid configuration. The [loopback fixture](../package_worker.py) gives the sample an ephemeral `FIXTURE_PORT`, then launches the installed reconciliation DLL against a pinned endpoint requiring TLS 1.2 or newer. It requires two reads of the synthetic managed state, a PKCE challenge, success and a rejected challenge (exit 20). It checks loaded assembly locations, process output and the empty runtime cache.

The [worker input reader](../../../Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak/realm-ready/AppSurfaceKeycloakWorkerInputs.cs) requires a read-only regular file and rejects pipes. The fixture puts the public marker `loopback-<port>` in the required `AdminPassword` field of its mode `0400` bindings file. The token endpoint checks the complete form against the expected synthetic fields and keeps its bearer token in memory. Never supply a real password. This check exercises the private worker protocol and makes no claim about credential custody. Applications should use [supervised registration](../../../docs/supervised-keycloak-execution.md#register-and-run). No Docker daemon, provider or browser is involved.

Keep `receipt.json` with the exact command, source commit/tree and driver hashes. Schema 1 records source mode, synthetic scope, stage, pass boolean, SDK, platform, source and package inventories, worker hashes and observed cases on success. Require exit zero **and** a passing receipt. A local result always says `local-rehearsal`. On failure check the stage, `errorType`, fixed `reason` for known smoke failures and SDK codes if present. Check package availability, hashes and worker protocol. Correct the input and retry in a new directory. Preserve failed receipts. Never include bindings, raw child streams, private paths, tokens or browser cookies in public evidence.

## Final candidate replay

Use the [automation guide](acceptance.md) for the first-use clock, stock matrix and two combined checkpoints. The
[local manifest](../candidate_replay.py) binds the E13 run and both preparations to the same source, installed worker,
browser and packages. Keep each of the following gates open until its own evidence arrives.

- [ ] On the next qualifying merge, verify [Keycloak native coverage](../../../guides/coverage-fan-in.md#keycloak-native-coverage).
  Record the merge SHA, push `before` SHA, workflow run and attempt, SDK and both `darwin-arm64-keycloak`
  and `linux-arm64-keycloak` captures. Check the primary aggregate, accepted v3 composed patch, actual composed
  upload and Codecov comparison base. Investigate any different base or line map before recording success.
  The two coverage captures cannot qualify either native image.

- [ ] Close the [decision rows](../../../docs/plans/issue-888-keycloak-identity-readiness.md#outstanding-decisions-after-956) with recorded objections and dispositions. Freeze one source commit and tree, driver and fixture hashes, SDK, Aspire, Docker host and worker architectures, browser, package versions and archive hashes, worker manifest and immutable image identities. Retain exact commands, exit codes, UTC times, safe receipts and their hashes for every run. Invalidate affected results after any input changes.
- [ ] Run [repository evidence](../../../CONTRIBUTING.md#local-verification) with `task evidence` and retain applicable solution and patch gates plus both [ARM64 CI producers](../../../guides/coverage-fan-in.md#keycloak-native-coverage). Repeat the single-file smoke, upgrade/Clean and missing-payload rejection, E13, [public capture](../README.md#public-captureasync-from-the-extracted-payload), [sealed worker anchor](../../../docs/sealed-client-credential-reference.md) and [supervisor loss controls](../run-supervised-boundary.py). The [Console worker](https://github.com/forge-trust/AppSurface/pull/1015) has landed. Repack and repeat all affected runs after any further worker change.
- [ ] Prepare fresh composition and normal payloads following the [extracted replay instructions](../README.md). Keep the pinned 26.7.2 regression separate from the new image. Verify the preparation receipt chain, exact assembly and browser inventories, and empty runtime caches. Use the external driver directory, absolute `PREPARATION` receipt and fresh `OUT`. Run each group separately and inspect the result before cleanup.

```sh
# Set GROUP in turn to cold, neutral, skoolit, tunnel and legacy-uid1000.
python3 -B run-normal-supervised.py --preparation "$PREPARATION" \
  --acceptance "$GROUP" --evidence "$OUT/$GROUP"
# Only for a qualified stopped fixture, after reviewing the run receipt.
python3 -B cleanup-stopped-normal.py --receipt "$OUT/$GROUP/receipt.json" \
  --evidence "$OUT/$GROUP-cleanup"
```

- [ ] Repeat with no mode flag for baseline and failure controls, then `--post-seed` separately for `post-seed-clean`, `drift-client`, `drift-mapper` and `drift-broker`. Use fresh paths each time. Independently compare managed state after the worker and after seeding **before web release**. Include the seed receipt hash. Drift, failed or cancelled seeds, invalid broker pairs, unapproved issuers and incomplete readback must block web. Verify no scaffold users when the required seed supplies identities.
- [ ] Retain clean-context real Chromium challenge, callback, issuer, PKCE, token exchange, claims, logout and fresh challenge evidence. Check loopback and approved routed HTTPS origins, exact pinned backchannel, theme mount, cache disabling and live edit on the same container. Check absent, incomplete, configured and explicitly removed broker states. Limit Google automation to redirect. Record human-provider verification separately.
- [ ] For success, failure and cancellation require independent stopped observations before clean and release within **one 30 s budget**. Match daemon, owner, marker, container IDs and physical volume. Keep the lock file. On uncertainty preserve the marker and resources for [guarded recovery](../../../docs/supervised-keycloak-execution.md#shutdown-and-guarded-recovery). Never steal a lease, delete an adoption volume or stop an unverified owner.

### Combined scenario awaiting handoffs

Attach each component's paths, commands, source revision, hashes and passing and negative receipts. The combined run remains **unverified**.

The original [#1007](https://github.com/forge-trust/AppSurface/issues/1007) experiment covers fresh and restart browser checks and migration failure controls on the stock image. After integration, follow `tests/keycloak-identity-feasibility/mixed-resource/README.md` to build and repeat the experiment from the repository root.

```sh
python3 -B tests/keycloak-identity-feasibility/mixed-resource/replay.py all --engine "$CHROMIUM"
```

The [mixed component](../mixed-resource/README.md) separates normal public runs from instrumented stop controls. Keep both as component evidence. Use the [non-friend integrated host](../integrated-host/README.md) for the adopted realm. Repeat the journey against the authorized published packages.

**Broker decision recorded, combined proof pending.** [#1008](https://github.com/forge-trust/AppSurface/issues/1008) observed stock 26.7.2 supplying the canonical Google issuer on readback, with a separate 26.8.2 source/configuration check. The [owner decision and independent replay contract](../README.md#built-in-google-broker-readback) allow omission or the exact canonical string for the built-in provider. These historical inputs do not establish 26.8.4 behavior. Preserve the four other endpoint controls. Match the updated [reconciler](../../../Auth/ForgeTrust.AppSurface.Auth.Keycloak/RealmReconciliation.cs) and driver, then repeat fresh creation, adoption, restart, `skoolit-google` and all four post-seed controls against the 26.8.4 candidate. Retain sanitized direct and list observations. Require unchanged issuer categories across seeding and zero writes on incompatible adoption. Prior mapper-only adoption and rejection results remain component evidence. Human Google acceptance is unverified.

1. [#991](https://github.com/forge-trust/AppSurface/issues/991) is preparing the 26.8.4 source, runtime, platform material and inspection handoff for [#1009](https://github.com/forge-trust/AppSurface/issues/1009). No image acceptance or live qualification is implied. Match the [reviewed launch](../branded-image/README.md) to actual inspection and launch evidence. Keep synthetic wrapper and public-tag template comparisons separate from the selected source archive. Verify exact Java source hashes, only the substitutions that remain necessary, wrapper, public theme settings, template baseline and rendered links. Reject stale 26.8.2 references, substitution or drift. Retain fresh and existing UID 1000 ownership and permissions before and after any separately approved restart.
2. [#1008](https://github.com/forge-trust/AppSurface/issues/1008) landed the [synthetic realm test](../../../Auth/ForgeTrust.AppSurface.Auth.Keycloak.Tests/RealmAdoptionLiveTests.cs) and [stock driver](../run-realm-adoption.py). That driver removes its disposable volume. Use a separate [operator handoff](acceptance.md#operator-and-image-handoffs) for the combined proof. On the named test volume, record stable users, subjects and unrelated state. Show unowned collisions fail by default, back up, preflight all identities, then opt in. Exercise drift, interrupted writes, uncertain outcomes and re-entry without takeover or reset.
3. Exercise the mixed graph from #1007 with that migrated realm and verified image together. Prove PostgreSQL readiness before finite migration and generic readiness before the required seed. Hold web until both paths succeed and independent managed comparison passes. Verify real database access, confidential login, application subject lookup and logout, then restart on the same volume and repeat after a supported configuration change.
4. Repeat failed, cancelled and timed-out dependency controls, AppHost loss, contention, guarded recovery and the stop checks above on that graph. Include changed volume and changed marker rejection. Verify unrelated workloads remain untouched. Attach combined evidence separately from the three component runs.

## First use and release gates

- [ ] Start the first-use clock at first reading of the quickstart with checkout, SDK, container engine and required private material available. Stop at the first understood real login. Record reader (human or agent), platform, versions, cache and network state, reading, configuration, restore, pull, start, mistakes, retries and elapsed times. Record tooling/provider provisioning separately. No timing threshold or substitution of the prepared cold group.
- [ ] Obtain explicit release-owner approval for the coordinated pair and version. Follow the [release checklist](../../../releases/release-authoring-checklist.md) and [prerelease workflow](../../../.github/workflows/nuget-prerelease-publish.yml). Retain approval, reviewed tag and source, workflow identity, package inventory, image digests and full worker publish tree. Reconcile repository signing differences between pre-upload and public archives. Pin independently verified **served** SHA-256 values and compare package members to the approved build.
- [ ] After publication, copy only `global.json`, the four Python files below and the listed fixture sources into a clean job without checkout access, preserving their relative paths. Set `DOTNET` to the pinned host, `COMMIT` to the reviewed release source, `VERSION` to the approved version and the two hash variables to the verified public archive digests. Use a new evidence path. No fallback to a local feed.

```sh
# Stage at the reviewed source, transfer the bundle to the clean job and verify its hashes.
FIX=tests/keycloak-identity-feasibility
COPYFILE_DISABLE=1 tar -cf "$OUT/consumer.tar" global.json "$FIX/package_consumer.py" "$FIX/package_worker.py" \
  "$FIX/replay_environment.py" "$FIX/worker_payload.py" "$FIX/package-consumer/Program.cs" \
  "$FIX/integrated-host/IntegratedHost.cs" "$FIX/supervised-web/Program.cs" "$FIX/SeedReceipt.cs" "$FIX/SupervisedFixtureTransport.cs"
# In the clean job after extraction, from the bundle root
python3 -B tests/keycloak-identity-feasibility/package_consumer.py --dotnet "$DOTNET" --nuget-org \
  --source-commit "$COMMIT" --version "$VERSION" --pure-sha256 "$PURE_SHA256" --adapter-sha256 "$ADAPTER_SHA256" \
  --evidence "$OUT/public"
```

- [ ] Compare the installed closure with the approved worker manifest. The driver checks the two independent archive pins and retains every restored archive hash. Reconcile both `packagesSha256` and `packagesSha512` inventories with the approved dependency set, including OIDC and all transitive packages. Investigate any signing or content differences before accepting the public bytes. Repeat the real integrated consumer journey using the public bytes, including independent managed readback, browser and stop controls. A synthetic receipt alone leaves this gate open.
- [ ] Attach the [#887](https://github.com/forge-trust/AppSurface/issues/887) published neutral and consumer-shaped [recipe proofs](../../../examples/auth-keycloak-security-recipes/README.md) for all three operation families. The checkout example links source. Require an independent consumer with no linked internals. Attach [#991 published acceptance](https://github.com/forge-trust/AppSurface/issues/991) on native Linux AMD64 and ARM64, including signed snapshot rollover, offline rebuild, start and exact inspection. Both owners can verify the same release independently.
- [ ] Record remaining platform, provider and recovery limits and link all receipts and decisions in the release record. [Skoolit #608](https://github.com/forge-trust/skoolit/issues/608) owns downstream adoption, its real database and account checks, normal DevAuth-off and tunnel journeys, setup documentation and CI. It does not block upstream preparation.
