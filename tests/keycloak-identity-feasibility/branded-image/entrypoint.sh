#!/bin/sh
set -eu

if [ "${APPSURFACE_PRIVACY_URL-}" != 'https://orchard.example/privacy/' ]; then
    printf '%s\n' 'APPSURFACE_PRIVACY_URL is missing or invalid.' >&2
    exit 64
fi
if [ "${APPSURFACE_TERMS_URL-}" != 'https://orchard.example/terms/' ]; then
    printf '%s\n' 'APPSURFACE_TERMS_URL is missing or invalid.' >&2
    exit 64
fi
if [ "${APPSURFACE_SUPPORT_URL-}" != 'https://help.orchard.example/support/' ]; then
    printf '%s\n' 'APPSURFACE_SUPPORT_URL is missing or invalid.' >&2
    exit 64
fi

exec /opt/keycloak/bin/kc.sh "$@"
