#!/usr/bin/env bash
set -euo pipefail
umask 077
templates=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)
repository=$(cd "$templates/../../.." && pwd -P)
root=${1:?Usage: create-fixture.sh ABSOLUTE_FRESH_ROOT}
gcc_image=docker.io/library/gcc@sha256:b99b86a28812b1e6453a231a947dc43d76fe192788a12f344a9b568bf9f5d24c
[[ "$root" = /* && ! -e "$root" ]] || { echo "Fixture root must be an absent absolute path." >&2; exit 1; }
case "$(uname -s):$(uname -m)" in
  Linux:aarch64|Linux:arm64|Darwin:arm64) ;;
  *) echo "Use Linux ARM64 or an ARM64 Mac with Docker." >&2; exit 1 ;;
esac
mkdir "$root"
stage="$root/stage"
repo="$root/fixture"
mkdir -p "$stage/control" "$stage/native" "$stage/pack" "$repo/assets" "$repo/tests/Pilot.Tests" "$root/feed"
cp "$templates/Control.cs.txt" "$stage/control/Control.cs"
cp "$templates/Control.csproj.txt" "$stage/control/Control.csproj"
dotnet build "$stage/control/Control.csproj" --configuration Release
dotnet pack "$stage/control/Control.csproj" --configuration Release --no-build --output "$stage/pack"
cp "$templates/native.c.txt" "$stage/native/native.c"
cp "$templates/transitive.c.txt" "$stage/native/transitive.c"
cp "$templates/redirect.c.txt" "$stage/native/redirect.c"

# Build the controls outside the protected checkout. Docker is used only for
# compilation on macOS; the test containers never receive a daemon socket.
compile_native() {
  gcc -shared -fPIC -Wl,-soname,libpilot_native.so -o "$1/libpilot_native.so" "$1/native.c"
  gcc -shared -fPIC -Wl,-soname,libpilot_transitive.so -o "$1/libpilot_transitive.so" "$1/transitive.c"
  gcc -shared -fPIC -Wl,-soname,libpilot_native.so -Wl,-rpath,/tmp -o "$1/redirect.so" "$1/redirect.c" -L"$1" -lpilot_transitive
}
if [[ "$(uname -s)" == Linux ]]; then
  compile_native "$stage/native"
else
  docker run --rm --platform linux/arm64 --network none --read-only --tmpfs /tmp --user "$(id -u):$(id -g)" \
    --mount "type=bind,source=$stage/native,target=/work" --entrypoint /bin/sh "$gcc_image" -ec '
      gcc -shared -fPIC -Wl,-soname,libpilot_native.so -o /work/libpilot_native.so /work/native.c
      gcc -shared -fPIC -Wl,-soname,libpilot_transitive.so -o /work/libpilot_transitive.so /work/transitive.c
      gcc -shared -fPIC -Wl,-soname,libpilot_native.so -Wl,-rpath,/tmp -o /work/redirect.so /work/redirect.c -L/work -lpilot_transitive
    '
fi
cp "$stage/native/libpilot_native.so" "$repo/assets/"
cp "$templates/Pilot.Tests.csproj.txt" "$repo/tests/Pilot.Tests/Pilot.Tests.csproj"
cp "$repository/tests/ForgeTrust.AppSurface.Testing/TestPathUtils.cs" "$repo/tests/Pilot.Tests/TestPathUtils.cs"
cp "$templates/policy.json.txt" "$repo/evidence.policy.json"
printf '<Project />\n' > "$repo/Directory.Build.props"
printf '<Project />\n' > "$repo/Directory.Build.targets"
printf '<Project />\n' > "$repo/Directory.Packages.props"
python3 - "$templates/Sample.cs.txt" "$repo" "$stage/control/bin/Release/net10.0/Pilot.Control.dll" <<'PY'
import hashlib
import pathlib
import sys

template, repo, managed = map(pathlib.Path, sys.argv[1:])
source = template.read_text()
for token, path in (("MANAGED_SHA256", managed), ("NATIVE_SHA256", repo / "assets" / "libpilot_native.so")):
    source = source.replace(token, hashlib.sha256(path.read_bytes()).hexdigest())
(repo / "tests" / "Pilot.Tests" / "Sample.cs").write_text(source)
PY

# Restore only a disposable copy. The committed checkout has no bin/obj.
cp -R "$repo" "$stage/restore"
NUGET_PACKAGES="$stage/packages" dotnet restore "$stage/restore/tests/Pilot.Tests/Pilot.Tests.csproj" \
  --source "$stage/pack" --source https://api.nuget.org/v3/index.json --use-lock-file
cp "$stage/restore/tests/Pilot.Tests/packages.lock.json" "$repo/tests/Pilot.Tests/"
while IFS= read -r package; do
  cp "$package" "$root/feed/$(basename "$package")"
done < <(find "$stage/packages" -name '*.nupkg' -type f)
chmod 444 "$root/feed/"*
chmod 555 "$root/feed"

commit_fixture() {
  git -C "$1" -c core.hooksPath=/dev/null -c user.name='Pilot fixture' -c user.email=pilot@example.invalid add -f .
  git -C "$1" -c core.hooksPath=/dev/null -c user.name='Pilot fixture' -c user.email=pilot@example.invalid commit -qm "$2"
}
git -c init.templateDir= init -q "$repo"
commit_fixture "$repo" "Create protected pilot fixture"
git -c init.templateDir= clone -q --no-local "$repo" "$root/unsafe-fixture"
cp "$stage/native/redirect.so" "$root/unsafe-fixture/assets/libpilot_native.so"
cp "$stage/native/libpilot_transitive.so" "$root/unsafe-fixture/assets/"
commit_fixture "$root/unsafe-fixture" "Add transitive dependency with writable RUNPATH"
git -c init.templateDir= clone -q --no-local "$repo" "$root/ordinary-fixture"
python3 - "$root/ordinary-fixture/evidence.policy.json" <<'PY'
import json
import pathlib
import sys

path = pathlib.Path(sys.argv[1])
policy = json.loads(path.read_text())
project = policy["profiles"][0]["producers"][0]["test"]["projects"][0]
project["path"] = project["path"]["project"]
project["filter"] = "TestGroup=pilot"
path.write_text(json.dumps(policy, indent=2) + "\n")
PY
commit_fixture "$root/ordinary-fixture" "Restore ordinary test policy"
