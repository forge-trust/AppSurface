# PostgreSQL fixtures for integration tests

Use one `PostgreSqlFixture` per test assembly or host to reuse a prepared schema across independent test databases. The host supplies an Npgsql connection string for a **disposable PostgreSQL 15+ test cluster** with access to the `postgres` maintenance database and privileges to create and drop databases and terminate fixture connections. The fixture works with any .NET 10 test framework. It has no dependency on EF Core or the [Durable provider](../../Durable/ForgeTrust.AppSurface.Durable.PostgreSql/README.md).

AppSurface owns compatibility for the fixture, database leases and cleanup results under the [pre-1.0 upgrade policy](../../releases/upgrade-policy.md). Install the [coordinated preview](../../packages/README.md) in the test project. When migrating from a local trial, replace the trial reference with the coordinated version and refresh the test project's NuGet lock file.

## Typical use

The following example accepts the application's own setup and test callbacks. Keep the fixture instance across cases, then await its cleanup from the host's teardown hook.

```csharp
using ForgeTrust.AppSurface.PostgreSql.Testing;

var fixture = new PostgreSqlFixture();
try
{
    await fixture.RunFromTemplateAsync(adminConnectionString,
        databaseNamePrefix: "orders_case",
        templateNamePrefix: "orders_current_model",
        initializeTemplateAsync: createAndValidateOrderSchemaAsync,
        action: verifyOrderRoundTripAsync,
        cancellationToken: testCancellation);
}
finally
{
    await fixture.CleanupAllAsync();
}
```

| Operation | Contract |
| --- | --- |
| `ValidateDatabaseNamePrefix` | Checks identifier syntax offline, including before a test host reads optional database configuration. A rejected value raises an argument exception naming the input. |
| `RunFreshAsync` | Creates an empty uniquely named database, invokes the callback, and drops the database on exit. Use it when the test verifies migrations, initial installation, or missing schema. |
| `RunFromTemplateAsync` | Initializes one template per fixture, exact connection string and logical template prefix. Each callback gets a fresh physical clone of that template. The template initializer receives a non-pooled, non-multiplexed connection string and an independent five-minute setup token. A canceled waiter leaves preparation available to other tests. A failed initializer that cleans up successfully can be retried. |
| `WithClusterInitializationLockAsync` | Runs a callback under a cluster bootstrap advisory lock. Use this for operations such as creating a shared role. The callback receives the initialization deadline. Database cloning alone does not isolate roles or other cluster-wide objects. |
| `WithClusterReadLockAsync` | Lets concurrent callbacks compare cluster state while cooperating initializers wait. The caller's token or a five-minute deadline bounds acquisition. The callback receives the original caller token. |
| `CreateLeaseAsync` | Creates an empty database under this fixture's catalog key for separate setup and teardown hooks. The caller owns the returned lease, including disposal and any retries. |
| `CleanupTemplatesAsync` | Selects this instance's registrations by connection string and logical prefix. Intended for an owner that has finished using those schemas. |
| `CleanupAllAsync` | Attempts all templates registered by this owner at the time of the call. Waits for active users and pending initialization, up to five minutes or a shorter caller deadline. Returns a `TemplateCleanupResult` with elapsed time, exact database names and individual outcomes. |

Use a distinct template prefix for every schema, migration head, role configuration or seed that affects its contents. Use ASCII letters, digits and underscores. Catalog identifiers retain a unique suffix within PostgreSQL's 63-byte limit. Avoid keeping connections to the template after initialization. Case callbacks receive the caller's pooling and multiplexing settings. Dispose callback connections normally. Each test's cancellation token controls its work. Database teardown gets its own deadline, including when the callback throws.

Stop admitting new tests before host teardown. An incomplete cleanup raises `TemplateCleanupException` with a `Result` covering every selected registration. `Failed` registrations can be retried and `AlreadyInProgress` identifies another active cleanup attempt. A successful teardown means all selected registrations were released. Explicit teardown is the place to write an application-specific receipt. A bounded process-exit fallback covers ordinary shutdown. Abrupt process termination requires the test-cluster owner to dispose of the cluster or account for residual databases.

The application owns schema creation, migration verification, seed data, logical application identities, and evidence-host receipts. Keep tests that verify these behaviors on the application side. The [package chooser](../../packages/README.md) records package availability.

## Parallel test projects

`new PostgreSqlFixture()` and `PostgreSqlDatabaseLease.CreateAsync` share the database catalog key `5300219492281001`. Start here for a single project. If independent projects queue behind one another on a shared test server, assign a stable signed 64-bit key to each project. Use the same value across hosts, processes and retries for that project. Choose keys that other users of the server have left free.

```csharp
// All hosts of this test project use the same value.
var fixture = new PostgreSqlFixture(databaseCatalogLockKey: 5_300_219_492_281_003);
await using var lease = await fixture.CreateLeaseAsync(adminConnectionString, "orders");
```

Every create, clone and drop acquires the project's [session advisory lock](https://www.postgresql.org/docs/17/explicit-locking.html#ADVISORY-LOCKS) on `postgres`. Clones inherit the source key. Separate keys permit concurrent DDL, which can increase server load. Measure before splitting projects. A failed drop retains its original key for retries. Explicit leases remain the caller's responsibility even after `CleanupAllAsync`.

The reserved key `5300219492281002` coordinates cluster-wide reads and initialization across all projects. Passing it to the constructor throws `ArgumentOutOfRangeException`. Use `PostgreSqlFixture.WithClusterInitializationLockAsync(connectionString, action)` for changes to roles. Use `PostgreSqlFixture.WithClusterReadLockAsync(connectionString, action, cancellationToken)` when comparing memberships across multiple queries. Both require one explicit host without load balancing. All participants must cooperate on the same server.

Avoid nesting cluster locks. Each callback holds a separate session. Even a second read can queue behind a writer waiting for the first reader to finish.

## Clone strategy and storage

On the first clone of each source, the fixture checks `pg_catalog.version()` on the database server. A build containing `-linux-` selects `WAL_LOG`, including Linux containers on macOS. Other builds and unknown targets use `FILE_COPY`. The fixture caches the choice for that source. Fresh databases use the server default. [PostgreSQL's clone strategies](https://www.postgresql.org/docs/17/sql-createdatabase.html) trade additional write-ahead log volume for fewer forced checkpoints on creation. Budget for WAL and concurrent databases when evaluating the change.

Storage belongs to the test host. A host can mount a bounded [tmpfs](https://docs.docker.com/engine/storage/tmpfs/) at the disposable server's data directory. For example, a PostgreSQL 17 container can use `--tmpfs /var/lib/postgresql/data:rw,noexec,nosuid,nodev,mode=0700,size=1024m`. Size it for your workload, monitor free space and memory, and keep PostgreSQL durability settings enabled. The cluster disappears when the mount goes away. Verify cleanup before stopping the container.

## Owning a database across fixture hooks

Use `PostgreSqlDatabaseLease` when the test framework acquires a database in one hook and releases it in another, or when a consumer must verify database identity inside its own transaction. `CreateAsync(connectionString, databaseNamePrefix, cancellationToken)` returns a lease on an empty database. Its `Name`, PostgreSQL catalog `Oid`, and `ConnectionString` identify the resource. Apply your schema and close template connections before calling `template.CloneAsync(databaseNamePrefix, cancellationToken)`. PostgreSQL rejects an explicit lease clone while a connection is using the source database. Close that connection and retry. With the higher-level `RunFromTemplateAsync`, the fixture controls its private template and drains its connections before cloning. Each clone has its own lease and catalog OID. Dispose children before their parent. `HasRegisteredClones` reports a snapshot for hosts that coordinate their own resource teardown. The lease enforces the same check during a drop.

`ExistsAsync(maintenanceConnection, cancellationToken)` checks the registered name and OID in the server catalog. It returns false when both are absent. A replacement under the same name or the original OID surviving under a different name raises `PostgreSqlDatabaseOwnershipException`. `VerifyConnectedIdentityAsync(connection, transaction, cancellationToken)` checks the active database before application-specific writes. For TCP connections, Npgsql's inline host port and separate `Port` setting can identify the same endpoint. Keep the test cluster on a single fixed server and exclude independent administrative renames, replacements and failover during fixture DDL. PostgreSQL accepts a name for the DDL itself.

`DropAsync(cancellationToken)` and `DisposeAsync()` check the name and OID, signal remaining client sessions on the owned database, force the drop and confirm removal before releasing the lease. If a drop fails, retain the same handle, address the reported cause, and retry. A surviving child prevents its parent template from being removed. If a create request was dispatched and its identity could not be confirmed, inspect the disposable cluster before retrying. The generated name alone does not establish ownership.

The callback APIs use these leases too. If a case callback or template initializer fails and the subsequent drop also fails, `PostgreSqlDatabaseCleanupException` retains both errors. Inspect `OperationError` for the original failure, `CleanupError` for the failed drop, and `Database` for the lease you can retry. If template rollback itself encounters a fatal CLR exception, that exception propagates directly. Host cleanup retries failed case drops before dropping their templates. Full cleanup starts retries for previously failed fresh cases independently of busy templates and reports them in `TemplateCleanupResult.FreshDatabaseOutcomes`. The registered and removed template counts describe templates only.

<!-- appsurface-release-guidance: begin -->
## Release Guidance

AppSurface ships as a coordinated package family. Before installing this package
from a prerelease feed, check the [package chooser](https://github.com/forge-trust/AppSurface/blob/main/packages/README.md) and [release hub](https://github.com/forge-trust/AppSurface/blob/main/releases/README.md)
for current release risk, migration guidance, and readiness.
<!-- appsurface-release-guidance: end -->
