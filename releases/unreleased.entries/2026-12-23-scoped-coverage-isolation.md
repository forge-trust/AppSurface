<!-- appsurface:unreleased-entry section="included" -->

- [Scoped patch coverage](../../Evidence/ForgeTrust.AppSurface.Evidence.Cli/README.md#isolating-scoped-projects)
  can now run selected test projects alone while the remaining projects share a process limit.
  Set `coverageExecution.parallelism` to an object with `limit` and `exclusiveTestProjects` after upgrading
  all readers and verifiers to support [contract 1.2](../../Evidence/ForgeTrust.AppSurface.Evidence.Contracts/README.md#scoped-project-isolation).
  Existing integer settings and the default of one process are unchanged.
