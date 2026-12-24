#!/usr/bin/env bash
set -euo pipefail
here=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)
root=${1:?Usage: run.sh ABSOLUTE_FRESH_ROOT CANDIDATE_CLI OLD_CLI}
cli=${2:?Supply the absolute candidate executable path}
old_cli=${3:?Supply the absolute preview.15 executable path}
"$here/create-fixture.sh" "$root"
exec "$here/exercise.sh" "$root" "$cli" "$old_cli"
