#!/usr/bin/env bash
set -euo pipefail
if [[ "$FIXTURE_OUTCOME" == invalid ]]; then exit 2; fi
mkdir -p "$COVERAGE_DOGFOOD_OUTPUT/accepted" "$COVERAGE_DOGFOOD_OUTPUT/composed"
printf '<coverage />' > "$COVERAGE_DOGFOOD_OUTPUT/composed/coverage.cobertura.xml"
printf '<coverage />' > "$COVERAGE_DOGFOOD_OUTPUT/composed/primary-paths.cobertura.xml"
if [[ "$FIXTURE_OUTCOME" == rejected || "$FIXTURE_OUTCOME" == aggregate-rejected ]]; then
  printf '{}' > "$COVERAGE_DOGFOOD_OUTPUT/accepted/rejection.json"
  exit 1
fi
printf '{}' > "$COVERAGE_DOGFOOD_OUTPUT/accepted/acceptance.json"
