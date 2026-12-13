<!-- appsurface:unreleased-entry section="included" -->

- `appsurface coverage run` now shows failed tests when it shortens a project log over 80,000 characters.
  The console gets the start of the log, the failed tests from the omitted part with their error and stack,
  and the end of the log. Before this, it printed only the first 80,000 characters. See
  [Project log replay](../../Cli/ForgeTrust.AppSurface.Cli/README.md#project-log-replay).
