#!/usr/bin/env bash
set -euo pipefail
umask 077
here=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)
root=${1:?Usage: exercise.sh ABSOLUTE_FIXTURE_ROOT CANDIDATE_CLI OLD_CLI}
cli=${2:?Supply the absolute candidate executable path}
old_cli=${3:?Supply the absolute preview.15 executable path}
[[ "$root" = /* && "$cli" = /* && -x "$cli" && "$old_cli" = /* && -x "$old_cli" ]] || {
  echo "Absolute paths to the fixture root and both executables are required." >&2; exit 1;
}
export APPSURFACE_TEST_IMAGE=mcr.microsoft.com/dotnet/sdk@sha256:75e4e163eab3277548a21815b44d3ac4aef3ecfd86150ab7543ba9074555dc2e
# Observe real Docker requests and collect synthetic markers after teardown.
# Only this fixture wraps the executable. The controller has no fixture switches.
APPSURFACE_FIXTURE_DOCKER=$(command -v docker)
export APPSURFACE_FIXTURE_DOCKER
export APPSURFACE_FIXTURE_CHECK="$here/check.py"
mkdir "$root/observer"
cp "$here/observe-docker.sh" "$root/observer/docker"
export GITHUB_REPOSITORY=${GITHUB_REPOSITORY:-forge-trust/AppSurface}
export GITHUB_RUN_ID=${GITHUB_RUN_ID:-958}
export GITHUB_RUN_ATTEMPT=${GITHUB_RUN_ATTEMPT:-1}
export APPSURFACE_TEST_FEED="$root/feed"
export TIMEFORMAT='elapsed %3R seconds'
mkdir "$root/logs"
started=$SECONDS

invoke() {
  local checkout=$1
  shift
  (cd "$checkout" && PATH="$root/observer:$PATH" "$cli" evidence "$@")
}

timed() {
  local label=$1
  shift
  echo "Stage $label"
  time "$@"
}

pin_record() {
  python3 - "$1" <<'PY'
import hashlib
import pathlib
import sys
print(hashlib.sha256(pathlib.Path(sys.argv[1]).read_bytes()).hexdigest())
PY
}

expect_rejection() {
  local label=$1 pattern=$2
  shift 2
  local log="$root/logs/$label.log"
  echo "Stage $label"
  if { time "$@"; } >"$log" 2>&1; then
    echo "$label unexpectedly succeeded" >&2; exit 1
  fi
  if ! grep -Eiq "$pattern" "$log"; then
    echo "$label failed without the expected reason. See $log" >&2; exit 1
  fi
  echo "$label rejected as expected"
}

bound() {
  local checkout=$1 record=$2 pin=$3
  shift 3
  invoke "$checkout" "$@" --test-build "$record" --expected-test-build-sha256 "$pin"
}

baseline() (
  local checkout="$root/fixture" record="$root/prepared-baseline/test-build.json" pin
  export APPSURFACE_TEST_STATE="$root/state-baseline"
  export APPSURFACE_TEST_REVISION
  APPSURFACE_TEST_REVISION=$(git -C "$checkout" rev-parse HEAD)
  timed "baseline prepare" invoke "$checkout" prepare-tests --policy evidence.policy.json --profile pilot \
    --locked-mode --output "$root/prepared-baseline"
  pin=$(pin_record "$record")
  local -a launch=(bound "$checkout" "$record" "$pin")
  local -a gate=("${launch[@]}" verify "$root/run/evidence-manifest.json" --plan "$root/expected/evidence-plan.json" --for-gate)
  before=$(python3 "$here/check.py" inventory "$APPSURFACE_TEST_STATE/source")
  timed "explain" "${launch[@]}" explain --policy evidence.policy.json --profile pilot --output "$root/expected"
  timed "run" "${launch[@]}" run --policy evidence.policy.json --profile pilot --output "$root/run"
  python3 "$here/check.py" markers "$APPSURFACE_TEST_STATE"
  cmp "$root/expected/evidence-plan.json" "$root/run/evidence-plan.json"
  timed "gate" "${gate[@]}"
  after=$(python3 "$here/check.py" inventory "$APPSURFACE_TEST_STATE/source")
  [[ "$before" == "$after" ]] || { echo "Build outputs changed after preparation" >&2; exit 1; }

  # Clone the sealed source at the original logical path. The controller, record,
  # pins, checkout, result and expected plan stay in place throughout both gates.
  state="$APPSURFACE_TEST_STATE"
  source_tree="$state/source"
  native=tests/Pilot.Tests/bin/Release/net10.0/libpilot_native.so
  mv "$source_tree" "$root/pristine"
  cp -Rp "$root/pristine" "$source_tree"
  cmp "$root/pristine/$native" "$source_tree/$native"
  cp "$state/result.pin" "$root/original-result.pin"
  timed "unchanged clone gate" "${gate[@]}"
  python3 - "$source_tree/$native" <<'PY'
import os
import pathlib
import sys
import tempfile

path = pathlib.Path(sys.argv[1])
mode = path.stat().st_mode & 0o777
with tempfile.NamedTemporaryFile(dir=path.parent, delete=False) as replacement:
    replacement.write(path.read_bytes() + b"\0")
    temporary = replacement.name
os.chmod(temporary, mode)
os.replace(temporary, path)
PY
  python3 "$here/check.py" substitution "$state" "$root/pristine" "$native"
  expect_rejection "changed gate" 'output inventory mismatch' "${gate[@]}"
  cmp "$state/result.pin" "$root/original-result.pin"
  [[ "$(pin_record "$record")" == "$pin" ]]
  # Return only the pristine build tree, without writing either pin. A second
  # command must lose the lease, and cancelling the owner must revoke success.
  mv "$source_tree" "$root/substituted"
  mv "$root/pristine" "$source_tree"
  (
    cd "$checkout"
    PATH="$root/observer:$PATH" python3 "$here/handoff.py" "$cli" evidence run \
      --policy evidence.policy.json --profile pilot --output "$root/interrupted" \
      --test-build "$record" --expected-test-build-sha256 "$pin"
  )
  expect_rejection "cancelled stale gate" 'ASEVD223:.*\(verification\)' "${gate[@]}"
  mv "$source_tree" "$root/pristine"
  mv "$root/substituted" "$source_tree"
  expect_rejection "changed run" 'output inventory mismatch' "${launch[@]}" run --policy evidence.policy.json \
    --profile pilot --output "$root/run-rejected"
  mv "$state" "$root/retired"
  expect_rejection "lost controller" 'ASEVD223:.*\(worker state\)' "${gate[@]}"
)

unsafe_native() (
  checkout="$root/unsafe-fixture"
  export APPSURFACE_TEST_STATE="$root/state-unsafe"
  export APPSURFACE_TEST_REVISION
  APPSURFACE_TEST_REVISION=$(git -C "$checkout" rev-parse HEAD)
  expect_rejection "unsafe native" '^ASEVD223: Protected test build rejected \(native dependencies\)\.' \
    invoke "$checkout" prepare-tests --policy evidence.policy.json \
    --profile pilot --locked-mode --output "$root/prepared-unsafe"
  python3 "$here/check.py" native-rejection "$APPSURFACE_TEST_STATE"
)

# The old package must first accept the ordinary policy, then reject the new shape.
old_invoke() {
  local checkout=$1
  shift
  (cd "$checkout" && "$old_cli" evidence "$@")
}

compatibility() (
  timed "old reader ordinary policy" old_invoke "$root/ordinary-fixture" explain --policy evidence.policy.json \
    --path tests/Pilot.Tests/Sample.cs --output "$root/old-ordinary"
  expect_rejection "old reader prebuilt policy" '^ASEVD205:.*\.test\.projects\[0\]\.path' old_invoke "$root/fixture" explain --policy evidence.policy.json \
    --path tests/Pilot.Tests/Sample.cs --output "$root/old-prebuilt"
)

# This isolated rollback performs an ordinary restore and build. The native control
# and /proc/self/maps assertion require Linux, including on a macOS controller.
ordinary() {
  local checkout="$root/ordinary-fixture"
  if [[ "$(uname -s)" == Linux ]]; then
    invoke "$checkout" "$@"
    return
  fi
  local tool payload
  tool=$(cd "$(dirname "$cli")" && pwd -P)
  payload=$(find "$tool" -name ForgeTrust.AppSurface.Cli.dll -type f)
  [[ -f "$payload" ]] || { echo 'Expected one installed CLI payload.' >&2; exit 1; }
  docker run --rm --platform linux/arm64 --network none --read-only --cap-drop ALL \
    --security-opt no-new-privileges --tmpfs /tmp --user "$(id -u):$(id -g)" \
    --mount "type=bind,source=$tool,target=/tool,readonly" \
    --mount "type=bind,source=$checkout,target=/checkout" \
    --mount "type=bind,source=$root/feed,target=/feed,readonly" \
    --mount "type=bind,source=$root/ordinary-run,target=$root/ordinary-run" \
    -e HOME=/tmp -e DOTNET_CLI_HOME=/tmp -e DOTNET_NOLOGO=1 -e RestoreSources=/feed \
    -e NUGET_PACKAGES=/tmp/packages -e APPSURFACE_FIXTURE_MARKER_PATH=/tmp/ordinary-markers \
    --workdir /checkout --entrypoint dotnet "$APPSURFACE_TEST_IMAGE" \
    "/tool/${payload#"$tool/"}" evidence "$@"
}

rollback() (
  mkdir "$root/ordinary-run"
  unset APPSURFACE_TEST_STATE APPSURFACE_TEST_FEED APPSURFACE_TEST_REVISION
  export NUGET_PACKAGES="$root/stage/packages"
  export RestoreSources="$root/feed"
  export APPSURFACE_FIXTURE_MARKER_PATH="$root/ordinary-markers"
  timed "ordinary rollback" ordinary run --policy evidence.policy.json --profile pilot --locked-mode --output "$root/ordinary-run"
  timed "ordinary gate" ordinary verify "$root/ordinary-run/evidence-manifest.json" \
    --plan "$root/ordinary-run/evidence-plan.json" --for-gate
)

baseline
unsafe_native
compatibility
rollback
echo "Fixture exercise completed in $((SECONDS - started)) seconds"
