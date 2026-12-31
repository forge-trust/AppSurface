# Linux qualification for the empty Observation worker

The [Linux qualification workflow](https://github.com/forge-trust/AppSurface/blob/main/.github/workflows/observation-worker.yml)
runs the ordinary N01–N03 baseline from the current checkout. N01 runs the
root supervisor and authenticated nonroot worker to completion. N02 and N03
exercise rejection at the entry and peer checks. The worker accepts only the
empty Observation plan and produces informational evidence on success. A private
N04 job exercises [post-READY broker replacement](procedures/slot/README.md#protected-broker-replacement).
Separate jobs exercise [occupied and symlinked slots](procedures/slot/README.md#protected-collisions)
in private N05 and N06 builds. Private N07 exercises [parent substitution](procedures/slot/README.md#protected-allocation-lifecycle)
after descriptor sealing and before READY reaches the worker. Private N08 and N09
exercise [cancellation before allocation and activation](procedures/slot/README.md#protected-allocation-lifecycle).
[N10–N12](procedures/slot/README.md#protected-worker-shutdown) exercise a pending start, a stalled callback
and a descendant that keeps the output pipes open after the leader exits.
[N13–N15](procedures/slot/README.md#protected-owner-lifecycle) use an independent observer to check the
original worker after owner loss or suspension. [N16](procedures/slot/README.md#protected-accepted-work)
overlaps a previously accepted request with STOP and WAIT. Only the `None` baseline supplies a coverage replay.
Review source-bound receipts for the exact revision before claiming qualification for [#779](https://github.com/forge-trust/AppSurface/issues/779).

The workflow checks out the exact source commit with credential persistence
disabled. The protected fixture requires Linux x64, systemd, root-owned
isolated inputs, and distinct worker credentials. The ordinary
[Supervision library](../../../Evidence/ForgeTrust.AppSurface.Evidence.Supervision/README.md)
and its [private qualification executable](../README.md)
own admission, execution, and final workspace and account custody. A portable
test, prepared plan, or coverage report cannot close the native qualification.

## Source, build, and native execution

1. [Capture the source](https://github.com/forge-trust/AppSurface/blob/main/tools/ForgeTrust.AppSurface.Evidence.Observation.Qualification/native/capture-source.py) from the clean checkout. The capture
   binds the current commit, tree, modes, and exact file hashes. The workflow
   rechecks the same source after build and the original native procedure.
2. [Prepare the runtime](https://github.com/forge-trust/AppSurface/blob/main/tools/ForgeTrust.AppSurface.Evidence.Observation.Qualification/native/prepare-runtime.py) in a fresh private output tree.
   Use the actual distribution-matched, framework-dependent runtime closure.
   The separate [pinned .NET SDK](https://github.com/forge-trust/AppSurface/blob/main/global.json) compiles the qualifier and is excluded
   from the protected runtime. Build and runtime sources are disjoint.
   On an SDK upgrade, update `SDK_VERSION` in [binding.py](https://github.com/forge-trust/AppSurface/blob/main/tools/ForgeTrust.AppSurface.Evidence.Observation.Qualification/native/binding.py) and `RequiredSdk` in
   [ObservationReplayReceipt](../../ForgeTrust.AppSurface.Evidence.Validation/ObservationReplayReceipt.cs).
   Tests compare both pins with `global.json`. Each validator enforces its own exact version at runtime.
3. [Publish the qualifier](https://github.com/forge-trust/AppSurface/blob/main/tools/ForgeTrust.AppSurface.Evidence.Observation.Qualification/native/publish.py) and the fixed [peer helper](https://github.com/forge-trust/AppSurface/blob/main/tools/ForgeTrust.AppSurface.Evidence.Observation.Qualification/native/publish-helpers.py)
   with locked restore and Release publish. The build receipt records the
   original successful command exits and bounded log hashes, the tool and
   runtime inventories, and the current source capture. Source and build
   records are prerequisites for the native procedure.
4. [Prepare and run the fixed procedure](https://github.com/forge-trust/AppSurface/blob/main/tools/ForgeTrust.AppSurface.Evidence.Observation.Qualification/native/run-native.py). Preparation validates
   all prerequisite bytes and starts no native work. The root entry runs on a
   fresh GitHub Ubuntu runner with a cleared environment. Its original
   900-second bound covers verification, staging, execution, cleanup, and
   retention. Product, fixture, and containment operations keep their own
   existing deadlines.

The driver uses the following interface. Use `None` for the ordinary
baseline and `N04` through `N16` only with the matching private build receipt. Preparation and native output paths must be fresh. The workflow
owns invocation of the protected driver.

```text
run-native.py prepare --source-capture FILE --source HEAD --selector None
  --tool TOOL --runtime RUNTIME --build-receipt FILE --output FRESH_PLAN_DIR
run-native.py run --plan PLAN_DIR/plan.json --output FRESH_NATIVE_DIR
  --workflow-identity github-actions-RUN-ATTEMPT
```

The dispatcher prepares private copies of `plan.json`, `source.json`,
`build-receipt.json`, `procedure-inventory.json`, and `execution.json`. The
execution record binds the original workflow identity and input generation.
The driver loads the [fixed slot adapter](https://github.com/forge-trust/AppSurface/blob/main/tools/ForgeTrust.AppSurface.Evidence.Observation.Qualification/native/procedures/slot/adapter.py) and
[bridge](https://github.com/forge-trust/AppSurface/blob/main/tools/ForgeTrust.AppSurface.Evidence.Observation.Qualification/native/procedures/slot/bridge.py) from the hash-checked source capture.
[Staging](https://github.com/forge-trust/AppSurface/blob/main/tools/ForgeTrust.AppSurface.Evidence.Observation.Qualification/native/procedures/staging.py) copies the captured source, runtime, qualifier and binding
validator. The [workspace checks](https://github.com/forge-trust/AppSurface/blob/main/tools/ForgeTrust.AppSurface.Evidence.Observation.Qualification/native/procedures/workspace.py) verify paths, deadlines, file
digests and sealed trees for both the qualifier and its separately published peer.

The adapter executes the procedure and independently reads back the fixed
retained files under the original deadline. Verified case rows must match the
selected build. The baseline requires N01, N02 and N03 in order. Each private
build requires exactly its own case row. Each row binds the procedure and
evidence hashes and requires a passed, unskipped case. Only then can the driver
publish `result.json`. Inspect `issue779-checkpoint1-selector-{selector}-{runId}-{runAttempt}`
for the original logs, archive and receipts from each job.

Only retain the bounded result, receipts, and diagnostic files. Sealed input
trees and installed images remain outside the artifact output. The
[retention check](https://github.com/forge-trust/AppSurface/blob/main/tools/ForgeTrust.AppSurface.Evidence.Observation.Qualification/native/check-retention.py) runs after the original operations join
and before upload. Native failures emit the closed
`issue779-checkpoint1-driver-failure-v1` record. It reports the category, stage,
error kind, and optional numeric errno. The [OS audit](https://github.com/forge-trust/AppSurface/blob/main/tools/ForgeTrust.AppSurface.Evidence.Observation.Qualification/native/procedures/os_audit.py)
reports `audit-command-group-retained` when a command's process group still
exists after cleanup. The diagnostic omits the command and its arguments.
Unresolved or ambiguous runtime
dependencies can also produce a bounded, private
`native/os-audit-dependency.json` diagnostic. Preserve the original failed
result when using either record for diagnosis.

The [runtime materializer](https://github.com/forge-trust/AppSurface/blob/main/tools/ForgeTrust.AppSurface.Evidence.Observation.Qualification/native/prepare-runtime.py) and
[image inventory helper](https://github.com/forge-trust/AppSurface/blob/main/tools/ForgeTrust.AppSurface.Evidence.Observation.Qualification/native/binding.py) check ownership, modes, identities,
hashes, and complete node inventories. Build children use umask `022` inside
owner-private parents to create files with the required canonical modes.
Promoting a failed or partially prepared image is prohibited. Start with a
fresh output after a preparation failure.

## Native coverage and the Build gate

[Build](https://github.com/forge-trust/AppSurface/blob/main/.github/workflows/build.yml) invokes this workflow for N01–N16 on every pull request.
It passes the plan's solution coverage decision as the required boolean
`requires_solution_coverage`. A scoped or coverage-free plan still runs all
fourteen qualification jobs and retains their receipts. Only solution collection consumes a replay.
The thirteen private case jobs produce no coverage reports and cannot supply the `None` baseline receipt.

When that input is true and qualification succeeds, the [coverage driver](https://github.com/forge-trust/AppSurface/blob/main/tools/ForgeTrust.AppSurface.Evidence.Observation.Qualification/native/observation-coverage.py)
runs separate supervisor and worker replays of the same N01–N03 procedure.
Coverlet merges the supervisor JSON into the worker measurement and writes a single
combined Cobertura report.
The worker replay measures the authenticated body and selected Supervision
code. The [worker observer](https://github.com/forge-trust/AppSurface/blob/main/tools/ForgeTrust.AppSurface.Evidence.Observation.Qualification/native/observation_worker_hits.py) verifies the original
credential and process sample against the joined worker result and binds the
tracker output to that process. Both modules must report hits, including the
authenticated Qualification state machine. The observer attempts to close every
event and tracker descriptor and the observer itself before returning hits.
Any close failure rejects the replay. If processing also failed, the original
error remains primary.

For solution coverage, the workflow publishes `observation-coverage-None-{runId}-{runAttempt}`.
Its receipt binds the current source capture, completed replay result, and
Cobertura bytes to the current run and attempt. The
[solution collector](../../ForgeTrust.AppSurface.Evidence.Validation/README.md#coverage-and-package-producers)
validates that single supplement and merges it with the original solution
shards. The existing solution and combined patch coverage gates then use the
selected reports.

Check **Combined patch coverage** in [Build](https://github.com/forge-trust/AppSurface/blob/main/.github/workflows/build.yml) for the
exact line and branch counts and any missing measurement. The
`coverage-gate-reports` artifact carries the same-attempt evidence. Use archived
or local-only measurements to identify targets and report which inputs they
used. A passing CI result requires the fresh, verified combined reports.

## Portable checks

Run the retained Python tests from a development checkout:

```bash
python3 -B -m unittest discover -s tools/ForgeTrust.AppSurface.Evidence.Observation.Qualification/native -p 'test_*.py'
```

These tests verify source and inventory bindings, protocol records, shell
materialization, and bounded artifacts. The [materialization tests](https://github.com/forge-trust/AppSurface/blob/main/tools/ForgeTrust.AppSurface.Evidence.Observation.Qualification/native/tests/test_fixture_materialization.py)
compare the fragments used by the fixture, dispatcher and retainer with both the
[inventory](https://github.com/forge-trust/AppSurface/blob/main/tools/ForgeTrust.AppSurface.Evidence.Observation.Qualification/native/procedures/inventory.json) and the [fragment directory](https://github.com/forge-trust/AppSurface/tree/main/tools/ForgeTrust.AppSurface.Evidence.Observation.Qualification/native/procedures/fragments).
The protected Linux workflow exercises
the actual UID, peer, process, and custody boundaries.
