<!-- appsurface:unreleased-entry section="included" -->

- Use [`WithPostgres`](../../docs/supervised-keycloak-execution.md#compose-a-postgresql-application) to run migration,
  identity seeding and subject mapping before a confidential web app starts. Create a dedicated PostgreSQL volume
  on first use. Reuse requires the original creator ID and a detached volume matching the application database
  and Keycloak volume. Existing Aspire data volumes cannot be adopted.
