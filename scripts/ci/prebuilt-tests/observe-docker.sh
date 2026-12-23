#!/usr/bin/env bash
# Intercept only the fixture's host-side calls. Forward arguments, streams and
# status to the real Docker binary. The isolated test never sees this wrapper.
set -eu
case "$1" in
  create)
    python3 -I "$APPSURFACE_FIXTURE_CHECK" phase "$APPSURFACE_TEST_STATE" "$@"
    ;;
  rm)
    "$APPSURFACE_FIXTURE_DOCKER" "$@"
    python3 -I "$APPSURFACE_FIXTURE_CHECK" collect "$APPSURFACE_TEST_STATE"
    exit
    ;;
esac
exec "$APPSURFACE_FIXTURE_DOCKER" "$@"
