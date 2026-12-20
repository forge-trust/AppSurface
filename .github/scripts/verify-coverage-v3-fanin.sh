#!/usr/bin/env bash
set -euo pipefail

native_inputs="${COVERAGE_NATIVE_INPUTS:?Native capture directory is required.}"
fanin="${COVERAGE_FANIN_DIRECTORY:?Fan-in proof directory is required.}"
: "${COVERAGE_V3_DIFF_BASE:?Native v3 fan-in requires the full pinned pull request base.}"
: "${COVERAGE_RUN_ATTEMPT:?The planned coverage evidence attempt is required.}"
source_tree="$(git rev-parse 'HEAD^{tree}')"
expected_report_profile="$(jq -er '.reportProfileId | select(type == "string" and length > 0)' <<<"$COVERAGE_NATIVE_INVENTORY" 2>/dev/null)" || {
  echo "Native producer inventory is missing a valid v3 report profile." >&2
  exit 1
}
expected_collector="$(jq -ce '.collector | select(type == "object"
  and (.packageId | type == "string" and length > 0)
  and (.version | type == "string" and length > 0))' <<<"$COVERAGE_NATIVE_INVENTORY" 2>/dev/null)" || {
  echo "Native producer inventory is missing a valid v3 collector pin." >&2
  exit 1
}
expected_accounting_scope_id="$(jq -er '.accountingScopeId | select(type == "string" and length > 0)' <<<"$COVERAGE_NATIVE_INVENTORY" 2>/dev/null)" || {
  echo "Native producer inventory is missing a valid v3 accounting scope ID." >&2
  exit 1
}
expected_accounting_limits="$(jq -ce '.accountingLimits | select(type == "object"
  and (.maximumAdmittedRecords | type == "number" and . > 0 and . == floor)
  and (.maximumStagedFiles | type == "number" and . > 0 and . == floor))' <<<"$COVERAGE_NATIVE_INVENTORY" 2>/dev/null)" || {
  echo "Native producer inventory is missing valid v3 accounting limits." >&2
  exit 1
}

check_v3_manifest() {
  local manifest_path="$1"
  local producer_id="$2"
  local expected_producer="$3"
  local expected_policy_supplements="$4"
  [[ -s "$manifest_path" ]] || {
    native_failure "$producer_id" "Required v3 capture manifest is missing."
    return 1
  }
  jq -e \
    --arg profile "$expected_report_profile" \
    --arg base "$COVERAGE_V3_DIFF_BASE" \
    --arg scope "$GITHUB_REPOSITORY" \
    --arg run_id "$GITHUB_RUN_ID" \
    --arg attempt "$COVERAGE_RUN_ATTEMPT" \
    --arg source "$COVERAGE_SOURCE_COMMIT" \
    --arg sdk "$COVERAGE_SDK_VERSION" \
    --argjson expected_producer "$expected_producer" \
    --argjson expected_supplements "$expected_policy_supplements" \
    '.schemaVersion == 3 and .producerId == $expected_producer.id
     and .policy.contractVersion == 3 and .policy.reportProfileId == $profile
     and .policy.gate.diffBase == $base and .source.commit == $source
     and .source.sdk == $sdk and .source.configuration == "Release"
     and .run.runScope == $scope and .run.runId == $run_id
     and .run.attempt == ($attempt | tonumber)
     and .policy.gate.patchLineMode == "codecov"
     and ([.policy.supplements[]] | sort_by(.id)) == $expected_supplements
     and .filter == $expected_producer.filter
     and .platform == $expected_producer.nativePlatform' \
    "$manifest_path" >/dev/null 2>&1 || {
      native_failure "$producer_id" "v3 capture manifest validation failed."
      return 1
    }
}

native_failure() {
  local producer_id="$1"
  local diagnostic="$2"
  printf "Native producer '%s': %s\n" "$producer_id" "$diagnostic" >&2
}

check_v3_proof() {
  local proof_path="$1"
  local operation="$2"
  local tree="$3"
  local producer_id="${4:-}"
  local validation
  validation="$(jq -er \
    --arg profile "$expected_report_profile" \
    --arg base "$COVERAGE_V3_DIFF_BASE" \
    --arg scope "$GITHUB_REPOSITORY" \
    --arg run_id "$GITHUB_RUN_ID" \
    --arg attempt "$COVERAGE_RUN_ATTEMPT" \
    --arg source "$COVERAGE_SOURCE_COMMIT" \
    --arg tree "$tree" \
    --arg operation "$operation" \
    --argjson collector "$expected_collector" \
    --arg accounting_scope_id "$expected_accounting_scope_id" \
    --argjson accounting_limits "$expected_accounting_limits" \
    'if (.schemaVersion == 1 and .contractVersion == 3 and .reportProfileId == $profile
     and .collector.packageId == $collector.packageId and .collector.verifiedVersion == $collector.version
     and .operation == $operation and .run.scope == $scope and .run.id == $run_id
     and .run.attempt == ($attempt | tonumber) and .source.commit == $source
     and .source.tree == $tree and .diff.baseCommit == $base and .completed == true) | not
     then "identity"
     elif (.accounting.scopeId == $accounting_scope_id
     and .accounting.logicalOperationBudgetWithinTotalBytes == true
     and (.accounting.maximumAdmittedXmlBytes | type == "number" and . > 0)
     and (.accounting.maximumAdmittedRecords | type == "number" and . > 0 and . <= $accounting_limits.maximumAdmittedRecords)
     and (.accounting.maximumStagedBytes | type == "number" and . > 0)
     and (.accounting.maximumStagedFiles | type == "number" and . > 0 and . <= $accounting_limits.maximumStagedFiles)
     and (.retainedOutput.bytes | type == "number" and . > 0)
     and (.retainedOutput.files | type == "number" and . > 0)
     and (.process.elapsedMilliseconds | type == "number" and . > 0)
     and .process.commandsWithinOperationDeadline == true) | not
     then "accounting"
     else "valid" end' \
    "$proof_path" 2>/dev/null)" || validation=unreadable
  case "$validation" in
    valid) return 0 ;;
    identity) validation="v3 $operation proof identity/completion validation failed." ;;
    accounting) validation="v3 $operation proof accounting validation failed." ;;
    *) validation="Required v3 $operation proof is unreadable." ;;
  esac
  if [[ -n "$producer_id" ]]; then
    native_failure "$producer_id" "$validation"
  else
    echo "$validation" >&2
  fi
  return 1
}

native_capture_manifests=()
while IFS= read -r -d '' manifest_path; do
  native_capture_manifests[${#native_capture_manifests[@]}]="$manifest_path"
done < <(find "$native_inputs" -type f -path '*/capture/manifest.json' -print0)

expected_count="$(jq -er '.cardinality' <<<"$COVERAGE_NATIVE_INVENTORY")"
[[ "${#native_capture_manifests[@]}" -eq "$expected_count" ]] || {
  echo "Native capture manifest count does not match inventory cardinality." >&2
  exit 1
}
actual_producers="$(
  for manifest_path in "${native_capture_manifests[@]}"; do
    jq -r '.producerId' "$manifest_path"
  done | LC_ALL=C sort | tr '\n' ' ' | sed 's/ $//'
)"
expected_sorted="$(jq -er '.producers[].id' <<<"$COVERAGE_NATIVE_INVENTORY" | LC_ALL=C sort | tr '\n' ' ' | sed 's/ $//')"
[[ "$actual_producers" == "$expected_sorted" ]] || {
  echo "Native producer set does not match the inventory." >&2
  exit 1
}

# The policy encoder writes each supplement's project paths in ordinal order.
expected_policy_supplements="$(jq -c '[.producers[] | {id, platform: .nativePlatform, filter, testProjects: (.testProjects | sort)}] | sort_by(.id)' <<<"$COVERAGE_NATIVE_INVENTORY")"
for manifest_path in "${native_capture_manifests[@]}"; do
  producer_id="$(jq -er '.producerId' "$manifest_path" 2>/dev/null)" || {
    echo "Unable to read producer identity from a v3 capture manifest." >&2
    exit 1
  }
  expected_producer="$(jq -ce --arg producer "$producer_id" '.producers[] | select(.id == $producer)' <<<"$COVERAGE_NATIVE_INVENTORY" 2>/dev/null)" || {
    echo "Native capture producer does not match the inventory." >&2
    exit 1
  }
  check_v3_manifest "$manifest_path" "$producer_id" "$expected_producer" "$expected_policy_supplements"
  native_root="${manifest_path%/capture/manifest.json}"
  native_proof="$native_root/shadow-proof.json"
  [[ -s "$native_proof" ]] || {
    native_failure "$producer_id" "Required v3 native proof is missing."
    exit 1
  }
  [[ "$(jq -er '.source.tree' "$manifest_path")" == "$source_tree" ]] || {
    native_failure "$producer_id" "Native capture source tree does not match the checkout."
    exit 1
  }
  check_v3_proof "$native_proof" native "$source_tree" "$producer_id"
  if ! manifest_hash_line="$(sha256sum -b 2>/dev/null < "$manifest_path")" ||
    ! jq -e --arg producer "$producer_id" --arg digest "${manifest_hash_line%% *}" \
      '.captureBinding.producerId == $producer and .captureBinding.manifestSha256 == $digest' \
      "$native_proof" >/dev/null 2>&1; then
    native_failure "$producer_id" "Native proof capture binding does not match the producer and manifest."
    exit 1
  fi
  expected_platform="$(jq -er '.nativePlatform' <<<"$expected_producer")"
  if [[ "$expected_platform" == Darwin ]]; then
    jq -es --slurpfile proof "$native_proof" \
      'length == 1 and (.[0] | (.maximumResidentSetBytes | type == "number" and . > 0)
         and .captureBinding == $proof[0].captureBinding)' "$native_root/darwin-rss.json" >/dev/null 2>&1 || {
      native_failure "$producer_id" "Darwin native RSS evidence is missing, invalid, or does not match the capture."
      exit 1
    }
  else
    jq -e '.process.peakWorkingSetBytes | type == "number" and . > 0' "$native_proof" >/dev/null 2>&1 || {
      native_failure "$producer_id" "Native proof peak working set is missing or invalid."
      exit 1
    }
  fi
  expected_os_arch="$(jq -er '.osArchitecture' <<<"$expected_producer")"
  expected_process_arch="$(jq -er '.processArchitecture' <<<"$expected_producer")"
  jq -e --arg platform "$expected_platform" --arg os_arch "$expected_os_arch" --arg process_arch "$expected_process_arch" \
    '.host.platform == $platform and ($os_arch == "" or .host.osArchitecture == $os_arch) and ($process_arch == "" or .host.processArchitecture == $process_arch)' \
    "$native_proof" >/dev/null 2>&1 || {
      native_failure "$producer_id" "Native proof architecture does not match the inventory."
      exit 1
    }
done

check_v3_proof "$fanin/shadow-proof.json" fanin "$source_tree"
jq -e '.process.peakWorkingSetBytes | type == "number" and . > 0' "$fanin/shadow-proof.json" >/dev/null 2>&1 || {
  echo "Fan-in proof peak working set is missing or invalid." >&2
  exit 1
}
