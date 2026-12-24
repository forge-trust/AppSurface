<!-- appsurface:unreleased-entry section="included" -->

- If you manage NuGet versions centrally, check the pins for the integrations you use.
  [Durable Cloud Tasks](../../Durable/ForgeTrust.AppSurface.Durable.GoogleCloudTasks/README.md)
  uses Grpc.Net.Client 2.85.0, and [Google Secret Manager](../../Config/ForgeTrust.AppSurface.Config.GoogleSecretManager/README.md)
  uses Google.Cloud.SecretManager.V1 2.8.0. [Scalar](../../Web/ForgeTrust.AppSurface.Web.Scalar/README.md)
  uses Scalar.AspNetCore 2.21.0. [Console](../../Console/ForgeTrust.AppSurface.Console/README.md)
  uses [CliFx 3.0.1](https://github.com/Tyrrrz/CliFx/releases/tag/3.0.1), which fixes source
  generation for command descriptions containing line breaks.
