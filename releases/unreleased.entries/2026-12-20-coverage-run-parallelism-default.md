<!-- appsurface:unreleased-entry section="migration-watch" -->

- `appsurface coverage run --parallelism` now defaults to `2` instead of `1`, and it counts test processes:
  a project split into test hosts uses one slot per host. Pass `--parallelism 1` to keep the previous
  one-project-at-a-time behavior. See
  [Coverage run test hosts](../../Cli/ForgeTrust.AppSurface.Cli/README.md#coverage-run-test-hosts).
