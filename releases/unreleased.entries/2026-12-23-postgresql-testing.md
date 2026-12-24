<!-- appsurface:unreleased-entry section="included" -->

- Give each integration test a private database with the new [PostgreSQL testing package](../../PostgreSql/ForgeTrust.AppSurface.PostgreSql.Testing/README.md).
  Prepare a schema once or start empty for migration tests. Use a disposable PostgreSQL 15+ server and await cleanup at host shutdown.
  The fixture selects `WAL_LOG` for Linux servers and `FILE_COPY` elsewhere. Independent projects can [use separate catalog locks](../../PostgreSql/ForgeTrust.AppSurface.PostgreSql.Testing/README.md#parallel-test-projects) while coordinating cluster-wide role changes.
