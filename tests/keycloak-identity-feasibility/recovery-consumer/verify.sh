#!/bin/sh
# Disposable synthetic inputs only. Retain package, restore graph and reports outside the checkout.
set -eu
umask 077
: "${ROOT:?absent physical output outside the checkout}" "${NUGET_PACKAGES:?shared producer cache}"
case "$ROOT" in */|*/.|*/..|*//*) exit 2 ;; /*) ;; *) exit 2 ;; esac
repo=$(CDPATH='' cd -P "$(dirname "$0")/../../.." && pwd -P)
parent=${ROOT%/*}
parent=${parent:-/}
physical=$(CDPATH='' cd -P "$parent" && pwd -P) || exit 2
test "$physical" = "$parent" || exit 2
# Check directory identity too, including differently cased aliases on macOS.
while test "$parent" != /; do
    if test "$parent" -ef "$repo"; then exit 2; fi
    parent=$(dirname "$parent")
done
cd "$repo"
mkdir "$ROOT"
sh tests/keycloak-identity-feasibility/recovery-consumer/check-root.sh "$ROOT"
export FEED="$ROOT/feed" OUT="$ROOT/host" VERSION=0.0.0-local.1093
project=Auth/ForgeTrust.AppSurface.Auth.Keycloak
dotnet pack "$project" -c Release -m:1 --disable-build-servers -p:RestoreLockedMode=true -p:Version="$VERSION" \
    -p:PackageVersion="$VERSION" -o "$FEED"
for package in BouncyCastle.Cryptography ZstdSharp.Port; do
    id=$(printf '%s' "$package" | tr '[:upper:]' '[:lower:]')
    version=$(jq -er --arg id "$package" '.dependencies["net10.0"][$id].resolved' "$project/packages.lock.json")
    file="$id.$version.nupkg"
    cp "$NUGET_PACKAGES/$id/$version/$file" "$FEED/"
    test "$(openssl dgst -sha512 -binary "$FEED/$file" | openssl base64 -A)" = "$(cat "$NUGET_PACKAGES/$id/$version/$file.sha512")"
done
shasum -a 256 "$FEED/ForgeTrust.AppSurface.Auth.Keycloak.$VERSION.nupkg" > "$ROOT/package.sha256"
PURE_SHA256=$(cut -d ' ' -f 1 "$ROOT/package.sha256")
export PURE_SHA256
sh examples/auth-keycloak-recovery/build.sh
APPSURFACE_RECOVERY_FIXTURES="$ROOT/fixtures" dotnet test "$project.Tests" -c Release -m:2 \
    -p:RestoreLockedMode=true --disable-build-servers --filter FullyQualifiedName~RecoveryRestoresPendingAndAcceptedOffline
run_recovery() {
    APPSURFACE_RECOVERY_JOB="$PWD/$1.json" dotnet "$OUT/bin/Release/net10.0/RecoveryHost.dll"
}
for arch in amd64 arm64; do
    cd "$ROOT/fixtures/$arch"
    for job in export verify pending history; do
        run_recovery "$job" > "$job-report.json"
    done
    # The context pin includes modes. Change only the destination and the child mask.
    jq --arg dest "$PWD/external-wrong-mask" '.Destination=$dest' accepted.json > wrong-mask.json
    result=0
    (umask 022 && run_recovery wrong-mask) > wrong-mask-report.json || result=$?
    test "$result" -eq 1
    jq -e '.Status=="Rejected" and .Code=="InvalidEvidence"' wrong-mask-report.json >/dev/null
    test ! -e external-wrong-mask
    run_recovery accepted > accepted-report.json
    test -f external-accepted/context/context-manifest.json
    test ! -e external-check
    cmp external-bundle/manifest.json initial-bundle/manifest.json
    jq -es 'all(.[]; .Status=="Pending") and (map(.ManifestSha256) | unique | length)==1' \
        export-report.json verify-report.json pending-report.json >/dev/null
    jq -e '.Status=="Pending" and .Receipts==0' pending-report.json >/dev/null
    jq -e '.Status=="Copied" and .Receipts==2' history-report.json >/dev/null
    jq -e --arg arch "linux/$arch" '.Status=="Accepted" and .Receipts==2 and .Resolution==.Head
        and .Image.Platform==$arch' accepted-report.json >/dev/null
    if run_recovery wrong-pin > rejected.json; then
        exit 1
    fi
    jq -e '.Status=="Rejected" and .Code=="InvalidEvidence"' rejected.json >/dev/null
    test ! -e external-rejected
    printf '%s synthetic restore passed\n' "$arch"
done
