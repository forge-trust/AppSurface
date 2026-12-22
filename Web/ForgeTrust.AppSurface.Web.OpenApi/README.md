# ForgeTrust.AppSurface.Web.OpenApi

This package provides a modular integration for OpenAPI (Swagger) document generation in AppSurface web applications.

## Overview

The `AppSurfaceWebOpenApiModule` simplifies the configuration of OpenAPI by:
- Registering the necessary services via `AddOpenApi`.
- Configuring the `EndpointsApiExplorer`.
- Mapping the OpenAPI documentation endpoint when endpoint exposure options allow it.
- Providing default document and operation transformers to clean up and brand the generated documentation based on the `StartupContext`.

<!-- appsurface-release-guidance: begin -->
## Release Guidance

AppSurface ships as a coordinated package family. Before installing this package
from a prerelease feed, check the [package chooser](https://github.com/forge-trust/AppSurface/blob/main/packages/README.md) and [release hub](https://github.com/forge-trust/AppSurface/blob/main/releases/README.md)
for current release risk, migration guidance, and readiness.
<!-- appsurface-release-guidance: end -->
## OpenAPI.NET Dependency Floor

AppSurface requires [Microsoft.OpenApi 2.13.1](https://www.nuget.org/packages/Microsoft.OpenApi/2.13.1) and publishes the range `[2.13.1, 3.0.0)`. This satisfies the 2.13.0 minimum in [Microsoft.AspNetCore.OpenApi 10.0.16](https://www.nuget.org/packages/Microsoft.AspNetCore.OpenApi/10.0.16) and retains the fix for [GHSA-v5pm-xwqc-g5wc](https://github.com/advisories/GHSA-v5pm-xwqc-g5wc). Keep consumer overrides on the 2.x line. The 3.x API has breaking changes and requires a coordinated upgrade.

## Usage

To enable OpenAPI support in your application, add the `AppSurfaceWebOpenApiModule` as a dependency in your root module:

```csharp
public class MyModule : IAppSurfaceWebModule
{
    public void RegisterDependentModules(ModuleDependencyBuilder builder)
    {
        builder.AddModule<AppSurfaceWebOpenApiModule>();
    }
    
    // ...
}
```

## Features

- **Document Transformation**: Automatically updates the API title and tags based on the application name defined in the `StartupContext`.
- **Controlled Endpoint Mapping**: Calls `endpoints.MapOpenApi()` during endpoint configuration only when `AppSurfaceWebOpenApiOptions.ExposeEndpoint` allows the active environment.
- **Production-Safe Default**: Maps `/openapi/{documentName}.json` in Development and hides it in non-development environments unless the host opts in.

## Endpoint Exposure

`AppSurfaceWebOpenApiOptions` binds from the `AppSurfaceWebOpenApi` configuration section.

```json
{
  "AppSurfaceWebOpenApi": {
    "ExposeEndpoint": "DevelopmentOnly"
  }
}
```

`ExposeEndpoint` uses `AppSurfaceApiDocumentationEndpointExposure`:

- `DevelopmentOnly` (`0`): maps the OpenAPI endpoint only when `StartupContext.IsDevelopment` is `true`. This is the default.
- `Always` (`1`): maps the endpoint in every environment.
- `Never` (`2`): never maps the endpoint, including in Development.

Use `Always` only when the host intentionally exposes API metadata and protects it with host-owned controls such as authorization, private networking, or a reverse proxy policy. AppSurface only decides whether to map the endpoint; it does not add authentication or authorization.

Code-first configuration is also supported:

```csharp
services.Configure<AppSurfaceWebOpenApiOptions>(options =>
{
    options.ExposeEndpoint = AppSurfaceApiDocumentationEndpointExposure.Always;
});
```

Invalid enum values fail options validation at startup when the options are read.

---
[📂 Back to Web List](../README.md) | [🏠 Back to Root](../../README.md)
