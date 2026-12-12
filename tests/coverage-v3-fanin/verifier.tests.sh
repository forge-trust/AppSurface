#!/usr/bin/env bash
set -euo pipefail

repository="$(git rev-parse --show-toplevel)"
cd "$repository"

verifier=".github/scripts/verify-coverage-v3-fanin.sh"
verifier_bash="$(command -v bash)"
if [[ -x /opt/homebrew/bin/bash ]]; then
  verifier_bash=/opt/homebrew/bin/bash
elif [[ -x /usr/local/bin/bash ]]; then
  verifier_bash=/usr/local/bin/bash
fi

temporary_root="$(mktemp -d "${TMPDIR:-/tmp}/coverage-v3-fanin-tests.XXXXXX")"
fixture_root="$temporary_root/fixtures with spaces"
mkdir -p "$fixture_root"
cleanup() {
  rm -rf "$temporary_root"
}
trap cleanup EXIT HUP INT TERM

source_commit="$(git rev-parse HEAD)"
source_tree="$(git rev-parse 'HEAD^{tree}')"
sdk_version="$(jq -er '.sdk.version' global.json)"
diff_base=0123456789abcdef0123456789abcdef01234567
run_scope=forge-trust/AppSurface
run_id=123456789
run_attempt=2
collector_package=coverlet.collector
qualified_collector_version=10.0.1
fixture_accounting_scope_id=fixture-operation-budget-v1

write_proof() {
  local output_path="$1"
  local operation="$2"
  local platform="$3"
  local os_architecture="$4"
  local process_architecture="$5"
  local report_profile="$6"
  local collector_version="$7"
  local producer_id="${8:-}"
  local manifest_hash_line=""
  if [[ -n "$producer_id" ]]; then
    manifest_hash_line="$(sha256sum -b < "$9")" || return 1
  fi

  jq -n \
    --arg profile "$report_profile" \
    --arg collector_package "$collector_package" \
    --arg collector_version "$collector_version" \
    --arg operation "$operation" \
    --arg producer "$producer_id" \
    --arg manifest_sha256 "${manifest_hash_line%% *}" \
    --arg scope "$run_scope" \
    --arg run_id "$run_id" \
    --arg source "$source_commit" \
    --arg tree "$source_tree" \
    --arg base "$diff_base" \
    --arg platform "$platform" \
    --arg os_architecture "$os_architecture" \
    --arg process_architecture "$process_architecture" \
    --arg accounting_scope_id "$fixture_accounting_scope_id" \
    --argjson attempt "$run_attempt" \
    '{schemaVersion: 1, contractVersion: 3, reportProfileId: $profile,
      collector: {packageId: $collector_package, verifiedVersion: $collector_version},
      operation: $operation,
      run: {scope: $scope, id: $run_id, attempt: $attempt},
      source: {commit: $source, tree: $tree},
      diff: {baseCommit: $base},
      completed: true,
      accounting: {scopeId: $accounting_scope_id, scope: "Logical budget per operation.",
        logicalOperationBudgetWithinTotalBytes: true,
        maximumAdmittedXmlBytes: 1000000, maximumAdmittedRecords: 200000,
        maximumStagedBytes: 1000000, maximumStagedFiles: 1000},
      retainedOutput: {bytes: 1000, files: 2},
      process: {elapsedMilliseconds: 500, commandsWithinOperationDeadline: true,
        peakWorkingSetBytes: 8000000},
      host: {platform: $platform,
        osArchitecture: (if $os_architecture == "" then "X64" else $os_architecture end),
        processArchitecture: (if $process_architecture == "" then "X64" else $process_architecture end)}}
     + (if $producer == "" then {} else
          {captureBinding: {producerId: $producer, manifestSha256: $manifest_sha256}} end)' \
    > "$output_path"
}

make_fixture() {
  local scenario="$1"
  local root="$fixture_root/$scenario/fixture root"
  local producer
  local producer_root
  local platform
  local os_architecture
  local process_architecture
  local filter
  local manifest_profile
  local report_profile=coverlet-collector-cobertura-async-v1
  local producer_count=5
  local collector_version="$qualified_collector_version"
  if [[ "$scenario" == accepted-baseline ]]; then
    report_profile=coverlet-collector-cobertura-v1
    producer_count=3
  fi
  if [[ "$scenario" == accepted-alternate-collector-pin ]]; then
    collector_version=99.0.0-fixture
  fi

  mkdir -p "$root/native captures" "$root/fanin proof"
  jq --arg profile "$report_profile" --argjson count "$producer_count" \
    --arg collector_package "$collector_package" --arg collector_version "$collector_version" \
    --arg accounting_scope_id "$fixture_accounting_scope_id" \
    '{reportProfileId: $profile, cardinality: $count, accountingScopeId: $accounting_scope_id,
      accountingLimits: {maximumAdmittedRecords: 4000000, maximumStagedFiles: 10000},
      collector: {packageId: $collector_package, version: $collector_version}, producers: .producers[:$count]}' \
    > "$root/native-inventory.json" <<'JSON'
{"producers":[
  {"id":"linux","nativePlatform":"Linux","osArchitecture":"","processArchitecture":"","testProjects":["tests/Linux.Tests.csproj"],"filter":"FullyQualifiedName~NativeCoverageFixtureTests"},
  {"id":"windows","nativePlatform":"Windows","osArchitecture":"","processArchitecture":"","testProjects":["tests/Windows.Tests.csproj"],"filter":"FullyQualifiedName~NativeCoverageFixtureTests"},
  {"id":"darwin","nativePlatform":"Darwin","osArchitecture":"","processArchitecture":"","testProjects":["tests/Darwin.Tests.csproj"],"filter":"FullyQualifiedName~NativeCoverageFixtureTests"},
  {"id":"darwin-arm64-keycloak","nativePlatform":"Darwin","osArchitecture":"Arm64","processArchitecture":"Arm64","testProjects":["tests/Keycloak.Aspire.Tests.csproj","tests/Keycloak.Tests.csproj"],"filter":"FullyQualifiedName~KeycloakArm64FixtureTests"},
  {"id":"linux-arm64-keycloak","nativePlatform":"Linux","osArchitecture":"Arm64","processArchitecture":"Arm64","testProjects":["tests/Keycloak.Aspire.Tests.csproj"],"filter":"FullyQualifiedName~KeycloakLinuxArm64FixtureTests"}
]}
JSON

  while IFS= read -r producer; do
    producer_root="$root/native captures/$producer"
    mkdir -p "$producer_root/capture"
    platform="$(jq -er --arg producer "$producer" '.producers[] | select(.id == $producer) | .nativePlatform' "$root/native-inventory.json")"
    os_architecture="$(jq -er --arg producer "$producer" '.producers[] | select(.id == $producer) | .osArchitecture' "$root/native-inventory.json")"
    process_architecture="$(jq -er --arg producer "$producer" '.producers[] | select(.id == $producer) | .processArchitecture' "$root/native-inventory.json")"
    filter="$(jq -er --arg producer "$producer" '.producers[] | select(.id == $producer) | .filter' "$root/native-inventory.json")"
    manifest_profile="$report_profile"
    if [[ "$scenario" == wrong-manifest-profile && "$producer" == linux ]]; then
      manifest_profile=wrong-profile
    fi

    jq -n \
      --argjson inventory "$(cat "$root/native-inventory.json")" \
      --arg producer "$producer" \
      --arg profile "$manifest_profile" \
      --arg base "$diff_base" \
      --arg source "$source_commit" \
      --arg tree "$source_tree" \
      --arg sdk "$sdk_version" \
      --arg scope "$run_scope" \
      --arg run_id "$run_id" \
      --arg platform "$platform" \
      --arg filter "$filter" \
      --argjson attempt "$run_attempt" \
      '{schemaVersion: 3, producerId: $producer,
        policy: {contractVersion: 3, reportProfileId: $profile,
          gate: {diffBase: $base, patchLineMode: "codecov"},
          supplements: [$inventory.producers[] | {id, platform: .nativePlatform, filter, testProjects}]},
        source: {commit: $source, tree: $tree, sdk: $sdk, configuration: "Release"},
        run: {runScope: $scope, runId: $run_id, attempt: $attempt},
        filter: $filter, platform: $platform}' \
      > "$producer_root/capture/manifest.json"

    if [[ "$scenario" != missing-native-proof || "$producer" != linux ]]; then
      write_proof "$producer_root/shadow-proof.json" native "$platform" "$os_architecture" \
        "$process_architecture" "$report_profile" "$collector_version" "$producer" "$producer_root/capture/manifest.json"
    fi
    if [[ "$platform" == Darwin && ! ( "$scenario" == missing-darwin-rss && "$producer" == darwin ) ]]; then
      jq '{maximumResidentSetBytes: 12000000, captureBinding}' \
        "$producer_root/shadow-proof.json" > "$producer_root/darwin-rss.json"
    fi
  done < <(jq -r '.producers[].id' "$root/native-inventory.json")

  local fanin_operation=fanin
  if [[ "$scenario" == wrong-fanin-operation ]]; then
    fanin_operation=compose
  fi
  write_proof "$root/fanin proof/shadow-proof.json" "$fanin_operation" Linux X64 X64 "$report_profile" "$collector_version"

  case "$scenario" in
    missing-inventory-profile)
      jq 'del(.reportProfileId)' "$root/native-inventory.json" > "$root/mutated.json"
      mv "$root/mutated.json" "$root/native-inventory.json"
      ;;
    missing-inventory-collector)
      jq 'del(.collector.version)' "$root/native-inventory.json" > "$root/mutated.json"
      mv "$root/mutated.json" "$root/native-inventory.json"
      ;;
    missing-inventory-accounting-scope)
      jq 'del(.accountingScopeId)' "$root/native-inventory.json" > "$root/mutated.json"
      mv "$root/mutated.json" "$root/native-inventory.json"
      ;;
    missing-inventory-accounting-limit)
      jq 'del(.accountingLimits.maximumStagedFiles)' "$root/native-inventory.json" > "$root/mutated.json"
      mv "$root/mutated.json" "$root/native-inventory.json"
      ;;
    invalid-inventory-accounting-limit)
      jq '.accountingLimits.maximumStagedFiles = 1.5' "$root/native-inventory.json" > "$root/mutated.json"
      mv "$root/mutated.json" "$root/native-inventory.json"
      ;;
    extra-manifest)
      mkdir -p "$root/native captures/extra/capture"
      cp "$root/native captures/linux/capture/manifest.json" "$root/native captures/extra/capture/manifest.json"
      ;;
    unexpected-producer)
      jq '.producerId = "unexpected /private/tmp/untrusted-producer"' "$root/native captures/linux/capture/manifest.json" > "$root/unexpected.json"
      mv "$root/unexpected.json" "$root/native captures/linux/capture/manifest.json"
      ;;
    wrong-manifest-filter)
      jq '.filter = "FullyQualifiedName~NativeCoverageFixtureTests"' "$root/native captures/darwin-arm64-keycloak/capture/manifest.json" > "$root/mutated.json"
      mv "$root/mutated.json" "$root/native captures/darwin-arm64-keycloak/capture/manifest.json"
      ;;
    wrong-manifest-platform)
      jq '.platform = "Darwin"' "$root/native captures/linux-arm64-keycloak/capture/manifest.json" > "$root/mutated.json"
      mv "$root/mutated.json" "$root/native captures/linux-arm64-keycloak/capture/manifest.json"
      ;;
    wrong-proof-run-id)
      jq '.run.id = "999999999"' "$root/native captures/linux/shadow-proof.json" > "$root/mutated.json"
      mv "$root/mutated.json" "$root/native captures/linux/shadow-proof.json"
      ;;
    wrong-proof-collector-version)
      jq '.collector.verifiedVersion = "99.0.0-fixture"' "$root/native captures/linux/shadow-proof.json" > "$root/mutated.json"
      mv "$root/mutated.json" "$root/native captures/linux/shadow-proof.json"
      ;;
    swapped-darwin-proof)
      cp "$root/native captures/darwin-arm64-keycloak/shadow-proof.json" "$root/native captures/darwin/shadow-proof.json"
      ;;
    wrong-capture-binding-producer)
      jq '.captureBinding.producerId = "darwin-arm64-keycloak"' "$root/native captures/darwin/shadow-proof.json" > "$root/mutated.json"
      mv "$root/mutated.json" "$root/native captures/darwin/shadow-proof.json"
      ;;
    changed-capture-manifest-bytes)
      printf '\n' >> "$root/native captures/linux-arm64-keycloak/capture/manifest.json"
      ;;
    swapped-darwin-rss)
      cp "$root/native captures/darwin-arm64-keycloak/darwin-rss.json" "$root/native captures/darwin/darwin-rss.json"
      ;;
    wrong-darwin-rss-producer)
      jq '.captureBinding.producerId = "darwin"' "$root/native captures/darwin-arm64-keycloak/darwin-rss.json" > "$root/mutated.json"
      mv "$root/mutated.json" "$root/native captures/darwin-arm64-keycloak/darwin-rss.json"
      ;;
    wrong-darwin-rss-manifest)
      jq '.captureBinding.manifestSha256 = "0000000000000000000000000000000000000000000000000000000000000000"' \
        "$root/native captures/darwin-arm64-keycloak/darwin-rss.json" > "$root/mutated.json"
      mv "$root/mutated.json" "$root/native captures/darwin-arm64-keycloak/darwin-rss.json"
      ;;
    wrong-fanin-proof-profile)
      jq '.reportProfileId = "coverlet-collector-cobertura-v1"' "$root/fanin proof/shadow-proof.json" > "$root/mutated.json"
      mv "$root/mutated.json" "$root/fanin proof/shadow-proof.json"
      ;;
    accepted-rephrased-accounting-scope)
      jq '.accounting.scope = "Counts streams, distinct Git blobs, retained inputs, and staged publication."' \
        "$root/native captures/linux-arm64-keycloak/shadow-proof.json" > "$root/mutated.json"
      mv "$root/mutated.json" "$root/native captures/linux-arm64-keycloak/shadow-proof.json"
      ;;
    missing-fanin-accounting-scope-id)
      jq 'del(.accounting.scopeId)' "$root/fanin proof/shadow-proof.json" > "$root/mutated.json"
      mv "$root/mutated.json" "$root/fanin proof/shadow-proof.json"
      ;;
    wrong-native-accounting-scope-id)
      jq '.accounting.scopeId = "unrecognized-scope"' "$root/native captures/linux-arm64-keycloak/shadow-proof.json" > "$root/mutated.json"
      mv "$root/mutated.json" "$root/native captures/linux-arm64-keycloak/shadow-proof.json"
      ;;
    accepted-accounting-at-limits)
      jq '.accounting.maximumAdmittedRecords = 4000000 | .accounting.maximumStagedFiles = 10000' \
        "$root/fanin proof/shadow-proof.json" > "$root/mutated.json"
      mv "$root/mutated.json" "$root/fanin proof/shadow-proof.json"
      ;;
    accounting-record-limit)
      jq '.accounting.maximumAdmittedRecords = 4000001' "$root/native captures/linux/shadow-proof.json" > "$root/mutated.json"
      mv "$root/mutated.json" "$root/native captures/linux/shadow-proof.json"
      ;;
    accounting-staged-file-limit)
      jq '.accounting.maximumStagedFiles = 10001' "$root/fanin proof/shadow-proof.json" > "$root/mutated.json"
      mv "$root/mutated.json" "$root/fanin proof/shadow-proof.json"
      ;;
    accounting-planned-limit)
      jq '.accountingLimits.maximumStagedFiles = 1000' "$root/native-inventory.json" > "$root/mutated.json"
      mv "$root/mutated.json" "$root/native-inventory.json"
      jq '.accounting.maximumStagedFiles = 1001' "$root/fanin proof/shadow-proof.json" > "$root/mutated.json"
      mv "$root/mutated.json" "$root/fanin proof/shadow-proof.json"
      ;;
    arm64-process-architecture)
      jq '.host.processArchitecture = "X64"' "$root/native captures/linux-arm64-keycloak/shadow-proof.json" > "$root/mutated.json"
      mv "$root/mutated.json" "$root/native captures/linux-arm64-keycloak/shadow-proof.json"
      ;;
    missing-native-proof)
      ;;
    missing-darwin-rss)
      ;;
    wrong-fanin-operation)
      ;;
  esac

  printf '%s\n' "$root"
}

run_verifier() {
  local root="$1"
  env \
    COVERAGE_NATIVE_INVENTORY="$(cat "$root/native-inventory.json")" \
    COVERAGE_NATIVE_INPUTS="$root/native captures" \
    COVERAGE_FANIN_DIRECTORY="$root/fanin proof" \
    COVERAGE_V3_DIFF_BASE="$diff_base" \
    COVERAGE_SOURCE_COMMIT="$source_commit" \
    COVERAGE_SDK_VERSION="$sdk_version" \
    GITHUB_REPOSITORY="$run_scope" \
    GITHUB_RUN_ID="$run_id" \
    GITHUB_RUN_ATTEMPT="$((run_attempt + 1))" \
    COVERAGE_RUN_ATTEMPT="$run_attempt" \
    "$verifier_bash" "$verifier"
}

assert_accepted() {
  local scenario="$1"
  local root="$2"
  if run_verifier "$root" > "$root/verifier.log" 2>&1; then
    printf 'PASS accepted: %s with spaced paths\n' "$scenario"
  else
    cat "$root/verifier.log" >&2
    echo "Expected verifier acceptance for fixture '$scenario'." >&2
    return 1
  fi
}

assert_rejected() {
  local scenario="$1"
  local root="$2"
  local expected_diagnostic="$3"
  if run_verifier "$root" > "$root/verifier.log" 2>&1; then
    echo "Expected verifier rejection for fixture '$scenario'." >&2
    return 1
  fi
  local actual_diagnostic
  actual_diagnostic="$(cat "$root/verifier.log")"
  if [[ "$actual_diagnostic" != "$expected_diagnostic" ]]; then
    printf 'Expected diagnostic: %s\n' "$expected_diagnostic" >&2
    printf 'Actual verifier output:\n%s\n' "$actual_diagnostic" >&2
    return 1
  fi
  printf 'PASS rejected: %s\n' "$scenario"
}

expected_rejection_diagnostic() {
  case "$1" in
    missing-inventory-profile)
      printf '%s' 'Native producer inventory is missing a valid v3 report profile.'
      ;;
    missing-inventory-collector)
      printf '%s' 'Native producer inventory is missing a valid v3 collector pin.'
      ;;
    missing-inventory-accounting-scope)
      printf '%s' 'Native producer inventory is missing a valid v3 accounting scope ID.'
      ;;
    missing-inventory-accounting-limit|invalid-inventory-accounting-limit)
      printf '%s' 'Native producer inventory is missing valid v3 accounting limits.'
      ;;
    extra-manifest)
      printf '%s' 'Native capture manifest count does not match inventory cardinality.'
      ;;
    unexpected-producer)
      printf '%s' 'Native producer set does not match the inventory.'
      ;;
    wrong-manifest-profile)
      printf '%s' "Native producer 'linux': v3 capture manifest validation failed."
      ;;
    wrong-manifest-filter)
      printf '%s' "Native producer 'darwin-arm64-keycloak': v3 capture manifest validation failed."
      ;;
    wrong-manifest-platform)
      printf '%s' "Native producer 'linux-arm64-keycloak': v3 capture manifest validation failed."
      ;;
    wrong-proof-run-id|wrong-proof-collector-version)
      printf '%s' "Native producer 'linux': v3 native proof identity/completion validation failed."
      ;;
    swapped-darwin-proof|wrong-capture-binding-producer)
      printf '%s' "Native producer 'darwin': Native proof capture binding does not match the producer and manifest."
      ;;
    changed-capture-manifest-bytes)
      printf '%s' "Native producer 'linux-arm64-keycloak': Native proof capture binding does not match the producer and manifest."
      ;;
    missing-fanin-accounting-scope-id|accounting-staged-file-limit|accounting-planned-limit)
      printf '%s' 'v3 fanin proof accounting validation failed.'
      ;;
    wrong-native-accounting-scope-id)
      printf '%s' "Native producer 'linux-arm64-keycloak': v3 native proof accounting validation failed."
      ;;
    accounting-record-limit)
      printf '%s' "Native producer 'linux': v3 native proof accounting validation failed."
      ;;
    arm64-process-architecture)
      printf '%s' "Native producer 'linux-arm64-keycloak': Native proof architecture does not match the inventory."
      ;;
    missing-native-proof)
      printf '%s' "Native producer 'linux': Required v3 native proof is missing."
      ;;
    missing-darwin-rss|swapped-darwin-rss)
      printf '%s' "Native producer 'darwin': Darwin native RSS evidence is missing, invalid, or does not match the capture."
      ;;
    wrong-darwin-rss-producer|wrong-darwin-rss-manifest)
      printf '%s' "Native producer 'darwin-arm64-keycloak': Darwin native RSS evidence is missing, invalid, or does not match the capture."
      ;;
    wrong-fanin-operation|wrong-fanin-proof-profile)
      printf '%s' 'v3 fanin proof identity/completion validation failed.'
      ;;
    *)
      echo "No expected diagnostic is defined for fixture '$1'." >&2
      return 1
      ;;
  esac
}

for scenario in accepted-baseline accepted-arm64 accepted-alternate-collector-pin \
  accepted-rephrased-accounting-scope accepted-accounting-at-limits; do
  fixture="$(make_fixture "$scenario")"
  assert_accepted "$scenario" "$fixture"
done

for scenario in \
  missing-inventory-profile \
  missing-inventory-collector \
  missing-inventory-accounting-scope \
  missing-inventory-accounting-limit \
  invalid-inventory-accounting-limit \
  extra-manifest \
  unexpected-producer \
  wrong-manifest-profile \
  wrong-manifest-filter \
  wrong-manifest-platform \
  wrong-proof-run-id \
  wrong-proof-collector-version \
  swapped-darwin-proof \
  wrong-capture-binding-producer \
  changed-capture-manifest-bytes \
  swapped-darwin-rss \
  wrong-darwin-rss-producer \
  wrong-darwin-rss-manifest \
  wrong-fanin-proof-profile \
  missing-fanin-accounting-scope-id \
  wrong-native-accounting-scope-id \
  accounting-record-limit \
  accounting-staged-file-limit \
  accounting-planned-limit \
  arm64-process-architecture \
  missing-native-proof \
  missing-darwin-rss \
  wrong-fanin-operation; do
  fixture="$(make_fixture "$scenario")"
  assert_rejected "$scenario" "$fixture" "$(expected_rejection_diagnostic "$scenario")"
done
