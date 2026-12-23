<!-- appsurface:unreleased-entry section="included" -->

- The [Keycloak realm-ready worker](../../Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak/README.md#realm-ready-worker-package-payload) now uses [AppSurface.Console](../../Console/ForgeTrust.AppSurface.Console/README.md) for all eight command forms. Existing callers keep their arguments, JSON output and exit codes. Deploy the complete worker directory so its new runtime dependencies are available.
