#!/usr/bin/env bash
set -euo pipefail

if [[ "$#" -ne 1 || -z "${1:-}" ]]; then
  printf 'Usage: bash scripts/export-appsurface-docs.sh OUTPUT\n' >&2
  exit 2
fi

# Run from the repository root after building the AppSurface CLI in Release.
output="$1"
stage_directory="$(mktemp -d "${RUNNER_TEMP:-${TMPDIR:-/tmp}}/appsurface-docs-export.XXXXXX")"
trap 'rm -rf -- "$stage_directory"' EXIT
seeds_file="$stage_directory/seeds.txt"
printf '%s\n' '/' '/docs' > "$seeds_file"

# Project startup includes an isolated publish and the first LikeC4 build.
dotnet run --project Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj -c Release --no-build --no-restore -- \
  docs export \
  --project Web/ForgeTrust.AppSurface.Docs.RepositoryHost/ForgeTrust.AppSurface.Docs.RepositoryHost.csproj \
  --mode cdn \
  --seeds "$seeds_file" \
  --output "$output" \
  --public-origin https://forge-trust.com \
  --startup-timeout-seconds 180 \
  --strict
