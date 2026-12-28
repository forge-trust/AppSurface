<!-- appsurface:unreleased-entry section="included" -->

- AppSurface pull requests that change [Config](../../Config/ForgeTrust.AppSurface.Config/README.md),
  [Google Secret Manager](../../Config/ForgeTrust.AppSurface.Config.GoogleSecretManager/README.md) or
  [Autofac](../../Dependency/ForgeTrust.AppSurface.Dependency.Autofac/README.md) now run
  [scoped patch coverage](../../tools/ForgeTrust.AppSurface.Evidence.Validation/README.md#scoped-patch-coverage-routes)
  for the affected projects. Changes that would repeat the Aspire or CLI suite use one full collection.
  Package checks and full coverage on `main` remain in place.
