#!/bin/sh
# Exercise the driver's guard in a disposable checkout under the fresh proof root.
set -eu
fixture="${1:?fresh proof root from verify.sh}/root-check"
driver=tests/keycloak-identity-feasibility/recovery-consumer/verify.sh
mkdir "$fixture"
mkdir -p "$fixture/repo/$(dirname "$driver")" "$fixture/outside"
cp "$driver" "$fixture/repo/$driver"
ln -s "$fixture/repo" "$fixture/repo-link"
ln -s "$fixture/outside" "$fixture/outside-link"

for target in "$fixture/repo/proof" "$fixture/repo/tests/proof" "$fixture/repo-link/proof" \
    "$fixture/outside-link/proof" "$fixture/outside/../proof"; do
    result=0
    ROOT="$target" sh "$fixture/repo/$driver" || result=$?
    if test "$result" -ne 2 || test -e "$target"; then
        printf 'Expected rejection before mkdir for %s\n' "$target" >&2
        exit 1
    fi
done
