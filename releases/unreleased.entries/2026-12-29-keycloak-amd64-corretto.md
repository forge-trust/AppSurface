<!-- appsurface:unreleased-entry section="taking-shape" -->

- The [Keycloak Corretto profile](../../Auth/ForgeTrust.AppSurface.Auth.Keycloak/docs/alpine-runtime.md#corretto-module-rule)
  now accepts the verified base’s Java `lib/modules` file up to 160 MiB on Linux AMD64 as well as ARM64.
  Use the captured plan to resolve the image. Its platform, ordered base layers and module must match
  the reviewed runtime. Other runtime files and added layers keep the 128 MiB limit.
