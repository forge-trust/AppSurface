# EvidenceHost Cookbook

The [local producer reuse recipe](./evidence-reuse.md) covers explicit input promises, cooperative child lifetime, fresh/reuse CLI commands, prepared-host composition, store recovery, and versioned contracts. Treat its version matrix as a candidate until the released-reader matrix is recorded.

The repository validation tool has two distinct uses. Its [direct package recipe](../tools/ForgeTrust.AppSurface.Evidence.Validation/README.md#run-the-direct-package-journeys) validates a supplied package outside EvidenceHost and writes `native-validation-receipt.json`, with no EvidenceHost claim or gate authority. AppSurface's [policy-backed local and CI workflow](../tools/ForgeTrust.AppSurface.Evidence.Validation/README.md#local-development) selects changed-path coverage, package checks and native acceptance through the checked-in policy and emits the manifest used by the repository evidence gate.

Its [shared local and CI policy recipe](../tools/ForgeTrust.AppSurface.Evidence.Validation/README.md#local-development)
shows the full changed-path selection loop: real PR diff, checked-in policy, selected coverage, package and native producers,
retained plan and artifacts, and a gate that verifies the final manifest. The local command also includes
staged, unstaged and untracked edits and skips native packing when it is unnecessary. Mixed profiles
combine their required producers rather than forcing the full conservative set. Use `--scope coverage`
or `--scope packages` to reproduce one CI lane locally; default `all` verifies the complete selection.

This cookbook turns the [EvidenceHost guide](../start-here/evidencehost.md) into concrete CI patterns. The goal is not a higher coverage number. The goal is a visible, truthful claim that the changed risk was mediated.

## Direct package validation

Use the [direct `package-recipe` command](../tools/ForgeTrust.AppSurface.Evidence.Validation/README.md#run-the-direct-package-journeys) when the question is whether a particular packed CLI package passes its fixed storage or installed-consumer journeys. It emits a digest-checked `native-validation-receipt.json`, not an EvidenceHost manifest; its `evidence-plan.json` describes the recipe but does not grant a claim. Use the policy-backed `local` or `run` path when the result must satisfy the repository's changed-path manifest gate.

## Documentation-only change

Use an explicit empty profile for a path family that your team has reviewed as non-behavioral:

```json
{
  "id": "documentation-only",
  "pattern": "docs/**",
  "profileId": "no-evidence",
  "precedence": 0
}
```

The referenced `no-evidence` profile must have no resources, producers, or obligations. Then run:

```bash
appsurface evidence explain --path docs/README.md
appsurface evidence run --path docs/README.md
```

The manifest can claim `NoEvidenceRequired`. Do not use this as a broad `**/*.cs` escape hatch, and do not point `conservativeProfileId` at it: unknown changes must select real evidence.

## Pull request evidence from an explicit diff

Start with a reviewed [CLI policy](../Evidence/ForgeTrust.AppSurface.Evidence.Cli/README.md#first-run)
and a pinned [AppSurface CLI](../Cli/ForgeTrust.AppSurface.Cli/README.md). Run this Bash example in a
trusted job with the solution restored, the exact PR head checked out and full Git history available.
Pass `PR_TARGET` and `PR_HEAD` from the event's `pull_request.base.sha` and `pull_request.head.sha`.
Set `POLICY` to the trusted copy of your checked-in policy and `SOLUTION` to your solution path.
Use the runner's private `RUNNER_TEMP` directory for fresh outputs on each attempt.

```bash
set -euo pipefail
[[ "$PR_TARGET" =~ ^[0-9a-f]{40}$ && "$PR_HEAD" =~ ^[0-9a-f]{40}$ ]]
test "$(git --no-replace-objects rev-parse HEAD)" = "$PR_HEAD"
base="$(git --no-replace-objects merge-base --all "$PR_TARGET" "$PR_HEAD")"
[[ "$base" =~ ^[0-9a-f]{40}$ ]]
work="$(mktemp -d "$RUNNER_TEMP/pr-evidence.XXXXXXXX")"
git --no-replace-objects diff --no-ext-diff --no-textconv --find-renames \
  "$base" "$PR_HEAD" -- > "$work/change.patch"
selection=(--policy "$POLICY" --diff-file "$work/change.patch")
appsurface evidence explain "${selection[@]}" --output "$work/expected"
appsurface evidence run "${selection[@]}" --solution "$SOLUTION" --output "$work/run"
appsurface evidence verify "$work/run/evidence-manifest.json" \
  --plan "$work/expected/evidence-plan.json" --for-gate
```

Keep the expected plan independent of producer output. Retain the run directory with its manifest
and artifacts, and record both event revisions, the merge base, run ID, attempt and artifact ID.
The [verification command](../Evidence/ForgeTrust.AppSurface.Evidence.Cli/README.md#verifying-evidence)
checks the bundle against the expected plan. Only accept a successful run **and** gate verification for
the current comparison. A changed PR target can leave the plan unchanged.

Use [observation-only execution](../Evidence/ForgeTrust.AppSurface.Evidence.Aspire/README.md#execution-envelopes-and-observations)
for untrusted code. Keep credentials, privileged jobs and release authority outside that execution.
The flag `--observation-only` limits the claim and provides no process isolation. For required
[test profiles](#tests-only-evidence-for-tooling-paths), declare every required project and group,
its minimum test count and the assertions each producer must close. A missing dependency, an
omitted test group or unconfirmed cleanup leaves the requirement open. Browser and database
obligations need a [consumer-owned host](#resource-backed-browser-e2e).

AppSurface's [native CI report](../tools/ForgeTrust.AppSurface.Evidence.Validation/README.md#reading-the-native-verification-report)
illustrates how to report a single lane. Its repository-specific validator and policy use AppSurface's own producers.

## Named full runs on protected main

Use a named profile for scheduled or manually dispatched runs whose workload comes from policy, even when there are no changed paths. Configure the exact profile ID in the workflow checked in to protected `main`. Give the full profile the complete test workload and overall coverage thresholds.

The [three-profile fixture policy](https://github.com/forge-trust/AppSurface/blob/5f9d16b08550919bf03ec2460d7c51f3dbd84ae0/tools/ForgeTrust.AppSurface.Evidence.Validation/fixtures/named-profile/evidence.policy.json) has a docs route, a scoped pull-request route, and an overall-only `full` profile. Build the [candidate package feed](../tools/ForgeTrust.AppSurface.Evidence.Validation/README.md#packed-named-profile-package-proof). Set `CANDIDATE_FEED` to its absolute directory and `DOTNET_ROOT` to the directory containing the pinned SDK's real `dotnet` executable, then run from the AppSurface checkout.

```bash
repo="$PWD"
fixture="$repo/tools/ForgeTrust.AppSurface.Evidence.Validation/fixtures/named-profile"
proof="$(mktemp -d)"
version=0.2.0-issue966.1

mkdir "$proof/repo"
cp -R "$fixture/." "$proof/repo/"
cp "$repo/global.json" "$proof/repo/global.json"
cd "$proof/repo"
git init --quiet
git add .
git -c user.name=EvidenceFixture -c user.email=evidence@example.invalid commit --quiet -m 'Seed evidence fixture'

"$DOTNET_ROOT/dotnet" tool install ForgeTrust.AppSurface.Cli --version "$version" \
  --source "$CANDIDATE_FEED" --tool-path "$proof/tool"
export DOTNET_ROOT
export DOTNET_HOST_PATH="$DOTNET_ROOT/dotnet"
export PATH="$DOTNET_ROOT:$PATH"
"$DOTNET_HOST_PATH" restore NamedProfile.slnx

"$proof/tool/appsurface" evidence explain --policy evidence.policy.json --profile full --output "$proof/expected"
"$proof/tool/appsurface" evidence run --policy evidence.policy.json --profile full \
  --solution NamedProfile.slnx --output "$proof/run"
"$proof/tool/appsurface" evidence verify "$proof/run/evidence-manifest.json" \
  --plan "$proof/expected/evidence-plan.json" --for-gate
```

Look for `Selection: named profile "full" from policy "named-profile-fixture"` and the overall thresholds in the explanation. A passing manifest reports `TargetedComplete`. An intact incomplete run can pass ordinary integrity verification and fails gate admission. If a different profile or policy produced the artifact, verification reports `ASEVD203`. Regenerate the expected plan from the trusted checkout and rerun the intended attempt. See [verification and artifact layout](../Evidence/ForgeTrust.AppSurface.Evidence.Cli/README.md#verifying-evidence).

Use `--profile` on `explain` and `run` by itself as the selection input. Combining it with `--path` or `--diff-file` produces `ASEVD222`. Blank or oversized IDs produce `ASEVD121`, unknown IDs produce `ASEVD162`, and profiles that require patch coverage produce `ASEVD163`.

### Schedule and manual workflow

Set the trusted repository variables `EVIDENCE_NUGET_SOURCE` and `EVIDENCE_CLI_VERSION` to the approved feed and exact coordinated package version. The verifier must support contract 1.2 for named selection and 1.3 if any profile in the policy declares [scoped project isolation](../Evidence/ForgeTrust.AppSurface.Evidence.Cli/README.md#isolating-scoped-projects). A [prebuilt test declaration](#protected-release-test-pilot) in any profile takes precedence and requires 1.4. Configure the policy, solution, and overall-only profile in the workflow source. The checkout's `global.json` pins its SDK.

```yaml
name: Full evidence

on:
  schedule:
    - cron: '17 4 * * *'
  workflow_dispatch:

permissions:
  contents: read

defaults:
  run:
    shell: bash

env:
  POLICY: .github/evidence.policy.json
  SOLUTION: App.slnx
  PROFILE_ID: full
  TOOL_SOURCE: ${{ vars.EVIDENCE_NUGET_SOURCE }}
  TOOL_VERSION: ${{ vars.EVIDENCE_CLI_VERSION }}

jobs:
  evidence-run:
    runs-on: ubuntu-latest
    outputs:
      artifact_id: ${{ steps.upload.outputs.artifact-id }}
      source_sha: ${{ github.sha }}
      producer_run_id: ${{ github.run_id }}
      producer_attempt: ${{ github.run_attempt }}
    steps:
      - name: Require the protected main ref
        run: |
          set -euo pipefail
          if [[ "$GITHUB_REF" != refs/heads/main ]]; then
            echo 'Full evidence requires protected refs/heads/main.' >&2
            exit 1
          fi
      - uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1 # v7.0.1
        with:
          ref: ${{ github.sha }}
          persist-credentials: false
      - uses: actions/setup-dotnet@0f4a354dd5547a28c70b7853dbd95d5b67886e73 # v6.1.0
        with:
          global-json-file: global.json
      - name: Run the configured profile
        run: |
          set -euo pipefail
          test "$(git rev-parse HEAD)" = "$GITHUB_SHA"
          run_root="$RUNNER_TEMP/evidence-run-$GITHUB_RUN_ID-$GITHUB_RUN_ATTEMPT"
          test ! -e "$run_root"
          tool_dir="$(mktemp -d)"
          dotnet tool install ForgeTrust.AppSurface.Cli --version "$TOOL_VERSION" \
            --source "$TOOL_SOURCE" --tool-path "$tool_dir"
          dotnet restore "$SOLUTION"
          "$tool_dir/appsurface" evidence run --policy "$POLICY" --profile "$PROFILE_ID" \
            --solution "$SOLUTION" --output "$run_root"
      - name: Upload this attempt's producer output
        id: upload
        uses: actions/upload-artifact@cf430e030ddbb5b0abf93d22962f4752f3646cd9 # v7.0.2
        with:
          name: evidence-${{ github.run_id }}-${{ github.run_attempt }}
          path: ${{ runner.temp }}/evidence-run-${{ github.run_id }}-${{ github.run_attempt }}
          if-no-files-found: error

  evidence-verify:
    needs: evidence-run
    runs-on: ubuntu-latest
    permissions:
      actions: read
      contents: read
    env:
      PRODUCER_ARTIFACT_ID: ${{ needs.evidence-run.outputs.artifact_id }}
      PRODUCER_SOURCE_SHA: ${{ needs.evidence-run.outputs.source_sha }}
      PRODUCER_RUN_ID: ${{ needs.evidence-run.outputs.producer_run_id }}
      PRODUCER_ATTEMPT: ${{ needs.evidence-run.outputs.producer_attempt }}
    steps:
      - name: Require the protected ref and exact producer attempt
        run: |
          set -euo pipefail
          if [[ "$GITHUB_REF" != refs/heads/main ]]; then
            echo 'Full evidence requires protected refs/heads/main.' >&2
            exit 1
          fi
          # BEGIN EVIDENCE_ATTEMPT_CHECK
          if [[ ! "$PRODUCER_ARTIFACT_ID" =~ ^[0-9]+$ ||
                "$PRODUCER_SOURCE_SHA" != "$GITHUB_SHA" ||
                "$PRODUCER_RUN_ID" != "$GITHUB_RUN_ID" ||
                "$PRODUCER_ATTEMPT" != "$GITHUB_RUN_ATTEMPT" ]]; then
            echo 'Producer evidence belongs to a different revision, run, or attempt. Rerun all jobs.' >&2
            exit 1
          fi
          # END EVIDENCE_ATTEMPT_CHECK
      - uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1 # v7.0.1
        with:
          ref: ${{ github.sha }}
          persist-credentials: false
      - uses: actions/setup-dotnet@0f4a354dd5547a28c70b7853dbd95d5b67886e73 # v6.1.0
        with:
          global-json-file: global.json
      - name: Generate the independently expected plan
        run: |
          set -euo pipefail
          test "$(git rev-parse HEAD)" = "$GITHUB_SHA"
          expected_root="$RUNNER_TEMP/evidence-expected-$GITHUB_RUN_ID-$GITHUB_RUN_ATTEMPT"
          test ! -e "$expected_root"
          tool_dir="$(mktemp -d)"
          dotnet tool install ForgeTrust.AppSurface.Cli --version "$TOOL_VERSION" \
            --source "$TOOL_SOURCE" --tool-path "$tool_dir"
          "$tool_dir/appsurface" evidence explain --policy "$POLICY" --profile "$PROFILE_ID" --output "$expected_root"
          echo "$tool_dir" >> "$GITHUB_PATH"
      - name: Download the exact producer artifact
        uses: actions/download-artifact@9000827ccba6bdab643e8b6fd33ac0654aef8333 # v8.0.2
        with:
          artifact-ids: ${{ env.PRODUCER_ARTIFACT_ID }}
          github-token: ${{ github.token }}
          run-id: ${{ github.run_id }}
          path: ${{ runner.temp }}/evidence-producer-${{ github.run_id }}-${{ github.run_attempt }}
      - name: Verify gate admission against the expected plan
        run: |
          set -euo pipefail
          producer="$RUNNER_TEMP/evidence-producer-$GITHUB_RUN_ID-$GITHUB_RUN_ATTEMPT"
          expected="$RUNNER_TEMP/evidence-expected-$GITHUB_RUN_ID-$GITHUB_RUN_ATTEMPT"
          appsurface evidence verify "$producer/evidence-manifest.json" \
            --plan "$expected/evidence-plan.json" --for-gate
```

The two jobs use independent checkouts of the same event SHA. The verifier generates its expected plan before downloading producer output and uses the artifact ID supplied by the producer job. The gate verifies policy and selection identity. GitHub Actions supplies source, run, and attempt provenance. Rerun all jobs after an interruption so the producer uploads a fresh artifact for the new attempt.

Record the checkout SHA, run ID, attempt, artifact ID, package version, profile ID, claim, and gate result. The [packed proof](../tools/ForgeTrust.AppSurface.Evidence.Validation/README.md#packed-named-profile-package-proof) simulates both triggers against empty and docs-only comparisons. [Skoolit #1538](https://github.com/forge-trust/skoolit/issues/1538) owns hosted validation and keeps mandatory Full Core until its owners confirm policy parity and a verified run for each trigger.

## Existing coverage run with an explainable envelope

For an existing AppSurface coverage setup, use the same diff source for planning and numeric coverage gating:

```bash
appsurface evidence doctor --diff-file artifacts/changed.patch
appsurface evidence run --diff-file artifacts/changed.patch --solution App.slnx
```

The selected coverage producer runs the existing `coverage gate` evaluator with its `coverageGate` values from the checked-in profile. Keep both outputs: the manifest makes profile selection and missing capabilities legible, while `coverage-gate.md` names the exact uncovered patch targets. The existing standalone `coverage gate` command remains available for a consumer that has not adopted EvidenceHost.

If CI intentionally selects only part of the test suite, call that a targeted observation or create a policy profile whose declared obligations match that selection. Do not run a repository-wide threshold and call the outcome “full coverage.”

## Scoped patch coverage for one package

When a pull request touches one package, running every test project for coverage can cost far more than the evidence is worth. A [scoped coverage producer](../Evidence/ForgeTrust.AppSurface.Evidence.Cli/README.md#scoped-patch-coverage) runs only the test projects you declare and scores only the changed lines under the source patterns you declare, from the assemblies you name.

1. List the test projects that cover the package and the package's assembly name, as it appears in the Cobertura `package` element.
2. Add a `Targeted` profile with the scoped producer and an obligation for `appsurface/coverage/patch-scoped@1`. Keep any other producers the path needs, such as package checks.
3. Route only paths under the declared sources and test project directories to that profile, and add a policy test that says so. The planner does not check routing.
4. Keep the repository-wide coverage producer on an unconditional route, such as every push to the default branch. A scoped claim never looks at overall coverage.
5. Run it once and read the receipt under `artifacts/<producer id>/coverage-scope/`:

   ```bash
   appsurface evidence explain --path src/Orders/SubmitOrder.cs
   appsurface evidence run --diff-file artifacts/changed.patch --solution App.slnx
   appsurface evidence verify TestResults/evidence/evidence-manifest.json
   ```

Pitfall: a line covered only by a test project you did not declare counts as uncovered, and a declared assembly missing from the report fails the run. Both are deliberate; they mean the project list is incomplete.

## Tests-only evidence for tooling paths

Some paths have no production code to cover: CI workflows, build scripts, release tooling. A coverage number for them is theater. The truthful evidence is that the tests which exercise them all ran and passed. The preview [`test` producer](../Evidence/ForgeTrust.AppSurface.Evidence.Cli/README.md#test-producer-preview) records exactly that and makes no coverage claim.

1. Name the test project that exercises the path. If no such test exists, write it first; this recipe cannot create evidence that is not there.
2. Add the profile and rule from the [first-run fragment](../Evidence/ForgeTrust.AppSurface.Evidence.Cli/README.md#first-run), replacing the project path and the rule pattern.
3. Run it once with no filter and read the counts table:

   ```bash
   appsurface evidence explain --path scripts/build.sh
   appsurface evidence run --path scripts/build.sh
   appsurface evidence verify TestResults/evidence/evidence-manifest.json
   ```

4. Set `minimumTests` to the discovered count the table reports, so a later change that silently selects fewer tests fails.
5. Before the route replaces broader evidence, replay one known regression in that path and confirm a selected test fails. The producer proves the selection ran; only a replay shows the selection is the right one.

Keep the path on the conservative profile instead when the tests return early on some platforms, when the project needs a database or browser (use a [resource-backed EvidenceHost](#resource-backed-browser-e2e) with your own producer), or when the project multi-targets or uses Microsoft.Testing.Platform. The [reason table](../Evidence/ForgeTrust.AppSurface.Evidence.Cli/README.md#reasons) lists every way a run can stay incomplete and what to do next.

Pitfall: upgrade every CLI that runs or verifies evidence before a `test` block enters a shared policy. An older CLI ignores the block and cannot verify plans written with it; see the [upgrade note](../Evidence/ForgeTrust.AppSurface.Evidence.Cli/README.md#upgrade-note-and-mixed-versions).

## Protected Release test pilot

Use the [prebuilt test producer](../Evidence/ForgeTrust.AppSurface.Evidence.Cli/README.md#protected-prebuilt-tests)
when a trusted Linux ARM64 worker already builds the test project in Release. Let AppSurface own that
one build. Leave the candidate solution build on its own checkout. Never let the candidate provide the
controller, policy, packages, binaries, record, expected plan or pins. The [pilot design](../docs/designs/issue-958-prebuilt-release-tests.md#worker-requirements)
describes the trust assumptions. This requires reviewed build definitions and tests with standard loaders.
Custom loaders and hostile code with access to the controller are outside that boundary.

1. Upgrade all [contract readers](../Evidence/ForgeTrust.AppSurface.Evidence.Contracts/README.md#protected-test-build-contract)
   together to support 1.4. Use the [project object](../Evidence/ForgeTrust.AppSurface.Evidence.Cli/README.md#protected-prebuilt-tests)
   for the sole project of a single built-in test producer. Keep the effective filter, group and minimum.
   Use a single-target, framework-dependent SDK project with the stock VSTest runner and xUnit adapter.
   Keep the stock `bin` and `obj` layout and distinct project directories. Exclude custom probing paths,
   adapters, settings files, loader overrides and startup hooks.
2. Use a private ephemeral worker with a non-root controller, local Docker daemon, GNU find, Git and
   an installed, trusted [AppSurface CLI](../Cli/ForgeTrust.AppSurface.Cli/README.md#appsurface-evidence).
   Pre-pull a reviewed ARM64 .NET SDK image by SHA-256. Provide a sealed local feed of reviewed packages.
   Keep the real `GITHUB_REPOSITORY`, `GITHUB_RUN_ID` and `GITHUB_RUN_ATTEMPT` from the protected job.
   Obtain the protected revision from your trusted checkout step. It can differ from the triggering SHA.
3. Start from a clean protected Git checkout with no ignored files, links, pre-existing build directories or
   candidate files. Run the commands below at its root. Set `PROOF_ROOT` to an existing private
   directory. Use absolute, link-free paths for `PROOF_ROOT`, the feed and the checkout. All three
   directories must be distinct, and none may contain another. Each child of `PROOF_ROOT` in the
   example must be fresh. Keep every step on this worker in this attempt.

```bash
set -euo pipefail
umask 077
export APPSURFACE_TEST_REVISION="${PROTECTED_COMMIT:?}"
export APPSURFACE_TEST_IMAGE="${PINNED_SDK_IMAGE:?}"
export APPSURFACE_TEST_FEED="${PROTECTED_NUGET_FEED:?}"
export APPSURFACE_TEST_STATE="${PROOF_ROOT:?}/controller"
selection=(--policy evidence.policy.json --profile pilot)
time appsurface evidence prepare-tests "${selection[@]}" --locked-mode --output "$PROOF_ROOT/build"
record="$PROOF_ROOT/build/test-build.json"
# Capture immediately in the protected build step, before any test invocation.
pin=$(sha256sum "$record" | cut -d' ' -f1)
binding=(--test-build "$record" --expected-test-build-sha256 "$pin")
time appsurface evidence explain "${selection[@]}" "${binding[@]}" --output "$PROOF_ROOT/expected"
time appsurface evidence run "${selection[@]}" "${binding[@]}" --output "$PROOF_ROOT/run"
time appsurface evidence verify "$PROOF_ROOT/run/evidence-manifest.json" \
  --plan "$PROOF_ROOT/expected/evidence-plan.json" "${binding[@]}" --for-gate
```

Use `--locked-mode` only at preparation with committed lockfiles. For changed paths, substitute the
same `--path` arguments or exact external `--diff-file` in all three selection steps.
Pass the pin independently to later steps. Never take it from the test receipt or recalculate it after
handoff. Keep state, feed, build record, expected plan and original result directory under exclusive
controller ownership. A new `evidence run` revokes the prior result as soon as it acquires the
controller lock, before selection and reuse checks, even if the build options are missing.
A competing invocation that cannot acquire the lock fails without changing the owner's publication.
Stop the job on that error. Only verify the original output of the successful owning invocation.
Publication follows console and GitHub summary output, so failure to write the summary leaves
no result pin. Unset `APPSURFACE_TEST_STATE` when leaving this job for an unrelated ordinary run.

If `active-container` remains in the controller directory after an interruption, treat the worker as lost.
This private file holds the generated Docker container name. Isolate the worker and confirm the container
and its descendants are gone before removing any mounted files. Never clear the marker to retry.
Dispose of the ephemeral workspace after verification or recovery, including on cancellation.

The worker checks read-only mounts, phase-specific write access and fresh scratch. It binds the source,
packages, intermediates, graph and output inventory, including managed and transitive native dependencies.
Both test phases must use the measured assembly and filter, with no later restore or build. The controller
pins the completed result separately. A changed dependency, lost state, failed isolation check or missing
observation blocks admission. Recover with a new preparation. A failed run may still have an intact receipt.

### Check the worker before rollout

Run the [six-case fixture](https://github.com/forge-trust/AppSurface/blob/main/scripts/ci/prebuilt-tests/run.sh) using the installed candidate tool and
the previous package in a disposable rehearsal. Require four distinct execution markers, no excluded marker,
a passing gate and rejection after replacing one dependency with the original pins intact. The
[PR smoke workflow](https://github.com/forge-trust/AppSurface/blob/main/.github/workflows/prebuilt-test-pilot.yml) runs candidate code. Repeat this exercise
under protected control before trusting the worker.

Keep the current gate until the protected proof succeeds and the same 64-case selection shows parity
and a net saving on matched ARM64 workers. Compare today's Release producer plus the existing protected
build with preparation plus explain, fresh run and verification. Hold the candidate build, revision, feed,
SDK, selection and cache conditions constant. Record wall time from setup through teardown alongside restore,
build, inventory, discovery, execution, reconciliation and verification. Some checks run within these
intervals. Avoid double counting them. Execution alone cannot establish a saving. Coordinated package
publication may precede this comparison after compatibility and worker checks pass. Roll back the policy
to the string path and restore the ordinary build and [run options](../Evidence/ForgeTrust.AppSurface.Evidence.Cli/README.md#build-configuration-and-locked-restore)
together.

## Resource-backed browser E2E

Put the EvidenceHost in a test/CI project, separate from the application AppHost. Register each resource readiness probe and browser producer explicitly:

```csharp
await using var host = EvidenceHostBootstrap.Create(plan, registration =>
{
    registration.AddResource(postgresReadiness);
    registration.AddResource(webApplicationReadiness);
    registration.AddProducer(submitOrderBrowserProducer);
});

var manifest = await host.RunAsync(cancellationToken: cancellationToken);
if (manifest.ClaimKind != EvidenceClaimKind.TargetedComplete)
{
    throw new InvalidOperationException("Order submission evidence is incomplete.");
}
```

`postgresReadiness` and `webApplicationReadiness` should wait for the condition the test needs—not simply a created resource. The browser producer must return only its declared assertion ids. A producer time limit, resource deadline, test failure, or cleanup failure produces no gate-eligible claim.

### HTTP readiness in an ordinary Aspire test

For one profile-based AppHost test, prefer the [typed readiness fixture](../Aspire/ForgeTrust.AppSurface.Aspire.Testing/README.md#http-readiness-fixture). It composes the existing `CreateAsync` or `CreateConfiguredAsync` builder with native resource health, one named endpoint, and one status-only HTTP probe. The fixture owns the returned builder and application lifecycle; `Application` and `Endpoint` are borrowed for assertions. Do not build or dispose the borrowed application separately.

The [Aspire AppHost example's ordinary native readiness theory](../examples/aspire-apphost/README.md#deterministic-profile-test) shows a different composition: it builds the typed `QaProfile` with `AppSurfaceAspireTestingBuilder`, waits for Aspire's native resource health, resolves the named endpoint, and calls the standalone `HttpReadinessProbe`. It does not use the typed readiness fixture above. The test emits no EvidenceHost manifest or claim; its status check proves only the declared readiness condition and the test separately checks application/client disposal. The example also retains a separate [EvidenceHost lifecycle regression](../examples/aspire-apphost/README.md#evidencehost-integration-regression) for the readiness adapter and producer claim.

Use [Aspire's native health wait](https://learn.microsoft.com/dotnet/aspire/testing/accessing-resources) alone when resource health is enough. Use [native Aspire HTTP health checks](https://aspire.dev/reference/api/csharp/aspire.hosting/resourcebuilderextensions/methods/) when their configured endpoint/status condition already meets the test's need. The shared [standalone readiness probe](https://github.com/forge-trust/AppSurface/blob/main/Evidence/ForgeTrust.AppSurface.Evidence.Readiness/README.md#httpreadinessprobewaitasync) is for an already-owned `HttpClient` and endpoint. None of these status checks replaces a body assertion, browser journey, or business readiness predicate.

The complete [.NET 10 standalone package consumer](https://github.com/forge-trust/AppSurface/tree/main/tests/evidence-readiness-consumer) and [typed fixture consumer](https://github.com/forge-trust/AppSurface/tree/main/tests/evidence-readiness-typed-consumer) are the canonical executable quickstarts; the [consumer verification script](https://github.com/forge-trust/AppSurface/blob/main/scripts/verify-evidence-readiness-consumers.sh) runs their package proofs. Follow the projects there for exact coordinated package versions, setup, commands, and recorded output rather than copying a second sample into this cookbook. Controlled-handler output proves package behavior; it is not a live endpoint or real Aspire resource result.

For an EvidenceHost resource, keep the application lease and browser producer in the existing explicit evidence composition. `EvidenceAspireApplication.CreateHttpReadiness(...)` binds the declared Evidence resource id to one Aspire resource, endpoint, and probe path. Each readiness wait first observes native resource health, then resolves the endpoint and runs the shared HTTP condition with an independent owned client. Register the adapter once; its cleanup drains admitted waits and releases its own application registration. Other adapters retain the same application until their registrations also release; the final release joins application cleanup. Dispose all created adapters, and do not dispose the lease directly concurrently with an active readiness wait. See the [Evidence.Aspire adapter reference](../Evidence/ForgeTrust.AppSurface.Evidence.Aspire/README.md#http-readiness-adapter) and the coordination record for [issue #778](https://github.com/forge-trust/AppSurface/issues/778).

Both pinned Skoolit gate equivalences preserve their existing consumer policy: three-minute startup deadline, `MaxAttempts = 30`, three-second request timeout, 250 ms retry delay, `UseProxy = false`, and two-second `ConnectTimeout`. These are explicit migration settings, not SDK defaults. Equivalence fixtures are not actual Skoolit adoption, and headers-only probing does not buffer or assert response bodies as a prior probe might. No latency or reliability improvement is claimed without measurements.

## Release evidence

Register an `IEvidenceExecutionEnvelopeVerifier` from code controlled by the protected workflow. Have it validate the resolved plan against trusted CI inputs and keep secrets out of diagnostics. An accepted [v1 execution envelope](../Evidence/ForgeTrust.AppSurface.Evidence.Aspire/README.md#execution-envelopes-and-observations) records `ValidatedNotAttested`. The verifier's `Attested` flag alone cannot establish artifact provenance.

```csharp
registration.SetEnvelopeVerifier(githubActionsEnvelopeVerifier);
```

For a working registration, run the [trusted EvidenceHost example](../examples/evidencehost-trusted/README.md).
Its protected checkout supplies the policy, producer, verifier and expected run identity. The workflow
supplies the current execution facts separately. A valid plan submitted with a different policy can pass
its own integrity checks, so the verifier also compares it with the independently resolved release plan.
The [protected rehearsal](../examples/evidencehost-trusted/README.md#protected-rehearsal) shows how to test this
registration against a pinned file on a hosted runner. The [acceptance matrix](../examples/evidencehost-trusted/README.md#acceptance-matrix)
maps these checks and the separate Observation worker restrictions to their tests.

To run the release checks for information only, call `host.RunAsync(observationOnly: true)` or `prepared.RunAsync(createResources, observationOnly: true)`. These calls can start resources and run producers. Even when every obligation closes, the manifest reports `ObservationOnly` with `Informational` eligibility.

| Successful fresh release run | `EvidenceManifestBuilder.Verify` | `EvidenceManifestBuilder.VerifyForGate` |
| --- | --- | --- |
| Default request (`ReleaseComplete`) | Pass | Pass |
| Observation request (`ObservationOnly`) | Pass | Fail |

For a release, follow the [protected workflow's example](#named-full-runs-on-protected-main) to resolve the expected plan independently and bind the artifact to the intended run. Require `ReleaseComplete` because the [gate check](../Evidence/ForgeTrust.AppSurface.Evidence.Contracts/README.md#claim-rules) also accepts pull request claims.

Run [`appsurface evidence verify`](../Evidence/ForgeTrust.AppSurface.Evidence.Cli/README.md#verifying-evidence) with `--plan` and `--for-gate` to check both the manifest and the retained files. In code, require `VerifyForGate(expectedPlan, manifest)` to pass and the [retained artifact check](../Evidence/ForgeTrust.AppSurface.Evidence.Contracts/README.md#retained-artifact-check) to return `Valid` for every listed artifact. Neither manifest method opens those files.

Only run trusted registrations in either host. The observation flag provides no process isolation. The separate [protected Observation worker](../Evidence/ForgeTrust.AppSurface.Evidence.Supervision/README.md#what-the-worker-can-claim) accepts only an empty plan and cannot authorize a release.

Use [`appsurface evidence doctor`](../Evidence/ForgeTrust.AppSurface.Evidence.Cli/README.md#doctor-preflight) to check the release policy, diff, and selected runtime prerequisites. The envelope check reports `unverified` in every environment. Validate the envelope through the registered verifier in the protected release workflow.

## Diagnose before you rerun

| Signal | Meaning | Next action |
| --- | --- | --- |
| `ready_with_external_prerequisites` from `doctor` | The policy and diff resolved. The envelope is unverified, and selected Docker or browser prerequisites may still be missing. | Read each check to prepare the run. Gate releases on a `ReleaseComplete` claim from the [protected workflow](#release-evidence) with its registered verifier. |
| Nonzero exit from `doctor` | The command could not resolve the policy or diff. | Read the diagnostic and fix the input. |
| `ClaimKind.None` | A producer, obligation, artifact, or envelope did not complete. | Read `evidence-summary.json`; do not lower a gate blindly. |
| A `reason=` line from a `test` producer | One declared test project is incomplete. | Follow the `next:` line printed with it, or look the reason up in the [reason table](../Evidence/ForgeTrust.AppSurface.Evidence.Cli/README.md#reasons). |
| `ObservationOnly` | A useful signal that cannot satisfy a gate. | Use it for discovery, then define the missing profile/producer before enforcement. |

## Safe extension rules

- Keep policies checked in and review `no-evidence` rules like any other risk exception.
- Version producer behavior and assertion ids when their meaning changes.
- Preserve the exact plan and manifest as CI artifacts; use `appsurface evidence verify` before a downstream consumer trusts them.
- Use existing coverage exclusions for known generated sources. Do not classify arbitrary low-value lines with a hidden heuristic.
- Keep test profiles, browser binaries, containers, credentials, threshold values, and release policy owned by the consumer environment.

Read next: [EvidenceHost start here](../start-here/evidencehost.md), [planner reference](../Evidence/ForgeTrust.AppSurface.Evidence.Planner/README.md), and [coverage gate reference](../Cli/ForgeTrust.AppSurface.Cli/README.md#appsurface-coverage-gate).
