<!-- appsurface:unreleased-entry section="included" -->

- [Repository test hosts](../../CONTRIBUTING.md#test-host-configuration) and ordinary
  [generated worker tests](../../Durable/ForgeTrust.AppSurface.Durable.Templates/content/durable-worker/README.md)
  now load default JSON files without watching them unless requested. Pass
  `--hostBuilder:reloadConfigOnChange=true` to a host to test live edits.
  Applications keep their existing reload defaults.
