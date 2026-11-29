#!/usr/bin/env bash
# Record the package planner's actual producer selections for reviewed cases.
set -euo pipefail
root="$1"
definition="$2"
validation="$3"
actual="$(jq -er .PlanDigest "$root/plan/evidence-plan.json")"
for scope in coverage native; do
  dotnet "$validation" --operation plan --scope "$scope" --policy "$root/policy.json" \
    --changed-paths "$root/changes/changed-paths.json" --output "$root/$scope"
  jq -e '.producerIds == [] and (.requiresNativeCoverage|not)' "$root/$scope/selection.json" > /dev/null
  if [[ "$ARM" == baseline ]]; then
    expected_plan="$(jq -er --arg key "${scope}PlanDigest" '.[$key]' "$definition")"
    test "$(jq -er .PlanDigest "$root/$scope/evidence-plan.json")" = "$expected_plan"
  fi
done

observations='[]'
case_count="$(jq -er '.selectionQuality.cases | length' "$definition")"
for ((index = 0; index < case_count; index++)); do
  case_name="$(jq -er --argjson index "$index" '.selectionQuality.cases[$index].case' "$definition")"
  path_file="$root/quality-case-$index-paths.json"
  output="$root/quality-case-$index"
  jq -e --argjson index "$index" \
    '.selectionQuality.cases[$index].paths | map({Path:.,Kind:"modified",PreviousPath:null})' \
    "$definition" > "$path_file"
  case_paths="$(jq -c --argjson index "$index" '.selectionQuality.cases[$index].paths | sort' "$definition")"
  fixture_paths="$(jq -c '[.[] | .Path] | sort' "$root/changes/changed-paths.json")"
  if [[ "$fixture_paths" == "$case_paths" ]]; then
    selection_file="$root/plan/selection.json"
  else
    dotnet "$validation" --operation plan --scope packages --policy "$root/policy.json" \
      --changed-paths "$path_file" --output "$output"
    selection_file="$output/selection.json"
  fi
  selection_row="$(jq -c --arg case_name "$case_name" '{
    case: $case_name,
    scope: "packages",
    profileId,
    requiresPackage,
    hasProducers,
    requiresCoverage,
    requiresNativeCoverage,
    requiresPackageChecks,
    producerIds
  }' "$selection_file")"
  observations="$(jq -cn --argjson current "$observations" --argjson row "$selection_row" '$current + [$row]')"
done

jq -n --arg planDigest "$actual" --argjson selections "$observations" \
  '{planDigest:$planDigest,selections:$selections}' > "$root/quality.json"
