<!-- appsurface:unreleased-entry section="included" -->

- [Coverage test hosts](../../Cli/ForgeTrust.AppSurface.Cli/README.md#test-configuration-reload)
  now default automatic JSON configuration reload to off. Use
  `DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE=true` for live reload tests.
  Preflight can now stop previously accepted runs when it cannot verify the choices.
  If you see `ASCOV117`, align the selected frameworks, expand response files,
  split oversized filters or move inline MSBuild settings to supported VSTest arguments.
