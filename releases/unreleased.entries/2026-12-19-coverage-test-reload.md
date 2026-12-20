<!-- appsurface:unreleased-entry section="included" -->

- [Coverage test hosts](../../Cli/ForgeTrust.AppSurface.Cli/README.md#test-configuration-reload)
  now default automatic JSON configuration reload to off. Use
  `DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE=true` for live reload tests.
  If selected frameworks have incompatible settings, `ASCOV117` explains
  how to select a framework or align the choices.
