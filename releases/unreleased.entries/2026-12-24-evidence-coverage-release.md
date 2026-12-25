<!-- appsurface:unreleased-entry section="migration-watch" -->

- The built-in [Evidence coverage producer](../../Evidence/ForgeTrust.AppSurface.Evidence.Cli/README.md#scoped-patch-coverage)
  now defaults to `Release` for full and scoped runs. Set `coverageExecution.configuration` to `Debug`
  to keep debug-only code in the report. Rebuild callers that relied on the optional
  [configuration argument](../../Evidence/ForgeTrust.AppSurface.Evidence.Contracts/README.md)
  and regenerate evidence. Optimizations can change the lines and branches measured by the same gates.
  The repository now routes Durable.Testing and PostgreSql.Testing changes separately.
