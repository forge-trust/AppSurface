<!-- appsurface:unreleased-entry section="included" -->

- [Typed Aspire tests](../../Aspire/ForgeTrust.AppSurface.Aspire.Testing/README.md#configuration-reload-in-typed-tests)
  now load default JSON once during profile activation and graph construction. Set
  `DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE=true` for tests that exercise live changes.
  A profile argument can override the graph independently.
