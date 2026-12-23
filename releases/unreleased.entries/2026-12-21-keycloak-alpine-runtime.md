<!-- appsurface:unreleased-entry section="taking-shape" -->

- The [Keycloak Alpine experiment](../../Auth/ForgeTrust.AppSurface.Auth.Keycloak/docs/alpine-runtime.md) checks signed packages against version rules and verifies installed files against the approved runtime and package contents. On Linux ARM64, the Corretto profile allows the approved base’s Java `lib/modules` file to be up to 160 MiB and checks that the final image preserves it unchanged. Native image qualification is still pending.
