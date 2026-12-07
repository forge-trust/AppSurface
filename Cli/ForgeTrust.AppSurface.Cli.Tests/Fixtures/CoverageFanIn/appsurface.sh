#!/usr/bin/env bash
set -euo pipefail
[[ "$1" == coverage && "$2" == gate ]]
shift 2
input= output= patch=false
while [[ "$#" -gt 0 ]]; do
  case "$1" in
    --coverage) input="$2" ;;
    --output) output="$2" ;;
    --min-patch-line) [[ "$2" == 95 ]]; patch=true ;;
    --min-patch-branch) [[ "$2" == 85 ]] ;;
    --min-line) [[ "$2" == 95 ]] ;;
    --min-branch) [[ "$2" == 85 ]] ;;
    --patch-line-mode) [[ "$2" == codecov ]] ;;
    --diff-base) [[ "$2" == HEAD~1 ]] ;;
    *) exit 91 ;;
  esac
  shift 2
done
[[ -f "$input" && "$input" != "$output/coverage.cobertura.xml" ]]
printf '%s\n%s\n' "$input" "$output" >> "$FIXTURE_GATE_CALLS"
mkdir -p "$output"
passed=true
if [[ "$patch" == true && ( "$FIXTURE_OUTCOME" == rejected || "$FIXTURE_OUTCOME" == canonical-patch-rejected ) ]]; then passed=false; fi
if [[ "$patch" == false && ( "$FIXTURE_OUTCOME" == aggregate-rejected || "$FIXTURE_OUTCOME" == canonical-aggregate-rejected ) ]]; then passed=false; fi
printf '{"passed":%s}' "$passed" > "$output/coverage-gate.json"
printf '# Gate: %s\n' "$passed" > "$output/coverage-gate.md"
if [[ "$patch" == true ]]; then
  printf '{}' > "$output/coverage-patch-targets.json"
  printf '# Targets\n' > "$output/coverage-patch-targets.md"
fi
if [[ "$passed" == false ]]; then
  case "$FIXTURE_OUTCOME" in
    canonical-aggregate-rejected) exit 7 ;;
    canonical-patch-rejected) exit 9 ;;
    *) exit 1 ;;
  esac
fi
