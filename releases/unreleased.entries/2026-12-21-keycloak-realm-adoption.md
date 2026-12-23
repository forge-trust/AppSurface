<!-- appsurface:unreleased-entry section="taking-shape" -->

- The [realm adoption guide](../../Auth/ForgeTrust.AppSurface.Auth.Keycloak/docs/realm-adoption.md) explains how to
  review existing local mappers and brokers before transferring ownership. Ordinary startup still rejects unowned
  collisions. When reading back the built-in Google provider configuration, AppSurface now accepts an omitted issuer
  or exactly `https://accounts.google.com`.
