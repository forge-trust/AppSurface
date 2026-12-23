<!-- appsurface:unreleased-entry section="included" -->

- [Coverage runs](../../Cli/ForgeTrust.AppSurface.Cli/README.md#resource-capacities-for-shared-test-environments)
  can limit concurrent test processes that share a database, browser pool or other resource. Declare requirements
  with xUnit traits or MSBuild items and repeat `--resource-capacity` for each limit. Without a limit, the runner
  warns about the declared resource and keeps the existing scheduling behavior.
