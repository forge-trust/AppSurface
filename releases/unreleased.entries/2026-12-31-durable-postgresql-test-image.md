<!-- appsurface:unreleased-entry section="included" -->

- The [Durable worker template](../../start-here/durable-worker.md) and
  [PostgreSQL example](../../examples/durable-postgresql/README.md) now use a
  [digest-pinned PostgreSQL 16.16 image](../../Durable/ForgeTrust.AppSurface.Durable.PostgreSql/README.md)
  for disposable databases. The first test run may pull the new image.
  The supported server minimum remains PostgreSQL 16.
