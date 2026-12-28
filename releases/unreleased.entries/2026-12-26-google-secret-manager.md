<!-- appsurface:unreleased-entry section="included" -->

- The [Google Secret Manager provider](../../Config/ForgeTrust.AppSurface.Config.GoogleSecretManager/README.md)
  now uses [Google.Cloud.SecretManager.V1 3.1.0](https://cloud.google.com/dotnet/docs/reference/Google.Cloud.SecretManager.V1/latest/history).
  If you pinned 2.8.0 after the earlier runtime update, raise the pin to 3.1.0.
  Existing AppSurface secret references and provider configuration stay the same.
