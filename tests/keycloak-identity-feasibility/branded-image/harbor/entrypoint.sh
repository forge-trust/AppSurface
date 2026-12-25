#!/bin/sh
set -eu

if [ "${HARBOR_PRIVACY_URL-}" != 'https://legal.harbor.example/privacy/' ]; then
    printf '%s\n' 'HARBOR_PRIVACY_URL is missing or invalid.' >&2
    exit 64
fi
if [ "${HARBOR_TERMS_URL-}" != 'https://legal.harbor.example/terms/' ]; then
    printf '%s\n' 'HARBOR_TERMS_URL is missing or invalid.' >&2
    exit 64
fi
if [ "${HARBOR_SUPPORT_URL-}" != 'https://desk.harbor.example/support/' ]; then
    printf '%s\n' 'HARBOR_SUPPORT_URL is missing or invalid.' >&2
    exit 64
fi

exec /opt/keycloak/bin/kc.sh "$@"
