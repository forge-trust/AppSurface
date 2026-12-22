<!-- appsurface:unreleased-entry section="included" -->

- [Local builds](../../CONTRIBUTING.md#local-setup) now require .NET SDK 10.0.405 or a newer stable .NET 10 SDK.
  CI builds the current checkout with exactly 10.0.405. The [central package versions](https://github.com/forge-trust/AppSurface/blob/main/Directory.Packages.props)
  move the ASP.NET Core and Microsoft.Extensions runtime dependencies to 10.0.16 and Npgsql to 10.0.4.
  Existing [Durable workers](../durable-worker-template-shape-v1.md) should update their own package pins.
  If you override dependencies, keep [Microsoft.OpenApi](../../Web/ForgeTrust.AppSurface.Web.OpenApi/README.md#openapinet-dependency-floor)
  in the range `[2.13.1, 3.0.0)` and [Microsoft.Bcl.Cryptography](https://github.com/advisories/GHSA-jhxf-6qff-p2jg)
  at 10.0.16 or later for [OIDC](../../Auth/ForgeTrust.AppSurface.Auth.AspNetCore.Oidc/README.md).
