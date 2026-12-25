<!-- appsurface:unreleased-entry section="included" -->

- [Evidence test discovery and execution](../../Evidence/ForgeTrust.AppSurface.Evidence.Cli/README.md#test-producer-preview)
  default automatic configuration reload to off and preserve explicit environment settings.
  The preview test producer refuses project settings files and inline `VSTestCLIRunSettings`
  before restore so the default cannot overwrite them.
  [Coverage reuse](../../guides/evidence-reuse.md#coverage-reload-and-reuse) now checks the inherited choice,
  selected frameworks and declared settings bytes. Include the solution, test projects and settings in
  `Inputs` to enable reuse. Existing receipts require a fresh run.
