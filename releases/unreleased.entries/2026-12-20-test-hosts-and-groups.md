<!-- appsurface:unreleased-entry section="included" -->

- `appsurface coverage run` can split one test project across several test processes. A project lists host
  names in a `TestHosts` property and tags test classes with `[Trait("TestHost", "<name>")]`. The run first
  checks that the hosts' test listings partition the project exactly, then merges the hosts' coverage reports
  into one project report. `--test-host-parallelism` bounds the hosts of one project, and `--no-test-hosts`
  turns the feature off. Hosts step aside when the caller filters tests, sets the output directory or names a
  logger output file. See [Coverage run test hosts](../../Cli/ForgeTrust.AppSurface.Cli/README.md#coverage-run-test-hosts)
  and the [test sharding guide](../../guides/test-sharding.md).
- An evidence policy `test` entry can select a named test group instead of writing a raw filter, and the
  receipt records a digest of the selected tests. See
  [Selecting a test group](../../Evidence/ForgeTrust.AppSurface.Evidence.Cli/README.md#selecting-a-test-group).
