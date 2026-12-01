#!/usr/bin/env bash
# Verify the marker log produced by the candidate arm in an isolated fixture checkout.
set -euo pipefail

study="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
fixture="${1:?pass the pinned fixture checkout with its Git history}"
head="$(git -C "$fixture" rev-parse HEAD)"
scratch="$(mktemp -d "${RUNNER_TEMP:-${TMPDIR:-/tmp}}/issue-780-timing.XXXXXXXX")"
trap 'rm -rf -- "$scratch"' EXIT

control="$(cd "$study/../../.." && pwd)"
ln -s "$control" "$scratch/control"
git clone --quiet --shared --no-checkout -- "$fixture" "$scratch/subject"
git -C "$scratch/subject" checkout --quiet --detach "$head"

GITHUB_WORKSPACE="$scratch" RUNNER_TEMP="$scratch" GITHUB_OUTPUT="$scratch/arm-outputs" \
  ARM=candidate PAIR=0 bash "$study/arm.sh" timing-smoke
PYTHONPATH="$study" python3 -B -c 'import sys; from timing import read_phase_totals; print(read_phase_totals(sys.argv[1]))' \
  "$scratch/study/phases"
