#!/usr/bin/env bash
set -euo pipefail
unset GIT_DIR GIT_WORK_TREE GIT_INDEX_FILE GIT_COMMON_DIR

if [[ $# != 7 ]]; then
  echo 'Usage: prove.sh FEED VERSION SOURCE_COMMIT DOTNET FRESH_OUTPUT PREVIEW15_PACKAGE PRIOR_CLI_DLL' >&2
  exit 2
fi

fixture="$(cd -- "$(dirname -- "$0")" && pwd -P)"
repository="$(git -C "$fixture" rev-parse --show-toplevel)"
feed="$(cd -- "$1" && pwd -P)"
version="$2"
source_commit="$3"
dotnet="$4"
output="$(cd -- "$(dirname -- "$5")" && pwd -P)/$(basename -- "$5")"
preview_package="$6"
prior_cli="$7"
readonly preview_version="0.2.0-preview.15"
readonly preview_diagnostic="ASEVD203"
readonly prior_version="0.1.0"
readonly prior_diagnostic="ASEVD209"

if [[ "$source_commit" != "$(git -C "$repository" rev-parse HEAD)" ||
      -n "$(git -C "$repository" status --porcelain --untracked-files=normal)" || "$dotnet" != /* || ! -x "$dotnet" ||
      "$preview_package" != /* || ! -f "$preview_package" || "$prior_cli" != /* || ! -f "$prior_cli" ]]; then
  echo 'Use the clean candidate checkout and absolute paths to its SDK, preview.15 package, and prior 1.1 CLI DLL.' >&2
  exit 2
fi
case "$output/" in
  "$repository/"*|"$feed/"*) echo 'Use a fresh output directory outside the checkout and feed.' >&2; exit 2 ;;
esac
mkdir -- "$output"
mkdir "$output/logs" "$output/expected" "$output/runs"
archive="$(find "$feed" -maxdepth 1 -type f -iname "ForgeTrust.AppSurface.Cli.$version.nupkg" -print)"
test -f "$archive"
unzip -p "$archive" '*.nuspec' > "$output/candidate.nuspec"
grep -Fq "commit=\"$source_commit\"" "$output/candidate.nuspec"

export DOTNET_HOST_PATH="$dotnet"
export DOTNET_ROOT="$(dirname -- "$dotnet")"
export PATH="$DOTNET_ROOT:$PATH"
export DOTNET_CLI_HOME="$output/dotnet-home"
export NUGET_PACKAGES="$output/packages"
export NUGET_HTTP_CACHE_PATH="$output/nuget-http"
export APPSURFACE_ARTIFACT_HOME="$output/coverage-store"
unset GITHUB_STEP_SUMMARY APPSURFACE_NAMED_PROFILE_FAIL

run() {
  local label="$1"
  shift
  printf '%s\n' "$label"
  if "$@" > "$output/logs/$label.log" 2>&1; then
    printf '0\n' > "$output/logs/$label.exit"
    return 0
  else
    local status=$?
    printf '%s\n' "$status" > "$output/logs/$label.exit"
    tail -40 "$output/logs/$label.log" >&2
    return "$status"
  fi
}

refuse() {
  local label="$1" diagnostic="$2"
  shift 2
  printf '%s\n' "$label"
  if "$@" > "$output/logs/$label.log" 2>&1; then
    printf '0\n' > "$output/logs/$label.exit"
    echo "Expected failure in $label." >&2
    return 1
  else
    local status=$?
    printf '%s\n' "$status" > "$output/logs/$label.exit"
  fi
  grep -Fq "$diagnostic" "$output/logs/$label.log"
}

quickstart="$(date +%s)"
cp "$repository/global.json" "$output/global.json"
cd "$output"
test "$("$dotnet" --version)" = "$(jq -r .sdk.version global.json)"
run tool-install "$dotnet" tool install ForgeTrust.AppSurface.Cli --version "$version" --source "$feed" --tool-path "$output/tool"
"$dotnet" tool list --tool-path "$output/tool" | awk -v version="$version" '
  tolower($1) == "forgetrust.appsurface.cli" && $2 == version { matched = 1 }
  END { exit !matched }
'
cli="$output/tool/appsurface"

seed="$output/fixture"
mkdir "$seed"
fixture_path="${fixture#"$repository"/}"
git -C "$repository" archive "$source_commit:$fixture_path" | tar -xf - -C "$seed"
git -C "$seed" init --quiet
git -C "$seed" config --local core.hooksPath "$output/no-git-hooks"
git -C "$seed" add .
git -C "$seed" -c user.name=EvidenceFixture -c user.email=evidence@example.invalid commit --quiet --no-gpg-sign -m 'Seed evidence fixture'
empty="$(git -C "$seed" rev-parse HEAD)"
mkdir "$seed/docs"
printf 'Documentation-only comparison.\n' > "$seed/docs/readme.md"
git -C "$seed" add docs/readme.md
git -C "$seed" -c user.name=EvidenceFixture -c user.email=evidence@example.invalid commit --quiet --no-gpg-sign -m 'Document fixture'
docs="$(git -C "$seed" rev-parse HEAD)"
test "$(git -C "$seed" diff --name-only "$empty" "$docs")" = docs/readme.md

cd "$seed"
run fixture-restore "$dotnet" restore NamedProfile.slnx
run first-named-explain "$cli" evidence explain --policy evidence.policy.json --profile full --output "$output/first-plan"
grep -Fq 'overall-coverage-complete' "$output/logs/first-named-explain.log"
quickstart_seconds=$(( $(date +%s) - quickstart ))

prove_named_bundle() {
  local proof_root="$1" comparison="$2" captured="$3"
  local scenario="schedule-$comparison"
  local producer="$proof_root/producer-$scenario" bundle="$proof_root/runs/$scenario"

  git -C "$proof_root/fixture" worktree add --quiet --detach "$producer" "$captured"
  (
    cd "$producer"
    test "$(git rev-parse HEAD)" = "$captured"
    run "$scenario-run" "$cli" evidence run --policy evidence.policy.json --profile full --solution NamedProfile.slnx --output "$bundle"
    test "$(git rev-parse HEAD)" = "$captured"
  )
}

prepare_named_journey() {
  local proof_root="$1" trigger="$2" comparison="$3" captured="$4"
  local scenario="$trigger-$comparison"
  local verifier="$proof_root/verifier-$scenario"
  local expected="$proof_root/expected/$scenario"

  git -C "$proof_root/fixture" worktree add --quiet --detach "$verifier" "$captured"
  (
    cd "$verifier"
    test "$(git rev-parse HEAD)" = "$captured"
    run "$scenario-explain" "$cli" evidence explain --policy evidence.policy.json --profile full --output "$expected"
  )
}

verify_named_journey() {
  local proof_root="$1" trigger="$2" comparison="$3" captured="$4" paired_scenario="$5"
  local scenario="$trigger-$comparison"
  local verifier="$proof_root/verifier-$scenario"
  local expected="$proof_root/expected/$scenario" bundle="$proof_root/runs/schedule-$comparison"

  (
    cd "$verifier"
    run "$scenario-gate" "$cli" evidence verify "$bundle/evidence-manifest.json" --plan "$expected/evidence-plan.json" --for-gate
  )
  cmp "$expected/evidence-plan.json" "$bundle/evidence-plan.json"
  jq -e '.ContractVersion == "1.2" and .RequestedProfileId == "full" and .ChangedPaths == [] and
    .MatchedRuleIds == [] and (has("PatchSha256") | not)' "$bundle/evidence-plan.json" > /dev/null
  jq -e '.ContractVersion == "1.2" and .ClaimKind == "TargetedComplete" and
    .ClosedObligationIds == ["full-tests-complete", "overall-coverage-complete"]' "$bundle/evidence-manifest.json" > /dev/null
  jq -e '.passed and .thresholds.line == 50 and .thresholds.branch == 40 and
    .thresholds.patchLine == null and .thresholds.patchBranch == null' "$bundle/coverage/coverage-gate.json" > /dev/null
  jq -cn --arg trigger "$trigger" --arg comparison "$comparison" --arg scenario "$scenario" --arg sha "$captured" --arg bundle "$bundle" \
    --arg pairedScenario "$paired_scenario" \
    --slurpfile plan "$bundle/evidence-plan.json" --slurpfile manifest "$bundle/evidence-manifest.json" \
    --slurpfile coverage "$bundle/coverage/coverage-gate.json" \
    '{trigger:$trigger, comparison:$comparison, checkoutSha:$sha, bundle:$bundle,
      fixtureRun:$scenario, attempt:1,
      sharedBundle:{executionCount:1, fixtureRuns:[$scenario, $pairedScenario]},
      planDigest:$plan[0].PlanDigest, policyDigest:$plan[0].PolicyDigest, profile:$plan[0].RequestedProfileId,
      claim:$manifest[0].ClaimKind, coverage:{line:$coverage[0].line.percent, branch:$coverage[0].branch.percent}, gatePassed:true}' \
    >> "$proof_root/journeys.jsonl"
}

prove_retry() {
  local proof_root="$1" scenario="$2" captured="$3"
  local producer="$proof_root/producer-$scenario" verifier="$proof_root/verifier-$scenario"
  local expected="$proof_root/expected/$scenario/evidence-plan.json" full="$proof_root/runs/$scenario"
  local attempt_check="$proof_root/attempt-check.sh"
  local -a attempt_env=(GITHUB_SHA="$captured" GITHUB_RUN_ID=100 GITHUB_RUN_ATTEMPT=2 PRODUCER_SOURCE_SHA="$captured" PRODUCER_RUN_ID=100)

  printf 'set -euo pipefail\n' > "$attempt_check"
  git -C "$repository" show "$source_commit:guides/evidencehost-cookbook.md" | awk '
    /^[[:space:]]*# BEGIN EVIDENCE_ATTEMPT_CHECK$/ { inside = 1; next }
    /^[[:space:]]*# END EVIDENCE_ATTEMPT_CHECK$/ { inside = 0; closed++; next }
    inside { print }
    END { if (closed != 1) exit 1 }
  ' >> "$attempt_check"
  bash -n "$attempt_check"
  mkdir "$proof_root/interrupted-attempt"

  (
    cd "$verifier"
    refuse interrupted-gate ASEVD208 "$cli" evidence verify "$proof_root/interrupted-attempt/evidence-manifest.json" --plan "$expected" --for-gate
    run previous-attempt-integrity "$cli" evidence verify "$full/evidence-manifest.json" --plan "$expected" --for-gate
    refuse stale-attempt-admission 'Rerun all jobs.' env "${attempt_env[@]}" \
      PRODUCER_ARTIFACT_ID=101 PRODUCER_ATTEMPT=1 bash "$attempt_check"
  )
  (
    cd "$producer"
    run fresh-attempt "$cli" evidence run --policy evidence.policy.json --profile full --solution NamedProfile.slnx --output "$proof_root/fresh-attempt"
  )
  (
    cd "$verifier"
    run fresh-attempt-admission env "${attempt_env[@]}" PRODUCER_ARTIFACT_ID=102 PRODUCER_ATTEMPT=2 bash "$attempt_check"
    run fresh-attempt-gate "$cli" evidence verify "$proof_root/fresh-attempt/evidence-manifest.json" --plan "$expected" --for-gate
  )
}

for comparison in empty docs-only; do
  captured="$empty"
  if [[ "$comparison" = docs-only ]]; then captured="$docs"; fi
  prepare_named_journey "$output" schedule "$comparison" "$captured"
  prepare_named_journey "$output" workflow_dispatch "$comparison" "$captured"
  prove_named_bundle "$output" "$comparison" "$captured"
  verify_named_journey "$output" schedule "$comparison" "$captured" "workflow_dispatch-$comparison"
  verify_named_journey "$output" workflow_dispatch "$comparison" "$captured" "schedule-$comparison"
done

retry_scenario=schedule-docs-only
# Reuse the verifier's independently generated plan for both attempts.
prove_retry "$output" "$retry_scenario" "$docs"
producer="$output/producer-$retry_scenario"
expected="$output/expected/$retry_scenario/evidence-plan.json"
full="$output/runs/$retry_scenario"

(
  cd "$producer"
  refuse missing-selection ASEVD207 "$cli" evidence explain --policy evidence.policy.json --output "$output/invalid-plan"
  refuse mixed-selection ASEVD222 "$cli" evidence run --policy evidence.policy.json --profile full --path docs/readme.md --output "$output/invalid-plan"
  refuse unknown-profile ASEVD162 "$cli" evidence run --policy evidence.policy.json --profile FULL --output "$output/invalid-plan"
  refuse blank-profile ASEVD121 "$cli" evidence explain --policy evidence.policy.json --profile '' --output "$output/invalid-plan"
  jq '.rules[0].profileId = "missing"' evidence.policy.json > "$output/invalid-policy.json"
  refuse invalid-policy ASEVD106 "$cli" evidence explain --policy "$output/invalid-policy.json" --profile full --output "$output/invalid-plan"
  jq '(.profiles[] | select(.id == "full") | .producers[] | select(.kind == "coverage") |
    .coverageGate.minPatchLinePercent) = 50' evidence.policy.json > "$output/patch-policy.json"
  refuse patch-profile ASEVD163 "$cli" evidence run --policy "$output/patch-policy.json" --profile full --output "$output/invalid-plan"
  test ! -e "$output/invalid-plan"

  run docs-path "$cli" evidence run --policy evidence.policy.json --path docs/readme.md --output "$output/docs-path"
  run docs-path-integrity "$cli" evidence verify "$output/docs-path/evidence-manifest.json"
  refuse docs-path-substitution ASEVD203 "$cli" evidence verify "$output/docs-path/evidence-manifest.json" --plan "$expected" --for-gate

  run scoped-path "$cli" evidence run --policy evidence.policy.json --path src/NamedProfile.Library/Decision.cs --output "$output/scoped-path"
  jq -e '.Profile.Id == "pull-request"' "$output/scoped-path/evidence-plan.json" > /dev/null
  run scoped-path-gate "$cli" evidence verify "$output/scoped-path/evidence-manifest.json" --for-gate

  run full-path "$cli" evidence run --policy evidence.policy.json --path force-full/request --solution NamedProfile.slnx --output "$output/full-path"
  run full-path-gate "$cli" evidence verify "$output/full-path/evidence-manifest.json" --for-gate
  refuse full-path-substitution ASEVD203 "$cli" evidence verify "$output/full-path/evidence-manifest.json" --plan "$expected" --for-gate

  jq '.version = "alternate"' evidence.policy.json > "$output/alternate-policy.json"
  run alternate-policy "$cli" evidence run --policy "$output/alternate-policy.json" --profile full --solution NamedProfile.slnx --output "$output/alternate-run"
  run alternate-policy-gate "$cli" evidence verify "$output/alternate-run/evidence-manifest.json" --for-gate
  refuse alternate-policy-substitution ASEVD203 "$cli" evidence verify "$output/alternate-run/evidence-manifest.json" --plan "$expected" --for-gate

  refuse incomplete-run ASEVD211 "$cli" evidence run --policy evidence.policy.json --profile full --output "$output/incomplete"
  run incomplete-integrity "$cli" evidence verify "$output/incomplete/evidence-manifest.json" --plan "$expected"
  refuse incomplete-gate ASEVD203 "$cli" evidence verify "$output/incomplete/evidence-manifest.json" --plan "$expected" --for-gate

  jq '(.profiles[] | select(.id == "full") | .producers[] | select(.kind == "coverage") |
    .coverageGate.minLinePercent) = 100' evidence.policy.json > "$output/failing-policy.json"
  refuse failed-threshold ASEVD211 "$cli" evidence run --policy "$output/failing-policy.json" --profile full \
    --solution NamedProfile.slnx --output "$output/failing-coverage"
  jq -e '.passed == false and .thresholds.line == 100' "$output/failing-coverage/coverage/coverage-gate.json" > /dev/null
  run failed-threshold-integrity "$cli" evidence verify "$output/failing-coverage/evidence-manifest.json"
  refuse failed-threshold-gate ASEVD203 "$cli" evidence verify "$output/failing-coverage/evidence-manifest.json" --for-gate

  refuse failed-test ASEVD211 env APPSURFACE_NAMED_PROFILE_FAIL=1 "$cli" evidence run --policy evidence.policy.json --profile full \
    --solution NamedProfile.slnx --output "$output/failing-test"
  jq -e 'any(.ProducerResults[]; .ProducerId == "tests-full" and .Outcome == "Failed")' "$output/failing-test/evidence-manifest.json" > /dev/null
  refuse failed-test-gate ASEVD203 "$cli" evidence verify "$output/failing-test/evidence-manifest.json" --plan "$expected" --for-gate

  jq '.RequestedProfileId = "docs"' "$expected" > "$output/forged-plan.json"
  refuse forged-selector ASEVD209 "$cli" evidence verify "$full/evidence-manifest.json" --plan "$output/forged-plan.json" --for-gate
  cp -R "$full" "$output/missing-artifact"
  receipt="$(jq -r '.ProducerResults[] | select(.ProducerId == "tests-full") | .Artifacts[0].RelativePath' "$full/evidence-manifest.json")"
  test "$receipt" = test/test-receipt.json
  mv "$output/missing-artifact/artifacts/tests-full/$receipt" "$output/removed-test-receipt.json"
  refuse missing-artifact ASEVD213 "$cli" evidence verify "$output/missing-artifact/evidence-manifest.json" --plan "$expected" --for-gate
)

preview_source="$output/preview-source"
preview_archive="$preview_source/ForgeTrust.AppSurface.Cli.$preview_version.nupkg"
mkdir "$preview_source"
cp -- "$preview_package" "$preview_archive"
cmp -s "$preview_package" "$preview_archive"
preview_sha256="$(shasum -a 256 < "$preview_archive" | awk '{ print $1 }')"
run preview-install env NUGET_PACKAGES="$output/preview-packages" "$dotnet" tool install \
  ForgeTrust.AppSurface.Cli --version "$preview_version" --source "$preview_source" --tool-path "$output/preview-tool"
run preview-version "$output/preview-tool/appsurface" --version
test "$(cat "$output/logs/preview-version.log")" = "$preview_version"
prior_commit=48395083899034cfbec5ff82145c93c44d66b2c5
run prior-version "$dotnet" "$prior_cli" --version
test "$(cat "$output/logs/prior-version.log")" = "$prior_version"
# The prior CLI built with Source Link embeds the commit in its informational version.
strings "$prior_cli" | grep -F "$prior_version+$prior_commit" > "$output/logs/prior-version-stamp.log"
prior_sha256="$(shasum -a 256 "$prior_cli" | awk '{ print $1 }')"
for reader in preview prior; do
  if [[ "$reader" = preview ]]; then
    command=("$output/preview-tool/appsurface")
    diagnostic="$preview_diagnostic"
  else
    command=("$dotnet" "$prior_cli")
    diagnostic="$prior_diagnostic"
  fi
  refuse "$reader-adjacent-plan" "$diagnostic" "${command[@]}" evidence verify "$full/evidence-manifest.json"
  refuse "$reader-explicit-plan" "$diagnostic" "${command[@]}" evidence verify "$full/evidence-manifest.json" --plan "$expected"
done

jq -n --arg version "$version" --arg commit "$source_commit" --arg archive "$archive" \
  --arg previewSha256 "$preview_sha256" --arg priorCommit "$prior_commit" --arg priorSha256 "$prior_sha256" \
  --arg previewVersion "$preview_version" --arg priorVersion "$prior_version" \
  --arg previewDiagnostic "$preview_diagnostic" --arg priorDiagnostic "$prior_diagnostic" \
  --arg docsSha "$docs" --argjson quickstartSeconds "$quickstart_seconds" --slurpfile journeys "$output/journeys.jsonl" \
  --argjson staleAdmissionExit "$(cat "$output/logs/stale-attempt-admission.exit")" \
  --argjson freshAdmissionExit "$(cat "$output/logs/fresh-attempt-admission.exit")" \
  --argjson freshGateExit "$(cat "$output/logs/fresh-attempt-gate.exit")" \
  '{passed:true, scope:"local simulated triggers", version:$version, sourceCommit:$commit, archive:$archive,
    quickstartSeconds:$quickstartSeconds, journeys:$journeys,
    retry:{checkoutSha:$docsSha, attempt:2, gatePassed:($freshAdmissionExit == 0 and $freshGateExit == 0),
           staleAdmissionExit:$staleAdmissionExit, freshAdmissionExit:$freshAdmissionExit, freshGateExit:$freshGateExit},
    previewReader:{version:$previewVersion, archiveSha256:$previewSha256},
    priorReader:{version:$priorVersion, sourceCommit:$priorCommit, sha256:$priorSha256},
    olderReaderDiagnostics:{($previewVersion):$previewDiagnostic, "prior-1.1":$priorDiagnostic}}' > "$output/proof.json"
printf 'Named-profile package proof passed. Receipt: %s\n' "$output/proof.json"
