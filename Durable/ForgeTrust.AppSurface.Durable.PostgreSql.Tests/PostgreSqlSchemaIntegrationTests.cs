using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using DotNet.Testcontainers.Builders;
using ForgeTrust.AppSurface.Durable.Provider;
using ForgeTrust.AppSurface.Flow;
using ForgeTrust.AppSurface.Workers;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit.Abstractions;

namespace ForgeTrust.AppSurface.Durable.PostgreSql.Tests;

public sealed class PostgreSqlSchemaIntegrationTests
{
    private readonly ITestOutputHelper _output;

    public PostgreSqlSchemaIntegrationTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private const long MigrationAdvisoryLock = 4_707_181_168_775_217_740;
    private const string LockNotAvailableSqlState = "55P03";
    private const string RoleRecipeDatabase = "appsurface_durable";
    private const string RoleRecipeUsername = "appsurface";
    private const string RoleRecipePassword = "appsurface-test-password";
    private const string RoleRecipeApplicationName = "durable-role-recipe";
    private const string DispatcherRoleTestPassword = "durable-dispatcher-test-password";
    private const string RuntimeRoleTestPassword = "durable-runtime-test-password";
    private const string RetentionRoleTestPassword = "durable-retention-test-password";
    private const string UnrelatedRoleTestPassword = "durable-unrelated-test-password";

    [Fact]
    public async Task ApplyStatusInitializeRotate_AreExplicitAndIdempotent()
    {
        await using var database = await PostgreSqlIntegrationTestDatabase.TryCreateAsync();
        var manager = new PostgreSqlDurableRuntimeSchemaManager(database.DataSource);

        var missing = await manager.GetStatusAsync();
        var missingEpoch = await Assert.ThrowsAsync<DurableRuntimeSchemaException>(async () =>
            await manager.InitializeRuntimeEpochAsync(Guid.NewGuid(), "tests", "initial"));
        var first = await manager.ApplyAsync();
        var compatible = await manager.GetStatusAsync();
        await manager.ValidateAsync();
        var second = await manager.ApplyAsync();
        var initialEpoch = Guid.NewGuid();
        var activation = await manager.InitializeRuntimeEpochAsync(initialEpoch, "tests", "initial");
        var afterActivation = await manager.GetStatusAsync();
        var nextEpoch = Guid.NewGuid();
        var rotation = await manager.RotateRuntimeEpochAsync(initialEpoch, nextEpoch, "tests", "restore");
        var afterRotation = await manager.GetStatusAsync();
        var staleRotation = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await manager.RotateRuntimeEpochAsync(initialEpoch, Guid.NewGuid(), "tests", "stale-restore"));
        var afterStaleRotation = await manager.GetStatusAsync();

        Assert.Equal(DurableRuntimeSchemaCompatibility.Missing, missing.Compatibility);
        Assert.Equal(DurableRuntimeSchemaCompatibility.Missing, missingEpoch.Status.Compatibility);
        Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12], first.AppliedVersions);
        Assert.Empty(second.AppliedVersions);
        Assert.True(compatible.IsCompatible);
        Assert.NotEqual(Guid.Empty, compatible.StoreId);
        Assert.Null(compatible.ActiveRuntimeEpoch);
        Assert.Equal(initialEpoch, activation.ActiveEpoch);
        Assert.Equal(initialEpoch, afterActivation.ActiveRuntimeEpoch);
        Assert.Equal(nextEpoch, rotation.ActiveEpoch);
        Assert.Equal(nextEpoch, afterRotation.ActiveRuntimeEpoch);
        Assert.StartsWith(DurableProblemCodes.RecoveryEpochRequired, staleRotation.Message, StringComparison.Ordinal);
        Assert.Equal(nextEpoch, afterStaleRotation.ActiveRuntimeEpoch);
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await manager.InitializeRuntimeEpochAsync(Guid.NewGuid(), "tests", "duplicate"));
    }

    [Fact]
    public async Task RuntimeHeartbeatRetention_PrunesOnlyEligibleRowsInBoundedBatchesAndSkipsLockedRows()
    {
        await using var database = await PostgreSqlIntegrationTestDatabase.TryCreateAsync();
        var manager = new PostgreSqlDurableRuntimeSchemaManager(database.DataSource);
        var applied = await manager.ApplyAsync();
        Assert.Contains(11, applied.AppliedVersions);

        var currentInstance = Guid.NewGuid();
        var otherInstance = Guid.NewGuid();
        await ExecuteNonQueryAsync(
            database.DataSource,
            """
            INSERT INTO appsurface_durable.runtime_heartbeat
                (worker_id, worker_instance_id, runtime_epoch, hosted_surfaces, last_heartbeat_at)
            VALUES
                ('retention-old-a', @other_instance, @epoch, 1, clock_timestamp() - interval '48 hours'),
                ('retention-old-b', @other_instance, @epoch, 1, clock_timestamp() - interval '48 hours'),
                ('retention-current-id', @current_instance, @epoch, 1, clock_timestamp() - interval '48 hours'),
                ('retention-current-other-instance', @other_instance, @epoch, 1, clock_timestamp() - interval '48 hours'),
                ('retention-recent', @other_instance, @epoch, 1, clock_timestamp() - interval '23 hours');
            """,
            ("current_instance", currentInstance),
            ("other_instance", otherInstance),
            ("epoch", Guid.NewGuid()));

        var firstBatch = await ExecuteScalarAsync<int>(
            database.DataSource,
            "SELECT appsurface_durable.prune_runtime_heartbeats(interval '24 hours', 2, 'retention-current-id', @current_instance);",
            ("current_instance", currentInstance));
        var secondBatch = await ExecuteScalarAsync<int>(
            database.DataSource,
            "SELECT appsurface_durable.prune_runtime_heartbeats(interval '24 hours', 2, 'retention-current-id', @current_instance);",
            ("current_instance", currentInstance));
        Assert.Equal(2, firstBatch);
        Assert.Equal(1, secondBatch);

        var remaining = await ExecuteScalarAsync<string[]>(
            database.DataSource,
            "SELECT array_agg(worker_id ORDER BY worker_id) FROM appsurface_durable.runtime_heartbeat;");
        Assert.Equal(["retention-current-id", "retention-recent"], remaining);
        await ExecuteNonQueryAsync(
            database.DataSource,
            """
            INSERT INTO appsurface_durable.runtime_heartbeat
                (worker_id, worker_instance_id, runtime_epoch, hosted_surfaces, last_heartbeat_at)
            VALUES ('retention-locked', @instance, @epoch, 1, clock_timestamp() - interval '48 hours');
            """,
            ("instance", otherInstance),
            ("epoch", Guid.NewGuid()));

        await using var lockConnection = await database.DataSource.OpenConnectionAsync();
        await using var lockTransaction = await lockConnection.BeginTransactionAsync();
        await using (var lockRow = new NpgsqlCommand(
            "SELECT worker_id FROM appsurface_durable.runtime_heartbeat WHERE worker_id = 'retention-locked' FOR UPDATE;",
            lockConnection,
            lockTransaction))
        {
            await lockRow.ExecuteScalarAsync();
        }

        var skippedLocked = await ExecuteScalarAsync<int>(
            database.DataSource,
            "SELECT appsurface_durable.prune_runtime_heartbeats(interval '24 hours', 10, 'retention-current-id', @current_instance);",
            ("current_instance", currentInstance));
        Assert.Equal(0, skippedLocked);
        await lockTransaction.RollbackAsync();

        await using var advisoryConnection = await database.DataSource.OpenConnectionAsync();
        await using var advisoryTransaction = await advisoryConnection.BeginTransactionAsync();
        await using (var advisoryLock = new NpgsqlCommand(
            "SELECT pg_advisory_xact_lock(X'41534455'::bit(32)::integer, X'52484252'::bit(32)::integer);",
            advisoryConnection,
            advisoryTransaction))
        {
            await advisoryLock.ExecuteScalarAsync();
        }

        var advisoryRefusal = await ExecuteScalarAsync<int>(
            database.DataSource,
            "SELECT appsurface_durable.prune_runtime_heartbeats(interval '24 hours', 10, 'retention-current-id', @current_instance);",
            ("current_instance", currentInstance));
        Assert.Equal(0, advisoryRefusal);
        await advisoryTransaction.RollbackAsync();

        await ExecuteNonQueryAsync(database.DataSource, "DELETE FROM appsurface_durable.runtime_heartbeat;");
        await ExecuteNonQueryAsync(
            database.DataSource,
            """
            INSERT INTO appsurface_durable.runtime_heartbeat
                (worker_id, worker_instance_id, runtime_epoch, hosted_surfaces, last_heartbeat_at)
            VALUES ('retention-prune-first', @instance, @epoch, 1, clock_timestamp() - interval '48 hours');
            """,
            ("instance", otherInstance),
            ("epoch", Guid.NewGuid()));

        await using var pruneConnection = await database.DataSource.OpenConnectionAsync();
        await using var pruneTransaction = await pruneConnection.BeginTransactionAsync();
        await using (var pruneFirst = new NpgsqlCommand(
            "SELECT appsurface_durable.prune_runtime_heartbeats(interval '24 hours', 1, 'another-worker', @instance);",
            pruneConnection,
            pruneTransaction))
        {
            pruneFirst.Parameters.AddWithValue("instance", Guid.NewGuid());
            Assert.Equal(1, (int)(await pruneFirst.ExecuteScalarAsync())!);
        }

        var renewal = UpdateHeartbeatAsync(database.DataSource);
        await Task.Delay(TimeSpan.FromMilliseconds(100));
        Assert.False(renewal.IsCompleted);
        await pruneTransaction.CommitAsync();
        Assert.Equal(0, await renewal);
        await ExecuteNonQueryAsync(
            database.DataSource,
            """
            INSERT INTO appsurface_durable.runtime_heartbeat
                (worker_id, worker_instance_id, runtime_epoch, hosted_surfaces)
            VALUES ('retention-prune-first', @instance, @epoch, 1);
            """,
            ("instance", Guid.NewGuid()),
            ("epoch", Guid.NewGuid()));

        var invalid = await Assert.ThrowsAsync<PostgresException>(async () =>
            await ExecuteScalarAsync<int>(
                database.DataSource,
                "SELECT appsurface_durable.prune_runtime_heartbeats(interval '1 hour', 10, 'valid-worker', @current_instance);",
                ("current_instance", currentInstance)));
        Assert.Equal("22023", invalid.SqlState);

        static async Task<int> UpdateHeartbeatAsync(NpgsqlDataSource dataSource)
        {
            await using var command = dataSource.CreateCommand(
                "UPDATE appsurface_durable.runtime_heartbeat SET last_heartbeat_at = clock_timestamp() WHERE worker_id = 'retention-prune-first';");
            return await command.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task TransactionBoundSchemaValidation_RejectsAForeignConnection()
    {
        await using var database = await PostgreSqlIntegrationTestDatabase.TryCreateAsync();
        var manager = new PostgreSqlDurableRuntimeSchemaManager(database.DataSource);
        await using var firstConnection = await database.DataSource.OpenConnectionAsync();
        await using var secondConnection = await database.DataSource.OpenConnectionAsync();
        await using var foreignTransaction = await secondConnection.BeginTransactionAsync();

        var exception = await Assert.ThrowsAsync<ArgumentException>(
            async () => await manager.ValidateConnectionAsync(
                firstConnection,
                foreignTransaction,
                CancellationToken.None));

        Assert.Equal("transaction", exception.ParamName);
    }

    [Fact]
    public async Task GetStatusAsync_RejectsMultipleStoreMetadataRows()
    {
        await using var database = await PostgreSqlIntegrationTestDatabase.TryCreateAsync();
        var manager = new PostgreSqlDurableRuntimeSchemaManager(database.DataSource);
        await manager.ApplyAsync();

        await ExecuteNonQueryAsync(
            database.DataSource,
            """
            ALTER TABLE appsurface_durable.store_metadata DROP CONSTRAINT store_metadata_pkey;
            INSERT INTO appsurface_durable.store_metadata
                (singleton, store_id, active_runtime_epoch, schema_version,
                 minimum_reader_version, maximum_reader_version,
                 minimum_writer_version, maximum_writer_version)
            SELECT singleton, store_id, active_runtime_epoch, schema_version,
                   minimum_reader_version, maximum_reader_version,
                   minimum_writer_version, maximum_writer_version
            FROM appsurface_durable.store_metadata
            WHERE singleton;
            """);

        var exception = await Assert.ThrowsAsync<InvalidDataException>(async () => await manager.GetStatusAsync());
        Assert.Contains("metadata query returned more than one row", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ScheduleHistoryPartitionMaintenance_RestoresTheUpcomingPartitionWithForcedRls()
    {
        await using var database = await PostgreSqlIntegrationTestDatabase.TryCreateAsync();
        var manager = new PostgreSqlDurableRuntimeSchemaManager(database.DataSource);
        await manager.ApplyAsync();
        await ExecuteNonQueryAsync(
            database.DataSource,
            """
            DO $$
            DECLARE
                next_child text := format('schedule_history_%s', to_char(date_trunc('month', CURRENT_DATE) + interval '1 month', 'YYYYMM'));
            BEGIN
                EXECUTE format('DROP TABLE appsurface_durable.%I', next_child);
            END $$;
            """);

        await ExecuteNonQueryAsync(
            database.DataSource,
            "SELECT appsurface_durable.ensure_schedule_history_partitions();");
        await using var verify = database.DataSource.CreateCommand(
            """
            WITH next_child AS
            (
                SELECT to_regclass(format(
                    'appsurface_durable.schedule_history_%s',
                    to_char(date_trunc('month', CURRENT_DATE) + interval '1 month', 'YYYYMM'))) AS relation_id
            )
            SELECT relation.relrowsecurity
                   AND relation.relforcerowsecurity
                   AND EXISTS
                   (
                       SELECT 1
                       FROM pg_catalog.pg_policy AS policy
                       WHERE policy.polrelid = next_child.relation_id
                         AND policy.polname = 'schedule_history_scope_isolation'
                   )
            FROM next_child
            JOIN pg_catalog.pg_class AS relation ON relation.oid = next_child.relation_id;
            """);

        Assert.True((bool)(await verify.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task ModifiedMigrationHistory_FailsClosed()
    {
        await using var database = await PostgreSqlIntegrationTestDatabase.TryCreateAsync();
        var manager = new PostgreSqlDurableRuntimeSchemaManager(database.DataSource);
        await manager.ApplyAsync();
        await using (var command = database.DataSource.CreateCommand(
            "UPDATE appsurface_durable.schema_migration SET sha256 = repeat('0', 64) WHERE version = 1;"))
        {
            await command.ExecuteNonQueryAsync();
        }

        var status = await manager.GetStatusAsync();
        var exception = await Assert.ThrowsAsync<DurableRuntimeSchemaException>(async () => await manager.ValidateAsync());

        Assert.Equal(DurableRuntimeSchemaCompatibility.Inconsistent, status.Compatibility);
        Assert.Equal(status.Compatibility, exception.Status.Compatibility);
        Assert.Equal(status.InstalledVersion, exception.Status.InstalledVersion);
        Assert.Equal(status.Problem, exception.Status.Problem);
    }

    [Fact]
    public async Task FailedMigration_RollsBackPartialDdlAndRetriesFromLastCommittedVersion()
    {
        await using var database = await PostgreSqlIntegrationTestDatabase.TryCreateAsync();
        var embedded = DurablePostgreSqlMigrationCatalog.Load();
        var failingMigration = new DurablePostgreSqlMigration(
            3,
            "forced_failure",
            "CREATE TABLE appsurface_durable.rollback_probe (id integer); SELECT 1 / 0;",
            new string('0', 64));
        var failingManager = new PostgreSqlDurableRuntimeSchemaManager(
            database.DataSource,
            [embedded[0], embedded[1], failingMigration]);

        var exception = await Assert.ThrowsAsync<PostgresException>(async () => await failingManager.ApplyAsync());

        Assert.Equal(PostgresErrorCodes.DivisionByZero, exception.SqlState);
        await using (var partialDdl = database.DataSource.CreateCommand(
            "SELECT to_regclass('appsurface_durable.rollback_probe') IS NOT NULL;"))
        {
            Assert.False((bool)(await partialDdl.ExecuteScalarAsync())!);
        }

        var retryManager = new PostgreSqlDurableRuntimeSchemaManager(database.DataSource);
        var afterFailure = await retryManager.GetStatusAsync();
        Assert.Equal(DurableRuntimeSchemaCompatibility.UpgradeRequired, afterFailure.Compatibility);
        Assert.Equal(2, afterFailure.InstalledVersion);
        Assert.Equal([1, 2], afterFailure.AppliedVersions);

        var retry = await retryManager.ApplyAsync();
        var compatible = await retryManager.GetStatusAsync();
        Assert.Equal([3, 4, 5, 6, 7, 8, 9, 10, 11, 12], retry.AppliedVersions);
        Assert.True(compatible.IsCompatible);
        Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12], compatible.AppliedVersions);
    }

    [Fact]
    public async Task WorkContractDiscoveryMigration_RollsBackItsPolicyIndexAndFunction()
    {
        await using var database = await PostgreSqlIntegrationTestDatabase.TryCreateAsync();
        var embedded = DurablePostgreSqlMigrationCatalog.Load();
        var beforeDiscovery = new PostgreSqlDurableRuntimeSchemaManager(database.DataSource, embedded.Take(8).ToArray());
        await beforeDiscovery.ApplyAsync();
        var failingNinth = embedded[8] with
        {
            Sql = $"{embedded[8].Sql}\nSELECT 1 / 0;",
            Sha256 = new string('0', 64),
        };
        var failingManager = new PostgreSqlDurableRuntimeSchemaManager(
            database.DataSource,
            [.. embedded.Take(8), failingNinth]);

        var exception = await Assert.ThrowsAsync<PostgresException>(async () => await failingManager.ApplyAsync());

        Assert.Equal(PostgresErrorCodes.DivisionByZero, exception.SqlState);
        await using (var discoveryObjects = database.DataSource.CreateCommand(
            """
            SELECT to_regprocedure('appsurface_durable.discover_work_dispatch(text[], text[], integer)') IS NULL,
                   to_regclass('appsurface_durable.ix_work_contract_dispatch_lookup') IS NULL,
                   NOT EXISTS
                   (
                       SELECT 1
                       FROM pg_catalog.pg_policy AS policy
                       WHERE policy.polrelid = 'appsurface_durable.work'::pg_catalog.regclass
                         AND policy.polname = 'work_contract_discovery_owner'
                   );
            """))
        {
            await using var reader = await discoveryObjects.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.True(reader.GetBoolean(0));
            Assert.True(reader.GetBoolean(1));
            Assert.True(reader.GetBoolean(2));
        }

        var retry = await new PostgreSqlDurableRuntimeSchemaManager(database.DataSource).ApplyAsync();
        Assert.Equal([9, 10, 11, 12], retry.AppliedVersions);
    }

    [Fact]
    public async Task RuntimeHealthMigration_FailsFastWhenAScheduleWriterStillOwnsTheTable()
    {
        await using var database = await PostgreSqlIntegrationTestDatabase.TryCreateAsync();
        var embedded = DurablePostgreSqlMigrationCatalog.Load();
        var schemaNine = new PostgreSqlDurableRuntimeSchemaManager(
            database.DataSource,
            embedded.Take(9).ToArray());
        await schemaNine.ApplyAsync();

        await using var writerConnection = await database.DataSource.OpenConnectionAsync();
        await using var writerTransaction = await writerConnection.BeginTransactionAsync();
        await using (var writerLock = new NpgsqlCommand(
            "LOCK TABLE appsurface_durable.schedule_dispatch IN ROW EXCLUSIVE MODE;",
            writerConnection,
            writerTransaction))
        {
            await writerLock.ExecuteNonQueryAsync();
        }

        var manager = new PostgreSqlDurableRuntimeSchemaManager(database.DataSource);
        var exception = await Assert.ThrowsAsync<PostgresException>(
            async () => await manager.ApplyAsync());

        Assert.Equal(LockNotAvailableSqlState, exception.SqlState);
        var status = await manager.GetStatusAsync();
        Assert.Equal(DurableRuntimeSchemaCompatibility.UpgradeRequired, status.Compatibility);
        Assert.Equal(9, status.InstalledVersion);
        await using (var unchanged = database.DataSource.CreateCommand(
            "SELECT to_regclass('appsurface_durable.ix_schedule_dispatch_lease_expiry_due') IS NULL;"))
        {
            Assert.True((bool)(await unchanged.ExecuteScalarAsync())!);
        }

        await writerTransaction.RollbackAsync();
        var applied = await manager.ApplyAsync();
        Assert.Equal([10, 11, 12], applied.AppliedVersions);
    }

    [Fact]
    public async Task Apply_PreservesTheConfiguredClientDeadlineBeforeMigrationTen()
    {
        await using var database = await PostgreSqlIntegrationTestDatabase.TryCreateAsync();
        await using var blocker = await database.DataSource.OpenConnectionAsync();
        await using var blockerTransaction = await blocker.BeginTransactionAsync();
        await using (var acquire = new NpgsqlCommand("SELECT pg_advisory_xact_lock(441);", blocker, blockerTransaction))
        {
            await acquire.ExecuteNonQueryAsync();
        }

        var applicationName = $"schema-client-deadline-{Guid.NewGuid():N}";
        var connectionString = new NpgsqlConnectionStringBuilder(database.ConnectionString)
        {
            ApplicationName = applicationName,
            CommandTimeout = 3,
            Pooling = false,
        }.ConnectionString;
        await using var shortTimeoutDataSource = NpgsqlDataSource.Create(connectionString);
        var embedded = DurablePostgreSqlMigrationCatalog.Load();
        // Hold the migration until the client deadline fires instead of racing a short sleep against runner load.
        // The server deadline bounds a broken client timeout, while the real migration keeps retry/history valid.
        var delayedMigration = embedded[0] with
        {
            Sql =
                """
                SET LOCAL statement_timeout = '15s';
                SELECT pg_advisory_xact_lock(441);

                """ + embedded[0].Sql,
            Sha256 = new string('0', 64),
        };
        var manager = new PostgreSqlDurableRuntimeSchemaManager(
            shortTimeoutDataSource,
            [delayedMigration]);

        var applyTask = manager.ApplyAsync().AsTask();
        _ = await WaitForBackendAsync(database.DataSource, applicationName);
        var exception = await Assert.ThrowsAsync<NpgsqlException>(
            async () => await applyTask.WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.IsType<TimeoutException>(exception.InnerException);
        Assert.Equal(DurableRuntimeSchemaCompatibility.Missing, (await manager.GetStatusAsync()).Compatibility);

        await blockerTransaction.RollbackAsync();
        var retryManager = new PostgreSqlDurableRuntimeSchemaManager(database.DataSource, [delayedMigration]);
        var retried = await retryManager.ApplyAsync();
        Assert.Equal([1], retried.AppliedVersions);
        Assert.True((await retryManager.GetStatusAsync()).IsCompatible);
    }

    [Fact]
    public async Task Apply_UsesAnExtendedClientDeadlineForMigrationTen()
    {
        await using var database = await PostgreSqlIntegrationTestDatabase.TryCreateAsync();
        var embedded = DurablePostgreSqlMigrationCatalog.Load();
        var schemaNine = new PostgreSqlDurableRuntimeSchemaManager(
            database.DataSource,
            embedded.Take(9).ToArray());
        await schemaNine.ApplyAsync();
        var connectionString = new NpgsqlConnectionStringBuilder(database.ConnectionString)
        {
            CommandTimeout = 1,
            Pooling = false,
        }.ConnectionString;
        await using var shortTimeoutDataSource = NpgsqlDataSource.Create(connectionString);
        var delayedTenth = embedded[9] with
        {
            Sql =
                """
                SET LOCAL statement_timeout = '5s';
                SELECT pg_sleep(2);
                """,
            Sha256 = new string('0', 64),
        };
        var manager = new PostgreSqlDurableRuntimeSchemaManager(
            shortTimeoutDataSource,
            [.. embedded.Take(9), delayedTenth]);

        var result = await manager.ApplyAsync();
        var status = await manager.GetStatusAsync();

        Assert.Equal([10], result.AppliedVersions);
        Assert.True(status.IsCompatible);
        var extended = Assert.Single(
            embedded,
            migration => migration.Version == 10);
        Assert.Equal(10, extended.Version);
        Assert.Equal(330, extended.CommandTimeoutSeconds);
    }

    [Fact]
    public async Task Apply_UsesMigrationOwnedClientDeadlineBeforeMigrationTen()
    {
        await using var database = await PostgreSqlIntegrationTestDatabase.TryCreateAsync();
        var embedded = DurablePostgreSqlMigrationCatalog.Load();
        var connectionString = new NpgsqlConnectionStringBuilder(database.ConnectionString)
        {
            CommandTimeout = 1,
            Pooling = false,
        }.ConnectionString;
        await using var shortTimeoutDataSource = NpgsqlDataSource.Create(connectionString);
        var delayedFirstWithOverride = embedded[0] with
        {
            Sql = embedded[0].Sql +
                """

                SET LOCAL statement_timeout = '5s';
                SELECT pg_sleep(2);
                """,
            Sha256 = new string('0', 64),
            CommandTimeoutSeconds = 5,
        };
        var manager = new PostgreSqlDurableRuntimeSchemaManager(
            shortTimeoutDataSource,
            [delayedFirstWithOverride]);

        var result = await manager.ApplyAsync();

        Assert.Equal([1], result.AppliedVersions);
        Assert.True((await manager.GetStatusAsync()).IsCompatible);
    }

    [Fact]
    public async Task RuntimeHealthMigration_OwnerDriftFailsBeforeDdlAndRetriesAfterRoleRepair()
    {
        await using var database = await PostgreSqlIntegrationTestDatabase.TryCreateAsync();
        var embedded = DurablePostgreSqlMigrationCatalog.Load();
        var schemaNine = new PostgreSqlDurableRuntimeSchemaManager(
            database.DataSource,
            embedded.Take(9).ToArray());
        await schemaNine.ApplyAsync();
        var driftOwner = $"migration_10_drift_{Guid.NewGuid():N}";

        await ExecuteNonQueryAsync(
            database.DataSource,
            $"""
            CREATE ROLE {driftOwner} NOLOGIN;
            ALTER FUNCTION appsurface_durable.runtime_due_dispatch_health(integer) OWNER TO {driftOwner};
            """);

        try
        {
            var manager = new PostgreSqlDurableRuntimeSchemaManager(database.DataSource);
            var exception = await Assert.ThrowsAsync<PostgresException>(async () => await manager.ApplyAsync());

            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, exception.SqlState);
            Assert.Contains("ownership preflight failed", exception.MessageText, StringComparison.Ordinal);
            Assert.Contains("configure-postgresql-roles.sql", exception.Hint, StringComparison.Ordinal);
            await using (var unchanged = database.DataSource.CreateCommand(
                """
                SELECT (SELECT max(version) FROM appsurface_durable.schema_migration) = 9,
                       to_regclass('appsurface_durable.ix_schedule_dispatch_lease_expiry_due') IS NULL,
                       (
                           SELECT routine.provolatile = 'v'
                           FROM pg_catalog.pg_proc AS routine
                           WHERE routine.oid =
                               'appsurface_durable.runtime_due_dispatch_health(integer)'::pg_catalog.regprocedure
                       );
                """))
            {
                await using var reader = await unchanged.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.True(reader.GetBoolean(0));
                Assert.True(reader.GetBoolean(1));
                Assert.True(reader.GetBoolean(2));
            }

            await ExecuteNonQueryAsync(
                database.DataSource,
                "ALTER FUNCTION appsurface_durable.runtime_due_dispatch_health(integer) OWNER TO CURRENT_USER;");
            var repaired = await manager.ApplyAsync();
            Assert.Equal([10, 11, 12], repaired.AppliedVersions);
        }
        finally
        {
            await ExecuteNonQueryAsync(
                database.DataSource,
                "ALTER FUNCTION appsurface_durable.runtime_due_dispatch_health(integer) OWNER TO CURRENT_USER;");
            await ExecuteNonQueryAsync(database.DataSource, $"DROP ROLE IF EXISTS {driftOwner};");
        }
    }

    [Fact]
    public async Task RuntimeHealthMigration_MissingSchemaNineFunctionFailsBeforeDdl()
    {
        await using var database = await PostgreSqlIntegrationTestDatabase.TryCreateAsync();
        var embedded = DurablePostgreSqlMigrationCatalog.Load();
        var schemaNine = new PostgreSqlDurableRuntimeSchemaManager(
            database.DataSource,
            embedded.Take(9).ToArray());
        await schemaNine.ApplyAsync();
        await ExecuteNonQueryAsync(
            database.DataSource,
            "DROP FUNCTION appsurface_durable.runtime_due_dispatch_health(integer);");
        var manager = new PostgreSqlDurableRuntimeSchemaManager(database.DataSource);

        var exception = await Assert.ThrowsAsync<PostgresException>(async () => await manager.ApplyAsync());

        Assert.Equal("42704", exception.SqlState);
        Assert.Contains("schema-9 function is missing", exception.MessageText, StringComparison.Ordinal);
        var status = await manager.GetStatusAsync();
        Assert.Equal(9, status.InstalledVersion);
        await using var unchanged = database.DataSource.CreateCommand(
            "SELECT to_regclass('appsurface_durable.ix_schedule_dispatch_lease_expiry_due') IS NULL;");
        Assert.True((bool)(await unchanged.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task RuntimeHealthMigration_PreservesOwnerAndSecurityBoundaryWhileReconcilingPublicExecute()
    {
        await using var database = await PostgreSqlIntegrationTestDatabase.TryCreateAsync();
        var embedded = DurablePostgreSqlMigrationCatalog.Load();
        var schemaNine = new PostgreSqlDurableRuntimeSchemaManager(
            database.DataSource,
            embedded.Take(9).ToArray());
        await schemaNine.ApplyAsync();
        await ExecuteNonQueryAsync(
            database.DataSource,
            "GRANT EXECUTE ON FUNCTION appsurface_durable.runtime_due_dispatch_health(integer) TO PUBLIC;");

        await using (var before = database.DataSource.CreateCommand(
            """
            SELECT owner_role.rolname = current_user,
                   routine.prosecdef,
                   routine.provolatile::text,
                   routine.proconfig,
                   has_function_privilege(
                       'public',
                       'appsurface_durable.runtime_due_dispatch_health(integer)',
                       'EXECUTE')
            FROM pg_catalog.pg_proc AS routine
            JOIN pg_catalog.pg_roles AS owner_role ON owner_role.oid = routine.proowner
            WHERE routine.oid =
                'appsurface_durable.runtime_due_dispatch_health(integer)'::pg_catalog.regprocedure;
            """))
        {
            await using var reader = await before.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.True(reader.GetBoolean(0));
            Assert.True(reader.GetBoolean(1));
            Assert.Equal("v", reader.GetString(2));
            Assert.Equal(
                ["search_path=pg_catalog, appsurface_durable"],
                reader.GetFieldValue<string[]>(3));
            Assert.True(reader.GetBoolean(4));
            Assert.False(await reader.ReadAsync());
        }

        var applied = await new PostgreSqlDurableRuntimeSchemaManager(database.DataSource).ApplyAsync();
        Assert.Equal([10, 11, 12], applied.AppliedVersions);
        await using (var after = database.DataSource.CreateCommand(
            """
            SELECT owner_role.rolname = current_user,
                   routine.prosecdef,
                   routine.provolatile::text,
                   routine.proconfig,
                   NOT has_function_privilege(
                       'public',
                       'appsurface_durable.runtime_due_dispatch_health(integer)',
                       'EXECUTE'),
                   routine.proacl IS NOT NULL
                   AND NOT EXISTS
                   (
                       SELECT 1
                       FROM pg_catalog.aclexplode(routine.proacl) AS privilege
                       WHERE privilege.grantee = 0
                         AND privilege.privilege_type = 'EXECUTE'
                   )
            FROM pg_catalog.pg_proc AS routine
            JOIN pg_catalog.pg_roles AS owner_role ON owner_role.oid = routine.proowner
            WHERE routine.oid =
                'appsurface_durable.runtime_due_dispatch_health(integer)'::pg_catalog.regprocedure;
            """))
        {
            await using var reader = await after.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.True(reader.GetBoolean(0));
            Assert.True(reader.GetBoolean(1));
            Assert.Equal("s", reader.GetString(2));
            Assert.Equal(
                ["search_path=pg_catalog, appsurface_durable, pg_temp"],
                reader.GetFieldValue<string[]>(3));
            Assert.True(reader.GetBoolean(4));
            Assert.True(reader.GetBoolean(5));
            Assert.False(await reader.ReadAsync());
        }

        await using var hostileConnection = await database.DataSource.OpenConnectionAsync();
        await using (var hostileObjects = hostileConnection.CreateCommand())
        {
            hostileObjects.CommandText =
                """
                CREATE TEMP TABLE dispatch
                    (aggregate_kind text, state text, due_at timestamp with time zone);
                CREATE TEMP TABLE flow_dispatch
                    (state text, due_at timestamp with time zone);
                CREATE TEMP TABLE schedule_dispatch
                    (state text, due_at timestamp with time zone, lease_expires_at timestamp with time zone);
                INSERT INTO dispatch VALUES ('work', 'available', '-infinity');
                INSERT INTO flow_dispatch VALUES ('available', '-infinity');
                INSERT INTO schedule_dispatch VALUES ('available', '-infinity', NULL);
                SET search_path = pg_temp, public;
                """;
            await hostileObjects.ExecuteNonQueryAsync();
        }

        await using (var invoke = hostileConnection.CreateCommand())
        {
            invoke.CommandText =
                """
                SELECT due_count, oldest_due_at
                FROM appsurface_durable.runtime_due_dispatch_health(7);
                """;
            await using var reader = await invoke.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(0L, reader.GetInt64(0));
            Assert.True(reader.IsDBNull(1));
            Assert.False(await reader.ReadAsync());
        }
    }

    [Fact]
    public async Task RuntimeDueDispatchHealth_UsesClaimableOrReclaimableTimeForEverySurfaceMask()
    {
        await using var database = await PostgreSqlIntegrationTestDatabase.TryCreateAsync();
        await new PostgreSqlDurableRuntimeSchemaManager(database.DataSource).ApplyAsync();
        await using (var seed = database.DataSource.CreateCommand(
            """
            INSERT INTO appsurface_durable.scope (scope_id)
            VALUES ('health-work'), ('health-flow'), ('health-schedule');

            INSERT INTO appsurface_durable.work
            (
                scope_id, work_id, activity_id, command_id, idempotency_key,
                work_name, work_version, contract_id, payload_schema_version, codec_id,
                payload, payload_sha256, payload_classification, payload_retention,
                request_fingerprint_schema, request_fingerprint_sha256,
                state, provider_safety, due_at, scope_generation, runtime_epoch,
                maximum_attempts, maximum_elapsed, backoff_algorithm,
                initial_retry_delay, maximum_retry_delay,
                lease_duration, lease_renewal_cadence, maximum_lease_lifetime
            )
            SELECT
                'health-work', 'work-' || value, 'activity-' || value, 'command-' || value, 'key-' || value,
                'health-work', 'v1', 'health-contract', 'v1', 'application/json',
                decode('00', 'hex'), decode(repeat('00', 32), 'hex'), 'internal', 'default',
                'health-request-v1', repeat('0', 64),
                'pending', 'idempotent',
                CASE value
                    WHEN 1 THEN timestamp with time zone '2000-01-01 00:00:00+00'
                    WHEN 2 THEN timestamp with time zone '2000-01-02 00:00:00+00'
                    ELSE timestamp with time zone '2100-01-01 00:00:00+00'
                END,
                1, gen_random_uuid(), 3, interval '1 hour', 'exponential-v1',
                interval '1 second', interval '1 minute',
                interval '30 seconds', interval '10 seconds', interval '5 minutes'
            FROM generate_series(1, 3) AS value;

            INSERT INTO appsurface_durable.dispatch
                (dispatch_id, scope_id, aggregate_kind, aggregate_id, due_at, state, expected_revision)
            SELECT
                md5('health-work-dispatch-' || value)::uuid,
                'health-work',
                'work',
                'work-' || value,
                CASE value
                    WHEN 1 THEN timestamp with time zone '2000-01-01 00:00:00+00'
                    WHEN 2 THEN timestamp with time zone '2000-01-02 00:00:00+00'
                    ELSE timestamp with time zone '2100-01-01 00:00:00+00'
                END,
                CASE value WHEN 1 THEN 'available' ELSE 'leased' END,
                1
            FROM generate_series(1, 3) AS value;

            INSERT INTO appsurface_durable.flow_instance
            (
                scope_id, flow_instance_id, flow_id, flow_version, manifest_id, authoring_model,
                definition_fingerprint_schema, definition_fingerprint_sha256, current_node_id,
                state, revision, scope_generation, runtime_epoch
            )
            SELECT
                'health-flow', 'flow-' || value, 'health-flow', 'v1', 'health-manifest', 'tests',
                'health-definition-v1', repeat('0', 64), 'start', 'ready', 1, 1, gen_random_uuid()
            FROM generate_series(1, 3) AS value;

            INSERT INTO appsurface_durable.flow_dispatch
                (dispatch_id, scope_id, kind, flow_instance_id, due_at, state, expected_revision)
            SELECT
                md5('health-flow-dispatch-' || value)::uuid,
                'health-flow',
                'flow',
                'flow-' || value,
                CASE value
                    WHEN 1 THEN timestamp with time zone '2001-01-01 00:00:00+00'
                    WHEN 2 THEN timestamp with time zone '2001-01-02 00:00:00+00'
                    ELSE timestamp with time zone '2100-01-01 00:00:00+00'
                END,
                CASE value WHEN 1 THEN 'available' ELSE 'leased' END,
                1
            FROM generate_series(1, 3) AS value;

            INSERT INTO appsurface_durable.schedule_definition
            (
                scope_id, schedule_id, state, active_generation, revision, accepted_at_utc,
                cursor_utc, next_due_utc, scope_generation, runtime_epoch
            )
            SELECT
                'health-schedule', 'schedule-' || value, 'active', 1, 1,
                timestamp with time zone '2000-01-01 00:00:00+00',
                timestamp with time zone '2000-01-01 00:00:00+00',
                timestamp with time zone '2100-01-01 00:00:00+00',
                1, gen_random_uuid()
            FROM generate_series(1, 3) AS value;

            INSERT INTO appsurface_durable.schedule_dispatch
                (scope_id, schedule_id, dispatch_revision, due_at, state, lease_owner, lease_generation, lease_expires_at)
            VALUES
                ('health-schedule', 'schedule-1', 1, timestamp with time zone '2002-01-03 00:00:00+00',
                 'available', NULL, 0, NULL),
                ('health-schedule', 'schedule-2', 2, timestamp with time zone '1990-01-01 00:00:00+00',
                 'leased', 'expired-worker', 1, timestamp with time zone '2002-01-02 00:00:00+00'),
                ('health-schedule', 'schedule-3', 3, timestamp with time zone '1980-01-01 00:00:00+00',
                 'leased', 'active-worker', 1, timestamp with time zone '2100-01-01 00:00:00+00');
            """))
        {
            await seed.ExecuteNonQueryAsync();
        }

        var expected = new[]
        {
            (Mask: 1, Count: 2L, Oldest: new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero)),
            (Mask: 2, Count: 2L, Oldest: new DateTimeOffset(2001, 1, 1, 0, 0, 0, TimeSpan.Zero)),
            (Mask: 3, Count: 4L, Oldest: new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero)),
            (Mask: 4, Count: 2L, Oldest: new DateTimeOffset(2002, 1, 2, 0, 0, 0, TimeSpan.Zero)),
            (Mask: 5, Count: 4L, Oldest: new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero)),
            (Mask: 6, Count: 4L, Oldest: new DateTimeOffset(2001, 1, 1, 0, 0, 0, TimeSpan.Zero)),
            (Mask: 7, Count: 6L, Oldest: new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero)),
        };
        foreach (var item in expected)
        {
            await using var command = database.DataSource.CreateCommand(
                """
                SELECT due_count, oldest_due_at
                FROM appsurface_durable.runtime_due_dispatch_health(@surfaces);
                """);
            command.Parameters.AddWithValue("surfaces", item.Mask);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(item.Count, reader.GetInt64(0));
            Assert.Equal(item.Oldest, reader.GetFieldValue<DateTimeOffset>(1));
            Assert.False(await reader.ReadAsync());
        }
    }

    [Fact]
    public async Task WorkContractDiscovery_RejectsInvalidSelections()
    {
        await using var database = await PostgreSqlIntegrationTestDatabase.TryCreateAsync();
        await new PostgreSqlDurableRuntimeSchemaManager(database.DataSource).ApplyAsync();
        var invalidCalls = new[]
        {
            "SELECT * FROM appsurface_durable.discover_work_dispatch(NULL, ARRAY['v1'], 1);",
            "SELECT * FROM appsurface_durable.discover_work_dispatch(ARRAY['tests.selection'], NULL, 1);",
            "SELECT * FROM appsurface_durable.discover_work_dispatch(ARRAY[]::text[], ARRAY[]::text[], 1);",
            "SELECT * FROM appsurface_durable.discover_work_dispatch(ARRAY['tests.selection'], ARRAY['v1', 'v2'], 1);",
            "SELECT * FROM appsurface_durable.discover_work_dispatch(ARRAY[NULL]::text[], ARRAY['v1'], 1);",
            "SELECT * FROM appsurface_durable.discover_work_dispatch(ARRAY['   '], ARRAY['v1'], 1);",
            "SELECT * FROM appsurface_durable.discover_work_dispatch(ARRAY[E'tests\\nselection'], ARRAY['v1'], 1);",
            "SELECT * FROM appsurface_durable.discover_work_dispatch(ARRAY['invalid selection'], ARRAY['v1'], 1);",
            $"SELECT * FROM appsurface_durable.discover_work_dispatch(ARRAY['{new string('n', 201)}'], ARRAY['v1'], 1);",
            $"SELECT * FROM appsurface_durable.discover_work_dispatch(ARRAY['tests.selection'], ARRAY['{new string('v', 101)}'], 1);",
            "SELECT * FROM appsurface_durable.discover_work_dispatch(ARRAY['tests.selection', 'tests.selection'], ARRAY['v1', 'v1'], 1);",
            "SELECT * FROM appsurface_durable.discover_work_dispatch(ARRAY['tests.selection'], ARRAY['v1'], NULL);",
            "SELECT * FROM appsurface_durable.discover_work_dispatch(ARRAY['tests.selection'], ARRAY['v1'], 0);",
            "SELECT * FROM appsurface_durable.discover_work_dispatch(ARRAY['tests.selection'], ARRAY['v1'], 1001);",
            "SELECT * FROM appsurface_durable.discover_work_dispatch(ARRAY(SELECT 'tests.selection.' || generate_series(1, 10001)), ARRAY(SELECT 'v1' FROM generate_series(1, 10001)), 1);",
        };

        foreach (var invalidCall in invalidCalls)
        {
            var exception = await Assert.ThrowsAsync<PostgresException>(async () =>
            {
                await using var command = database.DataSource.CreateCommand(invalidCall);
                await command.ExecuteNonQueryAsync();
            });
            Assert.Equal(PostgresErrorCodes.InvalidParameterValue, exception.SqlState);
        }
    }

    [Fact]
    public async Task WorkContractDiscovery_AcceptsBoundarySelectionAndOrdersCappedCandidates()
    {
        await using var database = await PostgreSqlIntegrationTestDatabase.TryCreateAsync();
        await new PostgreSqlDurableRuntimeSchemaManager(database.DataSource).ApplyAsync();
        await using (var seed = database.DataSource.CreateCommand(
            """
            INSERT INTO appsurface_durable.scope (scope_id)
            VALUES ('contract-discovery-boundary');

            WITH seeded AS
            (
                SELECT value,
                       CASE value
                           WHEN 1 THEN repeat('n', 196) || '.-:_'
                           WHEN 2 THEN 'Tests.Selection.Case'
                           WHEN 3 THEN 'tests.selection.case'
                           ELSE 'tests.selection.' || value
                       END AS work_name,
                       CASE WHEN value = 1 THEN repeat('v', 96) || '.-:_' ELSE 'v1' END AS work_version
                FROM generate_series(1, 1001) AS value
            )
            INSERT INTO appsurface_durable.work
            (
                scope_id, work_id, activity_id, command_id, idempotency_key, work_name, work_version,
                contract_id, payload_schema_version, codec_id, payload, payload_sha256, payload_classification,
                payload_retention, request_fingerprint_schema, request_fingerprint_sha256, state, provider_safety,
                due_at, scope_generation, runtime_epoch, maximum_attempts, maximum_elapsed, backoff_algorithm,
                initial_retry_delay, maximum_retry_delay, lease_duration, lease_renewal_cadence, maximum_lease_lifetime
            )
            SELECT 'contract-discovery-boundary',
                   'contract-discovery-work-' || value,
                   'contract-discovery-activity-' || value,
                   'contract-discovery-command-' || value,
                   'contract-discovery-key-' || value,
                   work_name, work_version,
                   'tests.contract-discovery', 'v1', 'tests.codec', decode('00', 'hex'), decode(repeat('0', 64), 'hex'),
                   'approved_application', 'default', 'sha256', repeat('0', 64), 'pending', 'idempotent',
                   clock_timestamp(), 1, @runtime_epoch, 2, interval '1 minute', 'exponential-v1',
                   interval '1 second', interval '1 second', interval '10 seconds', interval '5 seconds', interval '1 minute'
            FROM seeded;

            WITH seeded AS
            (
                SELECT value FROM generate_series(1, 1001) AS value
            )
            INSERT INTO appsurface_durable.dispatch
                (dispatch_id, scope_id, aggregate_kind, aggregate_id, due_at, state, expected_revision, priority)
            SELECT md5('contract-discovery-dispatch-' || value)::uuid,
                   'contract-discovery-boundary',
                   'work',
                   'contract-discovery-work-' || value,
                   CASE value
                       WHEN 1 THEN timestamp with time zone '2000-01-01 00:00:00+00'
                       WHEN 2 THEN timestamp with time zone '2000-01-01 00:01:00+00'
                       WHEN 3 THEN timestamp with time zone '2000-01-01 00:01:00+00'
                       ELSE timestamp with time zone '2000-01-01 00:02:00+00'
                   END,
                   'available',
                   1,
                   CASE value
                       WHEN 2 THEN 1
                       WHEN 3 THEN 2
                       ELSE 0
                   END
            FROM seeded;
            """))
        {
            seed.Parameters.AddWithValue("runtime_epoch", Guid.NewGuid());
            Assert.Equal(2_003, await seed.ExecuteNonQueryAsync());
        }

        await using var discover = database.DataSource.CreateCommand(
            """
            WITH contracts AS
            (
                SELECT value,
                       CASE value
                           WHEN 1 THEN repeat('n', 196) || '.-:_'
                           WHEN 2 THEN 'Tests.Selection.Case'
                           WHEN 3 THEN 'tests.selection.case'
                           ELSE 'tests.selection.' || value
                       END AS work_name,
                       CASE WHEN value = 1 THEN repeat('v', 96) || '.-:_' ELSE 'v1' END AS work_version
                FROM generate_series(1, 10000) AS value
            )
            SELECT aggregate_id
            FROM appsurface_durable.discover_work_dispatch(
                ARRAY(SELECT work_name FROM contracts ORDER BY value),
                ARRAY(SELECT work_version FROM contracts ORDER BY value),
                1000);
            """);
        await using var reader = await discover.ExecuteReaderAsync();
        var aggregateIds = new List<string>();
        while (await reader.ReadAsync())
        {
            aggregateIds.Add(reader.GetString(0));
        }

        Assert.Equal(1000, aggregateIds.Count);
        Assert.Equal(
            ["contract-discovery-work-1", "contract-discovery-work-3", "contract-discovery-work-2"],
            aggregateIds.Take(3));
        Assert.Equal(1000, aggregateIds.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public async Task RoleRecipe_RejectsUnsafeRolesAndPrivilegesAndRemovesPreexistingRuntimeOwnership()
    {
        _output.WriteLine("RoleRecipe unsafe-role test: locating repository and packing provider.");
        var repositoryRoot = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
        var packagedRecipe = await PackagedRoleRecipeAsync(repositoryRoot, _output.WriteLine);
        const string containerRecipePath = "/tmp/configure-postgresql-roles.sql";
        _output.WriteLine("RoleRecipe unsafe-role test: package extracted; constructing PostgreSQL container.");
        await using var container = new PostgreSqlBuilder(PostgreSqlTestContainerImage.Reference)
            .WithDatabase(RoleRecipeDatabase)
            .WithUsername(RoleRecipeUsername)
            .WithPassword(RoleRecipePassword)
            .WithResourceMapping(packagedRecipe, FilePath.Of(containerRecipePath))
            .Build();
        _output.WriteLine("RoleRecipe unsafe-role test: starting PostgreSQL container.");
        await StartRoleRecipeContainerAsync(container, _output.WriteLine);
        _output.WriteLine("RoleRecipe unsafe-role test: PostgreSQL container started.");
        await using var dataSource = NpgsqlDataSource.Create(container.GetConnectionString());
        await new PostgreSqlDurableRuntimeSchemaManager(dataSource).ApplyAsync();
        await using (var roles = dataSource.CreateCommand(
            $"""
            CREATE ROLE durable_owner NOLOGIN NOSUPERUSER NOBYPASSRLS;
            CREATE ROLE durable_dispatcher LOGIN PASSWORD '{DispatcherRoleTestPassword}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;
            CREATE ROLE durable_runtime LOGIN PASSWORD '{RuntimeRoleTestPassword}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;
            CREATE ROLE durable_retention LOGIN PASSWORD '{RetentionRoleTestPassword}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;
            CREATE ROLE unrelated_login LOGIN PASSWORD '{UnrelatedRoleTestPassword}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;
            CREATE ROLE bypass_dispatcher LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION BYPASSRLS;
            CREATE ROLE createdb_dispatcher LOGIN NOSUPERUSER CREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;
            CREATE ROLE nologin_dispatcher NOLOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;
            CREATE ROLE owner_inheriting_runtime LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;
            CREATE ROLE member_dispatcher LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;
            CREATE ROLE member_runtime LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;
            CREATE ROLE direct_privilege_dispatcher LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;
            CREATE ROLE direct_privilege_runtime LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;
            CREATE ROLE column_privilege_runtime LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;
            CREATE ROLE sequence_privilege_dispatcher LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;
            CREATE ROLE grant_option_dispatcher LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;
            CREATE ROLE schema_grant_option_runtime LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;
            CREATE ROLE database_owner_runtime LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;
            CREATE ROLE inherited_privilege_dispatcher LOGIN NOINHERIT NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;
            CREATE ROLE inherited_privilege_runtime LOGIN NOINHERIT NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;
            CREATE ROLE dispatcher_privilege_parent NOLOGIN NOSUPERUSER NOBYPASSRLS;
            CREATE ROLE runtime_privilege_parent NOLOGIN NOSUPERUSER NOBYPASSRLS;
            CREATE ROLE downstream_dispatcher LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;
            CREATE ROLE downstream_login LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;
            GRANT durable_owner TO owner_inheriting_runtime;
            GRANT member_dispatcher TO member_runtime;
            GRANT dispatcher_privilege_parent TO inherited_privilege_dispatcher WITH INHERIT FALSE, SET TRUE;
            GRANT runtime_privilege_parent TO inherited_privilege_runtime WITH INHERIT FALSE, SET TRUE;
            GRANT downstream_dispatcher TO downstream_login;
            """))
        {
            await roles.ExecuteNonQueryAsync();
        }

        var baseline = await RunRoleRecipeAsync(
            container,
            containerRecipePath,
            "durable_owner",
            CreateRolePairsManifest(("durable_dispatcher", "durable_runtime", "full")));
        Assert.True(
            baseline.ExitCode == 0,
            $"The clean baseline role recipe failed. stdout: {baseline.Stdout} stderr: {baseline.Stderr}");

        // A matching policy name outside the Durable schema must not hide the missing
        // runtime policy from the relation-scoped reconciliation branch. The PUBLIC
        // runtime policy baseline remains, so the bootstrap precheck still applies.
        await ExecuteNonQueryAsync(
            dataSource,
            "DROP POLICY runtime_heartbeat_runtime_role ON appsurface_durable.runtime_heartbeat; " +
            "CREATE SCHEMA unrelated_policy_schema; " +
            "CREATE TABLE unrelated_policy_schema.runtime_heartbeat (id integer); " +
            "ALTER TABLE unrelated_policy_schema.runtime_heartbeat ENABLE ROW LEVEL SECURITY; " +
            "CREATE POLICY runtime_heartbeat_runtime_role ON unrelated_policy_schema.runtime_heartbeat USING (true) WITH CHECK (true);");
        var unrelatedPolicyName = await RunRoleRecipeAsync(
            container,
            containerRecipePath,
            "durable_owner",
            CreateRolePairsManifest(("durable_dispatcher", "durable_runtime", "full")));
        Assert.True(
            unrelatedPolicyName.ExitCode == 0,
            $"The role recipe did not recreate the missing Durable runtime policy when an unrelated schema had the same policy name. " +
            $"stdout: {unrelatedPolicyName.Stdout} stderr: {unrelatedPolicyName.Stderr}");
        await using (var reconciledPolicy = dataSource.CreateCommand(
            "SELECT EXISTS (SELECT 1 FROM pg_catalog.pg_policy policy " +
            "JOIN pg_catalog.pg_class relation ON relation.oid = policy.polrelid " +
            "JOIN pg_catalog.pg_namespace namespace ON namespace.oid = relation.relnamespace " +
            "WHERE namespace.nspname = 'appsurface_durable' AND relation.relname = 'runtime_heartbeat' " +
            "AND policy.polname = 'runtime_heartbeat_runtime_role');"))
        {
            Assert.True((bool)(await reconciledPolicy.ExecuteScalarAsync())!);
        }
        await ExecuteNonQueryAsync(
            dataSource,
            "DROP SCHEMA unrelated_policy_schema CASCADE;");

        var manifestedPrivilegeCases = new[]
        {
            (Setup: "GRANT TRUNCATE ON appsurface_durable.work TO durable_runtime;", Cleanup: "REVOKE TRUNCATE ON appsurface_durable.work FROM durable_runtime;", Expected: "Dispatcher, scoped runtime, or retention operator role has an effective durable-table privilege outside the package allowlist."),
            (Setup: "GRANT CREATE ON SCHEMA appsurface_durable TO durable_runtime;", Cleanup: "REVOKE CREATE ON SCHEMA appsurface_durable FROM durable_runtime;", Expected: "Dispatcher, scoped runtime, and retention operator roles must not have schema CREATE or grant options."),
            (Setup: "GRANT UPDATE (work_name) ON appsurface_durable.work TO durable_runtime;", Cleanup: "REVOKE UPDATE (work_name) ON appsurface_durable.work FROM durable_runtime;", Expected: "Dispatcher, scoped runtime, or retention operator role has an effective durable-column privilege outside the package allowlist."),
            (Setup: "GRANT UPDATE ON SEQUENCE appsurface_durable.scope_history_event_id_seq TO durable_dispatcher;", Cleanup: "REVOKE UPDATE ON SEQUENCE appsurface_durable.scope_history_event_id_seq FROM durable_dispatcher;", Expected: "Dispatcher, scoped runtime, or retention operator role has an effective durable-sequence privilege outside the package allowlist."),
            (Setup: "GRANT EXECUTE ON FUNCTION appsurface_durable.discover_work_dispatch(text[], text[], integer) TO durable_dispatcher WITH GRANT OPTION;", Cleanup: "REVOKE GRANT OPTION FOR EXECUTE ON FUNCTION appsurface_durable.discover_work_dispatch(text[], text[], integer) FROM durable_dispatcher;", Expected: "Dispatcher, scoped runtime, or retention operator role has an effective durable-function privilege outside the package allowlist."),
            (Setup: "GRANT USAGE ON SCHEMA appsurface_durable TO durable_runtime WITH GRANT OPTION;", Cleanup: "REVOKE GRANT OPTION FOR USAGE ON SCHEMA appsurface_durable FROM durable_runtime;", Expected: "Dispatcher, scoped runtime, and retention operator roles must not have schema CREATE or grant options."),
        };
        foreach (var item in manifestedPrivilegeCases)
        {
            await ExecuteNonQueryAsync(dataSource, item.Setup);
            var hostileManifestedPrivilege = await RunRoleRecipeAsync(
                container,
                containerRecipePath,
                "durable_owner",
                CreateRolePairsManifest(("durable_dispatcher", "durable_runtime", "full")));
            var output = $"{hostileManifestedPrivilege.Stdout}\n{hostileManifestedPrivilege.Stderr}";
            Assert.NotEqual(0, hostileManifestedPrivilege.ExitCode);
            Assert.Contains(item.Expected, output, StringComparison.Ordinal);
            Assert.DoesNotContain("Rejected unmanifested Durable role principal(s)", output, StringComparison.Ordinal);
            await ExecuteNonQueryAsync(dataSource, item.Cleanup);
        }

        await ExecuteNonQueryAsync(dataSource, "ALTER TABLE appsurface_durable.work OWNER TO durable_runtime;");
        var runtimeOwnedRelationSnapshot = await ReadRoleRecipeCatalogSnapshotAsync(dataSource);
        var runtimeOwnedRelation = await RunRoleRecipeAsync(
            container,
            containerRecipePath,
            "durable_owner",
            CreateRolePairsManifest(("durable_dispatcher", "durable_runtime", "full")));
        Assert.NotEqual(0, runtimeOwnedRelation.ExitCode);
        var runtimeOwnedRelationOutput = $"{runtimeOwnedRelation.Stdout}\n{runtimeOwnedRelation.Stderr}";
        Assert.Contains(
            "Rejected Durable ownership by manifest service role",
            runtimeOwnedRelationOutput,
            StringComparison.Ordinal);
        Assert.Contains("durable_runtime", runtimeOwnedRelationOutput, StringComparison.Ordinal);
        Assert.Contains("appsurface_durable.work", runtimeOwnedRelationOutput, StringComparison.Ordinal);
        Assert.Equal(runtimeOwnedRelationSnapshot, await ReadRoleRecipeCatalogSnapshotAsync(dataSource));

        // Repair using the container's bootstrap superuser; the role recipe must never
        // erase the runtime owner's effective authority by silently transferring it.
        await ExecuteNonQueryAsync(dataSource, "ALTER TABLE appsurface_durable.work OWNER TO durable_owner;");

        var rejected = new[]
        {
            (Owner: "durable_owner", Dispatcher: "durable_dispatcher", Runtime: "durable_dispatcher", Expected: "Manifest roles must resolve to distinct restricted", Setup: (string?)null, Cleanup: (string?)null),
            (Owner: "durable_owner", Dispatcher: "bypass_dispatcher", Runtime: "durable_runtime", Expected: "restricted, membership-free LOGIN leaves", Setup: (string?)null, Cleanup: (string?)null),
            (Owner: "durable_owner", Dispatcher: "createdb_dispatcher", Runtime: "durable_runtime", Expected: "restricted, membership-free LOGIN leaves", Setup: (string?)null, Cleanup: (string?)null),
            (Owner: "durable_owner", Dispatcher: "nologin_dispatcher", Runtime: "durable_runtime", Expected: "restricted, membership-free LOGIN leaves", Setup: (string?)null, Cleanup: (string?)null),
            (Owner: "durable_owner", Dispatcher: "durable_dispatcher", Runtime: "owner_inheriting_runtime", Expected: "restricted, membership-free LOGIN leaves", Setup: (string?)null, Cleanup: (string?)null),
            (Owner: "durable_owner", Dispatcher: "member_dispatcher", Runtime: "member_runtime", Expected: "restricted, membership-free LOGIN leaves", Setup: (string?)null, Cleanup: (string?)null),
            (Owner: "durable_owner", Dispatcher: "direct_privilege_dispatcher", Runtime: "durable_runtime", Expected: "Rejected unmanifested Durable role principal(s)", Setup: "GRANT TRUNCATE ON appsurface_durable.work TO direct_privilege_dispatcher;", Cleanup: "REVOKE TRUNCATE ON appsurface_durable.work FROM direct_privilege_dispatcher;"),
            (Owner: "durable_owner", Dispatcher: "durable_dispatcher", Runtime: "direct_privilege_runtime", Expected: "Rejected unmanifested Durable role principal(s)", Setup: "GRANT CREATE ON SCHEMA appsurface_durable TO direct_privilege_runtime;", Cleanup: "REVOKE CREATE ON SCHEMA appsurface_durable FROM direct_privilege_runtime;"),
            (Owner: "durable_owner", Dispatcher: "durable_dispatcher", Runtime: "column_privilege_runtime", Expected: "Rejected unmanifested Durable role principal(s)", Setup: "GRANT UPDATE (work_name) ON appsurface_durable.work TO column_privilege_runtime;", Cleanup: "REVOKE UPDATE (work_name) ON appsurface_durable.work FROM column_privilege_runtime;"),
            (Owner: "durable_owner", Dispatcher: "sequence_privilege_dispatcher", Runtime: "durable_runtime", Expected: "Rejected unmanifested Durable role principal(s)", Setup: "GRANT UPDATE ON SEQUENCE appsurface_durable.scope_history_event_id_seq TO sequence_privilege_dispatcher;", Cleanup: "REVOKE UPDATE ON SEQUENCE appsurface_durable.scope_history_event_id_seq FROM sequence_privilege_dispatcher;"),
            (Owner: "durable_owner", Dispatcher: "grant_option_dispatcher", Runtime: "durable_runtime", Expected: "Rejected unmanifested Durable role principal(s)", Setup: "GRANT EXECUTE ON FUNCTION appsurface_durable.discover_work_dispatch(text[], text[], integer) TO grant_option_dispatcher WITH GRANT OPTION;", Cleanup: "REVOKE ALL ON FUNCTION appsurface_durable.discover_work_dispatch(text[], text[], integer) FROM grant_option_dispatcher;"),
            (Owner: "durable_owner", Dispatcher: "durable_dispatcher", Runtime: "schema_grant_option_runtime", Expected: "Rejected unmanifested Durable role principal(s)", Setup: "GRANT USAGE ON SCHEMA appsurface_durable TO schema_grant_option_runtime WITH GRANT OPTION;", Cleanup: "REVOKE ALL ON SCHEMA appsurface_durable FROM schema_grant_option_runtime;"),
            (Owner: "durable_owner", Dispatcher: "inherited_privilege_dispatcher", Runtime: "durable_runtime", Expected: "restricted, membership-free LOGIN leaves", Setup: (string?)null, Cleanup: (string?)null),
            (Owner: "durable_owner", Dispatcher: "durable_dispatcher", Runtime: "inherited_privilege_runtime", Expected: "restricted, membership-free LOGIN leaves", Setup: (string?)null, Cleanup: (string?)null),
            (Owner: "durable_owner", Dispatcher: "downstream_dispatcher", Runtime: "durable_runtime", Expected: "restricted, membership-free LOGIN leaves", Setup: (string?)null, Cleanup: (string?)null),
        };
        foreach (var item in rejected)
        {
            if (item.Setup is not null)
            {
                await ExecuteNonQueryAsync(dataSource, item.Setup);
            }

            var result = await RunRoleRecipeAsync(
                container,
                containerRecipePath,
                item.Owner,
                CreateRolePairsManifest((item.Dispatcher, item.Runtime, "full")));
            Assert.True(
                result.ExitCode != 0,
                $"Expected role recipe case ({item.Owner}, {item.Dispatcher}, {item.Runtime}) to fail. " +
                $"stdout: {result.Stdout} stderr: {result.Stderr}");
            var output = $"{result.Stdout}\n{result.Stderr}";
            Assert.True(
                output.Contains(item.Expected, StringComparison.Ordinal),
                $"Expected role recipe case ({item.Owner}, {item.Dispatcher}, {item.Runtime}) to contain '{item.Expected}'. Output: {output}");

            if (item.Cleanup is not null)
            {
                await ExecuteNonQueryAsync(dataSource, item.Cleanup);
            }
        }

        // The complete-manifest check correctly rejects all seeded hostile ACL principals before later catalog proofs.
        // Remove that fixture drift here so the following RLS, PUBLIC, and ownership cases reach their own validators.
        await ExecuteNonQueryAsync(
            dataSource,
            "REVOKE ALL PRIVILEGES ON ALL TABLES IN SCHEMA appsurface_durable FROM direct_privilege_dispatcher; " +
            "REVOKE ALL PRIVILEGES ON ALL SEQUENCES IN SCHEMA appsurface_durable FROM sequence_privilege_dispatcher; " +
            "REVOKE ALL PRIVILEGES ON ALL FUNCTIONS IN SCHEMA appsurface_durable FROM grant_option_dispatcher; " +
            "REVOKE ALL PRIVILEGES ON SCHEMA appsurface_durable FROM direct_privilege_runtime, schema_grant_option_runtime; " +
            "REVOKE durable_owner FROM owner_inheriting_runtime; " +
            "REVOKE member_dispatcher FROM member_runtime; " +
            "REVOKE dispatcher_privilege_parent FROM inherited_privilege_dispatcher; " +
            "REVOKE runtime_privilege_parent FROM inherited_privilege_runtime; " +
            "REVOKE downstream_dispatcher FROM downstream_login;");

        await ExecuteNonQueryAsync(
            dataSource,
            "ALTER TABLE appsurface_durable.work DISABLE ROW LEVEL SECURITY;");
        var disabledRls = await RunRoleRecipeAsync(
            container,
            containerRecipePath,
            "durable_owner",
            CreateRolePairsManifest(("durable_dispatcher", "durable_runtime", "full")));
        Assert.NotEqual(0, disabledRls.ExitCode);
        Assert.True(
            $"{disabledRls.Stdout}\n{disabledRls.Stderr}".Contains(
                "row-level security flags must exactly match",
                StringComparison.Ordinal),
            $"Expected the disabled-RLS diagnostic. stdout: {disabledRls.Stdout} stderr: {disabledRls.Stderr}");
        await ExecuteNonQueryAsync(
            dataSource,
            "ALTER TABLE appsurface_durable.work ENABLE ROW LEVEL SECURITY;");

        await ExecuteNonQueryAsync(
            dataSource,
            "CREATE POLICY work_permissive_bypass ON appsurface_durable.work USING (true) WITH CHECK (true);");
        var hostilePolicySnapshot = await ReadRoleRecipeCatalogSnapshotAsync(dataSource);
        var permissivePolicy = await RunRoleRecipeAsync(
            container,
            containerRecipePath,
            "durable_owner",
            CreateRolePairsManifest(("durable_dispatcher", "durable_runtime", "full")));
        Assert.NotEqual(0, permissivePolicy.ExitCode);
        Assert.Contains(
            "row-level security policies must exactly match",
            $"{permissivePolicy.Stdout}\n{permissivePolicy.Stderr}",
            StringComparison.Ordinal);
        Assert.Equal(hostilePolicySnapshot, await ReadRoleRecipeCatalogSnapshotAsync(dataSource));
        await ExecuteNonQueryAsync(
            dataSource,
            "DROP POLICY work_permissive_bypass ON appsurface_durable.work;");

        await ExecuteNonQueryAsync(
            dataSource,
            "GRANT CREATE ON SCHEMA appsurface_durable TO PUBLIC;");
        var publicPrivilege = await RunRoleRecipeAsync(
            container,
            containerRecipePath,
            "durable_owner",
            CreateRolePairsManifest(("durable_dispatcher", "durable_runtime", "full")));
        Assert.NotEqual(0, publicPrivilege.ExitCode);
        var publicPrivilegeOutput = $"{publicPrivilege.Stdout}\n{publicPrivilege.Stderr}";
        Assert.True(
            publicPrivilegeOutput.Contains("Unexpected PUBLIC privilege or grant option exists", StringComparison.Ordinal),
            $"Expected the PUBLIC privilege diagnostic. stdout: {publicPrivilege.Stdout} stderr: {publicPrivilege.Stderr}");
        await ExecuteNonQueryAsync(
            dataSource,
            "REVOKE CREATE ON SCHEMA appsurface_durable FROM PUBLIC;");

        await ExecuteNonQueryAsync(
            dataSource,
            "ALTER DATABASE appsurface_durable OWNER TO database_owner_runtime;");
        var databaseOwner = await RunRoleRecipeAsync(
            container,
            containerRecipePath,
            "durable_owner",
            CreateRolePairsManifest(("durable_dispatcher", "database_owner_runtime", "full")));
        Assert.NotEqual(0, databaseOwner.ExitCode);
        Assert.Contains(
            "Manifest roles must resolve to distinct restricted, membership-free LOGIN leaves",
            $"{databaseOwner.Stdout}\n{databaseOwner.Stderr}",
            StringComparison.Ordinal);
        await ExecuteNonQueryAsync(
            dataSource,
            $"ALTER DATABASE appsurface_durable OWNER TO {RoleRecipeUsername};");

        await using (var noRejectedGrant = dataSource.CreateCommand(
            """
            SELECT
                NOT has_table_privilege(
                    'durable_dispatcher',
                    'appsurface_durable.work',
                    'SELECT') AS dispatcher_cannot_read_work,
                NOT has_table_privilege(
                    'direct_privilege_dispatcher',
                    'appsurface_durable.flow_dispatch',
                    'SELECT') AS direct_dispatcher_cannot_read_flow_dispatch,
                (
                    SELECT owner_role.rolname = 'durable_owner'
                    FROM pg_catalog.pg_class AS object
                    JOIN pg_catalog.pg_namespace AS namespace ON namespace.oid = object.relnamespace
                    JOIN pg_catalog.pg_roles AS owner_role ON owner_role.oid = object.relowner
                    WHERE namespace.nspname = 'appsurface_durable'
                      AND object.relname = 'work'
                ) AS work_owned_by_owner;
            """))
        {
            await using var reader = await noRejectedGrant.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.True(reader.GetBoolean(0));
            Assert.True(reader.GetBoolean(1));
            Assert.True(reader.GetBoolean(2));
        }

        await ExecuteNonQueryAsync(
            dataSource,
            "ALTER TABLE appsurface_durable.runtime_heartbeat OWNER TO database_owner_runtime; " +
            "DROP POLICY runtime_heartbeat_migration_owner ON appsurface_durable.runtime_heartbeat; " +
            "CREATE POLICY runtime_heartbeat_migration_owner ON appsurface_durable.runtime_heartbeat " +
            "FOR ALL TO database_owner_runtime USING (true) WITH CHECK (true); " +
            "GRANT EXECUTE ON FUNCTION appsurface_durable.runtime_due_dispatch_health(integer) TO direct_privilege_runtime;");
        var unrelatedRuntimeGrant = await RunRoleRecipeAsync(
            container,
            containerRecipePath,
            "durable_owner",
            CreateRolePairsManifest(("durable_dispatcher", "durable_runtime", "full")));
        Assert.NotEqual(0, unrelatedRuntimeGrant.ExitCode);
        var unrelatedRuntimeGrantOutput = $"{unrelatedRuntimeGrant.Stdout}\n{unrelatedRuntimeGrant.Stderr}";
        Assert.Contains("Rejected unmanifested Durable role principal(s)", unrelatedRuntimeGrantOutput, StringComparison.Ordinal);
        Assert.Contains("Rejected unmanifested Durable role principal(s): direct_privilege_runtime", unrelatedRuntimeGrantOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("database_owner_runtime", unrelatedRuntimeGrantOutput, StringComparison.Ordinal);
        await ExecuteNonQueryAsync(
            dataSource,
            "REVOKE ALL ON FUNCTION appsurface_durable.runtime_due_dispatch_health(integer) FROM direct_privilege_runtime; " +
            "ALTER TABLE appsurface_durable.runtime_heartbeat OWNER TO durable_owner; " +
            "DROP POLICY runtime_heartbeat_migration_owner ON appsurface_durable.runtime_heartbeat; " +
            "CREATE POLICY runtime_heartbeat_migration_owner ON appsurface_durable.runtime_heartbeat " +
            "FOR ALL TO durable_owner USING (true) WITH CHECK (true);");

        await using var lockConnection = await dataSource.OpenConnectionAsync();
        await using var lockTransaction = await lockConnection.BeginTransactionAsync();
        await using (var holdRuntimeFence = new NpgsqlCommand(
            "SELECT pg_advisory_xact_lock_shared(@lock_id);",
            lockConnection,
            lockTransaction))
        {
            holdRuntimeFence.Parameters.AddWithValue("lock_id", MigrationAdvisoryLock);
            await holdRuntimeFence.ExecuteNonQueryAsync();
        }

        var catalogBeforeLockWait = await ReadRoleRecipeCatalogSnapshotAsync(dataSource);
        var acceptedTask = RunRoleRecipeAsync(
            container,
            containerRecipePath,
            "durable_owner",
            CreateRolePairsManifest(("durable_dispatcher", "durable_runtime", "full")));
        await WaitForRoleRecipeLockPollingBackendAsync(dataSource, RoleRecipeApplicationName);
        Assert.False(acceptedTask.IsCompleted);
        Assert.Equal(catalogBeforeLockWait, await ReadRoleRecipeCatalogSnapshotAsync(dataSource));
        await lockTransaction.CommitAsync();
        var accepted = await acceptedTask;
        Assert.True(
            accepted.ExitCode == 0,
            $"Role recipe failed with exit {accepted.ExitCode}. stdout: {accepted.Stdout} stderr: {accepted.Stderr}");
        await using (var workDiscoveryPolicy = dataSource.CreateCommand(
            """
            SELECT policy.polcmd = 'r'
                   AND pg_catalog.pg_get_expr(policy.polqual, policy.polrelid) = 'true'
                   AND policy.polroles = ARRAY['durable_owner'::pg_catalog.regrole::oid]
            FROM pg_catalog.pg_policy AS policy
            WHERE policy.polrelid = 'appsurface_durable.work'::pg_catalog.regclass
              AND policy.polname = 'work_contract_discovery_owner';
            """))
        {
            Assert.True((bool)(await workDiscoveryPolicy.ExecuteScalarAsync())!);
        }

        await using (var discoveryFunctionPrivileges = dataSource.CreateCommand(
            """
            SELECT NOT has_function_privilege(
                       'public',
                       'appsurface_durable.discover_work_dispatch(text[], text[], integer)',
                       'EXECUTE')
                   AND NOT has_function_privilege(
                       'unrelated_login',
                       'appsurface_durable.discover_work_dispatch(text[], text[], integer)',
                       'EXECUTE');
            """))
        {
            Assert.True((bool)(await discoveryFunctionPrivileges.ExecuteScalarAsync())!);
        }

        await using (var runtimeHealthFunction = dataSource.CreateCommand(
            """
            SELECT owner_role.rolname = 'durable_owner',
                   routine.prosecdef,
                   routine.provolatile = 's',
                   routine.proconfig = ARRAY['search_path=pg_catalog, appsurface_durable, pg_temp'],
                   has_function_privilege(
                       'durable_runtime',
                       'appsurface_durable.runtime_due_dispatch_health(integer)',
                       'EXECUTE'),
                   NOT has_function_privilege(
                       'durable_runtime',
                       'appsurface_durable.runtime_due_dispatch_health(integer)',
                       'EXECUTE WITH GRANT OPTION'),
                   NOT has_function_privilege(
                       'public',
                       'appsurface_durable.runtime_due_dispatch_health(integer)',
                       'EXECUTE'),
                   NOT has_function_privilege(
                       'durable_dispatcher',
                       'appsurface_durable.runtime_due_dispatch_health(integer)',
                       'EXECUTE'),
                   NOT has_function_privilege(
                       'durable_retention',
                       'appsurface_durable.runtime_due_dispatch_health(integer)',
                       'EXECUTE'),
                   NOT has_function_privilege(
                       'unrelated_login',
                       'appsurface_durable.runtime_due_dispatch_health(integer)',
                       'EXECUTE')
            FROM pg_catalog.pg_proc AS routine
            JOIN pg_catalog.pg_roles AS owner_role ON owner_role.oid = routine.proowner
            WHERE routine.oid =
                'appsurface_durable.runtime_due_dispatch_health(integer)'::pg_catalog.regprocedure;
            """))
        {
            await using var reader = await runtimeHealthFunction.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            for (var ordinal = 0; ordinal < reader.FieldCount; ordinal++)
            {
                Assert.True(reader.GetBoolean(ordinal));
            }

            Assert.False(await reader.ReadAsync());
        }

        await using (var runtimePruneFunction = dataSource.CreateCommand(
            """
            SELECT owner_role.rolname = 'durable_owner',
                   routine.prosecdef,
                   routine.proconfig = ARRAY['search_path=pg_catalog, appsurface_durable, pg_temp'],
                   has_function_privilege('durable_runtime', routine.oid, 'EXECUTE'),
                   NOT has_function_privilege('durable_runtime', routine.oid, 'EXECUTE WITH GRANT OPTION'),
                   NOT has_function_privilege('public', routine.oid, 'EXECUTE'),
                   NOT has_function_privilege('durable_dispatcher', routine.oid, 'EXECUTE'),
                   NOT has_function_privilege('durable_retention', routine.oid, 'EXECUTE'),
                   NOT has_table_privilege('durable_runtime', 'appsurface_durable.runtime_heartbeat', 'DELETE'),
                   NOT has_table_privilege('durable_runtime', 'appsurface_durable.runtime_heartbeat', 'TRUNCATE'),
                   EXISTS
                   (
                       SELECT 1
                       FROM pg_catalog.pg_policy AS policy
                       WHERE policy.polrelid = 'appsurface_durable.runtime_heartbeat'::pg_catalog.regclass
                         AND policy.polname = 'runtime_heartbeat_migration_owner'
                         AND policy.polcmd = '*'
                         AND policy.polpermissive
                         AND policy.polroles = ARRAY['durable_owner'::pg_catalog.regrole::oid]
                         AND pg_catalog.pg_get_expr(policy.polqual, policy.polrelid) = 'true'
                         AND pg_catalog.pg_get_expr(policy.polwithcheck, policy.polrelid) = 'true'
                   )
            FROM pg_catalog.pg_proc AS routine
            JOIN pg_catalog.pg_roles AS owner_role ON owner_role.oid = routine.proowner
            WHERE routine.oid = 'appsurface_durable.prune_runtime_heartbeats(interval, integer, text, uuid)'::pg_catalog.regprocedure;
            """))
        {
            await using var reader = await runtimePruneFunction.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            for (var ordinal = 0; ordinal < reader.FieldCount; ordinal++)
            {
                Assert.True(reader.GetBoolean(ordinal));
            }

            Assert.False(await reader.ReadAsync());
        }

        var retentionRuntimeConnectionString = new NpgsqlConnectionStringBuilder(container.GetConnectionString())
        {
            Username = "durable_runtime",
            Password = RuntimeRoleTestPassword,
        }.ConnectionString;
        await using (var retentionRuntimeDataSource = NpgsqlDataSource.Create(retentionRuntimeConnectionString))
        {
            await ExecuteNonQueryAsync(
                dataSource,
                """
                INSERT INTO appsurface_durable.runtime_heartbeat
                    (worker_id, worker_instance_id, runtime_epoch, hosted_surfaces, last_heartbeat_at)
                VALUES
                    ('role-prune-a', @instance, @epoch, 1, clock_timestamp() - interval '48 hours'),
                    ('role-prune-b', @instance, @epoch, 1, clock_timestamp() - interval '48 hours'),
                    ('role-prune-c', @instance, @epoch, 1, clock_timestamp() - interval '48 hours');
                """,
                ("instance", Guid.NewGuid()),
                ("epoch", Guid.NewGuid()));
            var boundedFirstCall = await ExecuteScalarAsync<int>(
                retentionRuntimeDataSource,
                "SELECT appsurface_durable.prune_runtime_heartbeats(interval '24 hours', 1, 'caller-selected-worker', @instance);",
                ("instance", Guid.NewGuid()));
            var boundedSecondCall = await ExecuteScalarAsync<int>(
                retentionRuntimeDataSource,
                "SELECT appsurface_durable.prune_runtime_heartbeats(interval '24 hours', 1, 'different-arbitrary-worker', @instance);",
                ("instance", Guid.NewGuid()));
            Assert.Equal(1, boundedFirstCall);
            Assert.Equal(1, boundedSecondCall);
            var remainingRoleRows = await ExecuteScalarAsync<long>(
                dataSource,
                "SELECT count(*) FROM appsurface_durable.runtime_heartbeat WHERE worker_id IN ('role-prune-a', 'role-prune-b', 'role-prune-c');");
            Assert.InRange(remainingRoleRows, 1, 3);

            await using var ownerConnection = await dataSource.OpenConnectionAsync();
            await using (var setOwner = new NpgsqlCommand("SET ROLE durable_owner;", ownerConnection))
            {
                await setOwner.ExecuteNonQueryAsync();
            }

            try
            {
                await using var visibleRows = new NpgsqlCommand(
                    "SELECT count(*) FROM appsurface_durable.runtime_heartbeat WHERE worker_id IN ('role-prune-a', 'role-prune-b', 'role-prune-c');",
                    ownerConnection);
                var ownerVisibleRows = (long)(await visibleRows.ExecuteScalarAsync())!;
                Assert.Equal(remainingRoleRows, ownerVisibleRows);
            }
            finally
            {
                await using var resetOwner = new NpgsqlCommand("RESET ROLE;", ownerConnection);
                await resetOwner.ExecuteNonQueryAsync();
            }
        }

        var unrelatedConnectionString = new NpgsqlConnectionStringBuilder(container.GetConnectionString())
        {
            Username = "unrelated_login",
            Password = UnrelatedRoleTestPassword,
        }.ConnectionString;
        await using var unrelatedDataSource = NpgsqlDataSource.Create(unrelatedConnectionString);
        var unrelatedInvocation = await Assert.ThrowsAsync<PostgresException>(async () =>
        {
            await using var command = unrelatedDataSource.CreateCommand(
                "SELECT * FROM appsurface_durable.discover_work_dispatch(ARRAY['tests.role'], ARRAY['v1'], 1);");
            await command.ExecuteNonQueryAsync();
        });
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, unrelatedInvocation.SqlState);
        var unrelatedRuntimeHealth = await Assert.ThrowsAsync<PostgresException>(async () =>
        {
            await using var command = unrelatedDataSource.CreateCommand(
                "SELECT * FROM appsurface_durable.runtime_due_dispatch_health(7);");
            await command.ExecuteNonQueryAsync();
        });
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, unrelatedRuntimeHealth.SqlState);
        await using (var tracePointerPrivileges = dataSource.CreateCommand(
            """
            SELECT has_column_privilege('durable_runtime', 'appsurface_durable.flow_command', 'trace_context_id', 'UPDATE')
                   AND has_column_privilege('durable_runtime', 'appsurface_durable.flow_history', 'trace_context_id', 'UPDATE');
            """))
        {
            Assert.True((bool)(await tracePointerPrivileges.ExecuteScalarAsync())!);
        }
        await using (var ownership = dataSource.CreateCommand(
            """
            SELECT count(*) = 0
            FROM pg_catalog.pg_class AS object
            JOIN pg_catalog.pg_namespace AS namespace ON namespace.oid = object.relnamespace
            JOIN pg_catalog.pg_roles AS owner_role ON owner_role.oid = object.relowner
            WHERE namespace.nspname = 'appsurface_durable'
              AND object.relkind IN ('r', 'p', 'S', 'v', 'm', 'f')
              AND owner_role.rolname <> 'durable_owner';
            """))
        {
            Assert.True((bool)(await ownership.ExecuteScalarAsync())!);
        }

        await ExecuteNonQueryAsync(
            dataSource,
            """
            CREATE FUNCTION appsurface_durable.runtime_due_dispatch_health(p_surfaces text)
            RETURNS bigint
            LANGUAGE sql
            AS $$ SELECT 0::bigint $$;
            ALTER FUNCTION appsurface_durable.runtime_due_dispatch_health(text) OWNER TO durable_owner;
            GRANT EXECUTE ON FUNCTION appsurface_durable.runtime_due_dispatch_health(text) TO durable_runtime;
            """);
        var overloadedFunction = await RunRoleRecipeAsync(
            container,
            containerRecipePath,
            "durable_owner",
            CreateRolePairsManifest(("durable_dispatcher", "durable_runtime", "full")));
        Assert.NotEqual(0, overloadedFunction.ExitCode);
        Assert.Contains(
            "effective durable-function privilege outside the package allowlist",
            $"{overloadedFunction.Stdout}\n{overloadedFunction.Stderr}",
            StringComparison.Ordinal);
        await ExecuteNonQueryAsync(
            dataSource,
            "REVOKE ALL ON FUNCTION appsurface_durable.runtime_due_dispatch_health(text) FROM PUBLIC; DROP FUNCTION appsurface_durable.runtime_due_dispatch_health(text);");

        await using (var effectivePrivileges = dataSource.CreateCommand(
            """
            WITH service_role(role_name) AS
            (
                VALUES ('durable_dispatcher'), ('durable_runtime')
            ),
            durable_relation AS
            (
                SELECT object.oid, object.relname
                FROM pg_catalog.pg_class AS object
                JOIN pg_catalog.pg_namespace AS namespace ON namespace.oid = object.relnamespace
                WHERE namespace.nspname = 'appsurface_durable'
                  AND object.relkind IN ('r', 'p', 'v', 'm', 'f')
            ),
            relation_privilege(privilege_name) AS
            (
                VALUES
                    ('SELECT'), ('INSERT'), ('UPDATE'), ('DELETE'), ('TRUNCATE'), ('REFERENCES'), ('TRIGGER'),
                    ('SELECT WITH GRANT OPTION'), ('INSERT WITH GRANT OPTION'), ('UPDATE WITH GRANT OPTION'),
                    ('DELETE WITH GRANT OPTION'), ('TRUNCATE WITH GRANT OPTION'), ('REFERENCES WITH GRANT OPTION'),
                    ('TRIGGER WITH GRANT OPTION')
            ),
            durable_column AS
            (
                SELECT object.oid, object.relname, attribute.attnum, attribute.attname
                FROM durable_relation AS relation
                JOIN pg_catalog.pg_class AS object ON object.oid = relation.oid
                JOIN pg_catalog.pg_attribute AS attribute ON attribute.attrelid = object.oid
                WHERE attribute.attnum > 0
                  AND NOT attribute.attisdropped
            ),
            column_privilege(privilege_name) AS
            (
                VALUES
                    ('SELECT'), ('INSERT'), ('UPDATE'), ('REFERENCES'),
                    ('SELECT WITH GRANT OPTION'), ('INSERT WITH GRANT OPTION'),
                    ('UPDATE WITH GRANT OPTION'), ('REFERENCES WITH GRANT OPTION')
            ),
            durable_sequence AS
            (
                SELECT object.oid
                FROM pg_catalog.pg_class AS object
                JOIN pg_catalog.pg_namespace AS namespace ON namespace.oid = object.relnamespace
                WHERE namespace.nspname = 'appsurface_durable'
                  AND object.relkind = 'S'
            ),
            sequence_privilege(privilege_name) AS
            (
                VALUES
                    ('USAGE'), ('SELECT'), ('UPDATE'),
                    ('USAGE WITH GRANT OPTION'), ('SELECT WITH GRANT OPTION'), ('UPDATE WITH GRANT OPTION')
            )
            SELECT
                has_schema_privilege('durable_dispatcher', 'appsurface_durable', 'USAGE')
                AND NOT has_schema_privilege('durable_dispatcher', 'appsurface_durable', 'CREATE')
                AND NOT has_schema_privilege(
                    'durable_dispatcher',
                    'appsurface_durable',
                    'USAGE WITH GRANT OPTION')
                AND has_schema_privilege('durable_runtime', 'appsurface_durable', 'USAGE')
                AND NOT has_schema_privilege('durable_runtime', 'appsurface_durable', 'CREATE')
                AND NOT has_schema_privilege(
                    'durable_runtime',
                    'appsurface_durable',
                    'USAGE WITH GRANT OPTION')
                AND NOT EXISTS
                (
                    SELECT 1
                    FROM service_role AS service
                    CROSS JOIN durable_relation AS relation
                    CROSS JOIN relation_privilege AS privilege
                    WHERE has_table_privilege(
                        service.role_name,
                        relation.oid,
                        privilege.privilege_name)
                      <>
                        (
                            service.role_name = 'durable_dispatcher'
                            AND relation.relname = 'flow_dispatch'
                            AND privilege.privilege_name = 'SELECT'
                            OR service.role_name = 'durable_runtime'
                            AND
                            (
                                privilege.privilege_name = 'SELECT'
                                AND relation.relname IN
                                (
                                    'store_metadata', 'schema_migration', 'runtime_heartbeat', 'scope', 'work', 'dispatch',
                                    'work_operator_command', 'effect_permit', 'scope_history', 'work_history',
                                    'flow_repair_command', 'flow_repair_collision',
                                    'flow_instance', 'flow_command', 'flow_history', 'flow_wait', 'flow_timer',
                                    'flow_dispatch', 'schedule_definition', 'schedule_generation', 'schedule_command',
                                    'schedule_occurrence', 'schedule_dispatch', 'schedule_history', 'flow_trace_context'
                                )
                                OR privilege.privilege_name = 'INSERT'
                                AND relation.relname IN
                                (
                                    'runtime_heartbeat', 'scope', 'work', 'dispatch', 'work_operator_command', 'effect_permit',
                                    'flow_repair_command', 'flow_repair_collision',
                                    'scope_history', 'work_history', 'flow_instance', 'flow_command',
                                    'flow_history', 'flow_wait', 'flow_timer', 'flow_dispatch', 'schedule_definition',
                                    'schedule_generation', 'schedule_command', 'schedule_occurrence', 'schedule_dispatch',
                                    'schedule_history', 'flow_trace_context'
                                )
                            )
                        )
                )
                AND NOT EXISTS
                (
                    SELECT 1
                    FROM service_role AS service
                    CROSS JOIN durable_column AS column_value
                    CROSS JOIN column_privilege AS privilege
                    WHERE has_column_privilege(
                        service.role_name,
                        column_value.oid,
                        column_value.attnum,
                        privilege.privilege_name)
                      <>
                        (
                            service.role_name = 'durable_dispatcher'
                            AND column_value.relname = 'flow_dispatch'
                            AND privilege.privilege_name = 'SELECT'
                            OR service.role_name = 'durable_runtime'
                            AND
                            (
                                privilege.privilege_name = 'SELECT'
                                AND column_value.relname IN
                                (
                                    'store_metadata', 'schema_migration', 'runtime_heartbeat', 'scope', 'work', 'dispatch',
                                    'work_operator_command', 'effect_permit', 'scope_history', 'work_history',
                                    'flow_repair_command', 'flow_repair_collision',
                                    'flow_instance', 'flow_command', 'flow_history', 'flow_wait', 'flow_timer',
                                    'flow_dispatch', 'schedule_definition', 'schedule_generation', 'schedule_command',
                                    'schedule_occurrence', 'schedule_dispatch', 'schedule_history', 'flow_trace_context'
                                )
                                OR privilege.privilege_name = 'INSERT'
                                AND column_value.relname IN
                                (
                                    'runtime_heartbeat', 'scope', 'work', 'dispatch', 'work_operator_command', 'effect_permit',
                                    'flow_repair_command', 'flow_repair_collision',
                                    'scope_history', 'work_history', 'flow_instance', 'flow_command',
                                    'flow_history', 'flow_wait', 'flow_timer', 'flow_dispatch', 'schedule_definition',
                                    'schedule_generation', 'schedule_command', 'schedule_occurrence', 'schedule_dispatch',
                                    'schedule_history', 'flow_trace_context'
                                )
                                OR privilege.privilege_name = 'UPDATE'
                                AND
                                (
                                    column_value.relname = 'scope'
                                    AND column_value.attname IN ('generation', 'state', 'updated_at')
                                    OR column_value.relname = 'runtime_heartbeat'
                                    AND column_value.attname IN
                                    (
                                        'worker_instance_id', 'runtime_epoch', 'hosted_surfaces', 'started_at',
                                        'last_heartbeat_at', 'last_successful_sweep_at', 'draining',
                                        'pass_active', 'pass_started_at', 'last_discovered', 'last_claimed',
                                        'last_processed', 'last_deferred', 'last_failed', 'last_pass_elapsed_ms', 'updated_at'
                                    )
                                    OR column_value.relname = 'work'
                                    AND column_value.attname IN
                                    (
                                        'state', 'due_at', 'updated_at', 'terminal_at', 'cancellation_requested_at',
                                        'attempt_number', 'lease_generation', 'lease_owner', 'lease_started_at',
                                        'lease_expires_at', 'runtime_epoch', 'revision', 'result_contract_id',
                                        'result_schema_version', 'result_codec_id', 'result_classification',
                                        'result_retention_policy_id', 'result_payload', 'result_sha256', 'terminal_code',
                                        'trace_context_id', 'execution_admission_closed_at', 'execution_admission_closed_reason', 'execution_deadline_reached_at'
                                    )
                                    OR column_value.relname = 'dispatch'
                                    AND column_value.attname IN ('due_at', 'state', 'expected_revision', 'updated_at', 'execution_discovery_at')
                                    OR column_value.relname = 'work_operator_command'
                                    AND column_value.attname IN
                                        ('status', 'resulting_state', 'resulting_revision', 'resolution_kind', 'completed_at')
                                    OR column_value.relname = 'effect_permit'
                                    AND column_value.attname IN ('status', 'observed_at', 'details', 'runtime_epoch', 'invocation_admitted_at')
                                    OR column_value.relname = 'flow_instance'
                                    AND column_value.attname IN
                                    (
                                        'state', 'current_node_id', 'context_contract_id', 'context_schema_version',
                                        'context_codec_id', 'context_payload', 'context_sha256', 'context_classification',
                                        'context_retention', 'resume_event_name', 'resume_event_is_timeout',
                                        'resume_event_contract_id', 'resume_event_schema_version', 'resume_event_codec_id',
                                        'resume_event_payload', 'resume_event_sha256', 'resume_event_classification',
                                        'resume_event_retention', 'activity_callsite_id', 'activity_result_contract_id',
                                        'activity_result_schema_version', 'activity_result_codec_id', 'activity_result_payload',
                                        'activity_result_sha256', 'activity_result_classification',
                                        'activity_result_retention', 'lease_generation', 'lease_owner',
                                        'lease_started_at', 'lease_expires_at', 'updated_at',
                                        'cancellation_requested_at', 'terminal_at', 'terminal_code',
                                        'suspension_descriptor', 'suspension_descriptor_schema',
                                        'suspension_descriptor_sha256', 'suspended_from_state', 'revision',
                                        'scope_generation', 'runtime_epoch', 'trace_context_id'
                                    )
                                    OR column_value.relname IN ('flow_command', 'flow_history')
                                    AND column_value.attname = 'trace_context_id'
                                    OR column_value.relname = 'flow_wait'
                                    AND column_value.attname IN
                                        ('state', 'resolved_revision', 'resolved_at', 'suspension_descriptor', 'updated_at',
                                         'trace_context_id')
                                    OR column_value.relname = 'flow_timer'
                                    AND column_value.attname IN ('state', 'resolved_at', 'updated_at', 'trace_context_id')
                                    OR column_value.relname = 'flow_dispatch'
                                    AND column_value.attname IN ('due_at', 'state', 'expected_revision', 'updated_at')
                                    OR column_value.relname = 'schedule_definition'
                                    AND column_value.attname IN
                                    (
                                        'display_name', 'state', 'active_generation', 'revision', 'accepted_at_utc',
                                        'cursor_utc', 'next_due_utc', 'scope_generation', 'runtime_epoch',
                                        'suspension_code', 'updated_at'
                                    )
                                    OR column_value.relname = 'schedule_occurrence'
                                    AND column_value.attname IN
                                    (
                                        'last_nominal_utc', 'state', 'target_kind', 'target_id', 'target_command_id',
                                        'target_idempotency_key', 'claimed_by', 'lease_expires_at', 'updated_at'
                                    )
                                    OR column_value.relname = 'schedule_dispatch'
                                    AND column_value.attname IN
                                    (
                                        'dispatch_revision', 'due_at', 'state', 'lease_owner', 'lease_generation',
                                        'lease_expires_at', 'updated_at'
                                    )
                                )
                            )
                        )
                )
                AND NOT EXISTS
                (
                    SELECT 1
                    FROM service_role AS service
                    CROSS JOIN durable_sequence AS sequence_value
                    CROSS JOIN sequence_privilege AS privilege
                    WHERE has_sequence_privilege(
                        service.role_name,
                        sequence_value.oid,
                        privilege.privilege_name)
                      <>
                        (
                            service.role_name = 'durable_runtime'
                            AND privilege.privilege_name IN ('USAGE', 'SELECT')
                        )
                );
            """))
        {
            Assert.True((bool)(await effectivePrivileges.ExecuteScalarAsync())!);
        }

        var reapplied = await RunRoleRecipeAsync(
            container,
            containerRecipePath,
            "durable_owner",
            CreateRolePairsManifest(("durable_dispatcher", "durable_runtime", "full")));
        Assert.True(
            reapplied.ExitCode == 0,
            $"Role recipe reapply failed with exit {reapplied.ExitCode}. stdout: {reapplied.Stdout} stderr: {reapplied.Stderr}");

        await using (var flowDispatchPolicies = dataSource.CreateCommand(
            """
            SELECT policyname, roles, qual
            FROM pg_policies
            WHERE schemaname = 'appsurface_durable'
              AND tablename = 'flow_dispatch'
              AND policyname IN ('flow_dispatch_global_discovery', 'flow_dispatch_runtime_scope_select')
            ORDER BY policyname;
            """))
        {
            await using var reader = await flowDispatchPolicies.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal("flow_dispatch_global_discovery", reader.GetString(0));
            Assert.Equal(["durable_dispatcher", "durable_owner"], reader.GetFieldValue<string[]>(1));
            Assert.Equal("true", reader.GetString(2));
            Assert.True(await reader.ReadAsync());
            Assert.Equal("flow_dispatch_runtime_scope_select", reader.GetString(0));
            Assert.Equal(["durable_runtime"], reader.GetFieldValue<string[]>(1));
            Assert.Contains("appsurface_durable.scope_id", reader.GetString(2), StringComparison.Ordinal);
            Assert.False(await reader.ReadAsync());
        }

        await using (var traceSecurity = dataSource.CreateCommand(
            """
            SELECT relation.relrowsecurity AND relation.relforcerowsecurity
            FROM pg_class AS relation
            JOIN pg_namespace AS schema ON schema.oid = relation.relnamespace
            WHERE schema.nspname = 'appsurface_durable' AND relation.relname = 'flow_trace_context';
            """))
        {
            Assert.True((bool)(await traceSecurity.ExecuteScalarAsync())!);
        }

        await using (var seedFlowDispatch = dataSource.CreateCommand(
            """
            INSERT INTO appsurface_durable.scope (scope_id)
            VALUES ('flow-rls-scope-a'), ('flow-rls-scope-b');

            INSERT INTO appsurface_durable.work
            (
                scope_id, work_id, activity_id, command_id, idempotency_key, work_name, work_version,
                contract_id, payload_schema_version, codec_id, payload, payload_sha256, payload_classification,
                payload_retention, request_fingerprint_schema, request_fingerprint_sha256, state, provider_safety,
                due_at, scope_generation, runtime_epoch, maximum_attempts, maximum_elapsed, backoff_algorithm,
                initial_retry_delay, maximum_retry_delay, lease_duration, lease_renewal_cadence, maximum_lease_lifetime
            )
            VALUES
            (
                'flow-rls-scope-a', 'role-runtime-health-work', 'role-runtime-health-activity',
                'role-runtime-health-command', 'role-runtime-health-key', 'tests.runtime-health', 'v1',
                'tests.runtime-health-payload', 'v1', 'tests', decode('00', 'hex'), decode(repeat('00', 32), 'hex'),
                'approved_application', 'default', 'sha256', repeat('0', 64), 'pending', 'idempotent',
                clock_timestamp(), 1, @runtime_epoch, 2, interval '1 minute', 'exponential-v1',
                interval '1 second', interval '1 second', interval '10 seconds', interval '5 seconds', interval '1 minute'
            );

            INSERT INTO appsurface_durable.dispatch
                (dispatch_id, scope_id, aggregate_kind, aggregate_id, due_at, state, expected_revision)
            VALUES
                (@work_dispatch, 'flow-rls-scope-a', 'work', 'role-runtime-health-work', clock_timestamp(), 'available', 1);

            INSERT INTO appsurface_durable.flow_instance
            (
                scope_id, flow_instance_id, flow_id, flow_version, manifest_id, authoring_model,
                definition_fingerprint_schema, definition_fingerprint_sha256, current_node_id,
                state, scope_generation, runtime_epoch
            )
            VALUES
            (
                'flow-rls-scope-a', 'flow-rls-instance-a', 'tests.flow', 'v1', 'tests.manifest', 'tests',
                'sha256', repeat('0', 64), 'start', 'ready', 1, @runtime_epoch
            ),
            (
                'flow-rls-scope-b', 'flow-rls-instance-b', 'tests.flow', 'v1', 'tests.manifest', 'tests',
                'sha256', repeat('0', 64), 'start', 'ready', 1, @runtime_epoch
            );

            INSERT INTO appsurface_durable.flow_dispatch
            (
                dispatch_id, scope_id, kind, flow_instance_id, due_at, state, expected_revision
            )
            VALUES
                (@dispatch_a, 'flow-rls-scope-a', 'flow', 'flow-rls-instance-a', clock_timestamp(), 'available', 1),
                (@dispatch_b, 'flow-rls-scope-b', 'flow', 'flow-rls-instance-b', clock_timestamp(), 'available', 1);

            INSERT INTO appsurface_durable.flow_repair_command
            (
                scope_id, command_id, flow_instance_id, action, request_schema, request_sha256,
                expected_flow_revision, suspension_descriptor_sha256, child_work_id,
                expected_child_work_revision, child_work_history_event_id, expected_child_result_sha256,
                actor_id, reason_code, outcome, problem_code
            )
            VALUES
            (
                'flow-rls-scope-a', 'flow-rls-repair-a', 'flow-rls-instance-a', 'assert_child_effect_completed',
                'tests.flow-repair.v1', repeat('0', 64), 1, repeat('0', 64), 'flow-rls-child-a', 1, 1,
                repeat('0', 64), 'operator', 'test', 'refused', 'ASDUR218'
            ),
            (
                'flow-rls-scope-b', 'flow-rls-repair-b', 'flow-rls-instance-b', 'assert_child_effect_completed',
                'tests.flow-repair.v1', repeat('1', 64), 1, repeat('1', 64), 'flow-rls-child-b', 1, 1,
                repeat('1', 64), 'operator', 'test', 'refused', 'ASDUR218'
            );

            INSERT INTO appsurface_durable.flow_repair_collision
                (scope_id, command_id, conflicting_request_schema, conflicting_request_sha256)
            VALUES
                ('flow-rls-scope-a', 'flow-rls-repair-a', 'tests.flow-repair.v1', repeat('2', 64)),
                ('flow-rls-scope-b', 'flow-rls-repair-b', 'tests.flow-repair.v1', repeat('3', 64));

            INSERT INTO appsurface_durable.flow_trace_context
                (trace_context_id, scope_id, flow_instance_id, contract_version, traceparent,
                 correlation_token, cause_kind)
            VALUES
            (@trace_a, 'flow-rls-scope-a', 'flow-rls-instance-a', 1,
             '00-0123456789abcdef0123456789abcdef-0123456789abcdef-01', @token_a, 'command_accepted'),
            (@trace_b, 'flow-rls-scope-b', 'flow-rls-instance-b', 1,
             '00-fedcba9876543210fedcba9876543210-fedcba9876543210-00', @token_b, 'command_accepted');

            INSERT INTO appsurface_durable.schedule_definition
            (
                scope_id, schedule_id, state, active_generation, revision, accepted_at_utc, cursor_utc,
                next_due_utc, scope_generation, runtime_epoch
            )
            VALUES
            (
                'flow-rls-scope-a', 'role-claim-schedule', 'active', 1, 1,
                clock_timestamp(), clock_timestamp() - interval '1 second', clock_timestamp(), 1, @runtime_epoch
            );

            INSERT INTO appsurface_durable.schedule_generation
            (
                scope_id, schedule_id, generation, accepted_at_utc, schedule_kind, at_utc,
                overlap_kind, overlap_limit, misfire_kind, misfire_limit,
                target_kind, target_name, target_version, target_contract_id, target_schema_version,
                target_classification, target_retention, target_payload, target_sha256, target_provider_safety
            )
            VALUES
            (
                'flow-rls-scope-a', 'role-claim-schedule', 1, clock_timestamp(), 'at', clock_timestamp(),
                'queue_one', 1, 'run_once', 0,
                'work', 'tests.role-claim', 'v1', 'tests.role-claim-payload', 'v1',
                'approved_application', 'default', decode('00', 'hex'), repeat('0', 64), 'idempotent'
            );

            INSERT INTO appsurface_durable.schedule_dispatch
                (scope_id, schedule_id, dispatch_revision, due_at, state)
            VALUES
                ('flow-rls-scope-a', 'role-claim-schedule', 1, clock_timestamp(), 'available');
            """))
        {
            seedFlowDispatch.Parameters.AddWithValue("runtime_epoch", Guid.NewGuid());
            seedFlowDispatch.Parameters.AddWithValue("work_dispatch", Guid.NewGuid());
            seedFlowDispatch.Parameters.AddWithValue("dispatch_a", Guid.NewGuid());
            seedFlowDispatch.Parameters.AddWithValue("dispatch_b", Guid.NewGuid());
            seedFlowDispatch.Parameters.AddWithValue("trace_a", Guid.NewGuid());
            seedFlowDispatch.Parameters.AddWithValue("trace_b", Guid.NewGuid());
            seedFlowDispatch.Parameters.AddWithValue("token_a", Guid.NewGuid());
            seedFlowDispatch.Parameters.AddWithValue("token_b", Guid.NewGuid());
            Assert.Equal(17, await seedFlowDispatch.ExecuteNonQueryAsync());
        }

        var invalidRejectedRepair = await Assert.ThrowsAsync<PostgresException>(async () =>
        {
            await using var insert = dataSource.CreateCommand(
                """
                INSERT INTO appsurface_durable.flow_repair_command
                    (scope_id, command_id, flow_instance_id, action, request_schema, request_sha256,
                     expected_flow_revision, suspension_descriptor_sha256, child_work_id,
                     expected_child_work_revision, child_work_history_event_id, expected_child_result_sha256,
                     actor_id, reason_code, outcome, problem_code, resulting_state, resulting_revision)
                VALUES
                    ('flow-rls-scope-a', 'flow-rls-invalid-refusal', 'flow-rls-instance-a',
                     'assert_child_effect_completed', 'tests.flow-repair.v1', repeat('4', 64), 1,
                     repeat('4', 64), 'flow-rls-child-a', 1, 1, repeat('4', 64), 'operator', 'test',
                     'refused', 'ASDUR218', 'ready', 2);
                """);
            await insert.ExecuteNonQueryAsync();
        });
        Assert.Equal(PostgresErrorCodes.CheckViolation, invalidRejectedRepair.SqlState);
        Assert.Equal("ck_flow_repair_command_outcome_receipt", invalidRejectedRepair.ConstraintName);

        var dispatcherConnectionString = new NpgsqlConnectionStringBuilder(container.GetConnectionString())
        {
            Username = "durable_dispatcher",
            Password = DispatcherRoleTestPassword,
        }.ConnectionString;
        await using var dispatcherDataSource = NpgsqlDataSource.Create(dispatcherConnectionString);
        await using var dispatcherConnection = await dispatcherDataSource.OpenConnectionAsync();
        await using (var dispatcherRead = dispatcherConnection.CreateCommand())
        {
            dispatcherRead.CommandText = "SELECT count(*) FROM appsurface_durable.flow_dispatch;";
            Assert.Equal(2L, (long)(await dispatcherRead.ExecuteScalarAsync())!);
        }
        await using (var dispatcherTracePrivilege = dispatcherConnection.CreateCommand())
        {
            dispatcherTracePrivilege.CommandText =
                "SELECT NOT has_table_privilege(current_user, 'appsurface_durable.flow_trace_context', 'SELECT');";
            Assert.True((bool)(await dispatcherTracePrivilege.ExecuteScalarAsync())!);
        }
        var rawWorkDiscovery = await Assert.ThrowsAsync<PostgresException>(async () =>
        {
            await using var read = dispatcherConnection.CreateCommand();
            read.CommandText = "SELECT count(*) FROM appsurface_durable.dispatch;";
            await read.ExecuteNonQueryAsync();
        });
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, rawWorkDiscovery.SqlState);
        await using (var discover = dispatcherConnection.CreateCommand())
        {
            discover.CommandText =
                "SELECT scope_id, aggregate_id FROM appsurface_durable.discover_work_dispatch(ARRAY['tests.runtime-health'], ARRAY['v1'], 1);";
            await using var reader = await discover.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal("flow-rls-scope-a", reader.GetString(0));
            Assert.Equal("role-runtime-health-work", reader.GetString(1));
            Assert.False(await reader.ReadAsync());
        }

        var dueAtDisclosure = await Assert.ThrowsAsync<PostgresException>(async () =>
        {
            await using var read = dispatcherConnection.CreateCommand();
            read.CommandText = "SELECT due_at FROM appsurface_durable.schedule_dispatch;";
            await read.ExecuteNonQueryAsync();
        });
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, dueAtDisclosure.SqlState);
        var dispatcherRuntimeHealth = await Assert.ThrowsAsync<PostgresException>(async () =>
        {
            await using var read = dispatcherConnection.CreateCommand();
            read.CommandText = "SELECT * FROM appsurface_durable.runtime_due_dispatch_health(7);";
            await read.ExecuteNonQueryAsync();
        });
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, dispatcherRuntimeHealth.SqlState);
        var invalidOwner = await Assert.ThrowsAsync<PostgresException>(async () =>
        {
            await using var claim = dispatcherConnection.CreateCommand();
            claim.CommandText =
                "SELECT * FROM appsurface_durable.claim_schedule_dispatch(' ', interval '1 second');";
            await claim.ExecuteNonQueryAsync();
        });
        Assert.Equal(PostgresErrorCodes.InvalidParameterValue, invalidOwner.SqlState);
        var invalidDuration = await Assert.ThrowsAsync<PostgresException>(async () =>
        {
            await using var claim = dispatcherConnection.CreateCommand();
            claim.CommandText =
                "SELECT * FROM appsurface_durable.claim_schedule_dispatch('role-test-dispatcher', interval '0 seconds');";
            await claim.ExecuteNonQueryAsync();
        });
        Assert.Equal(PostgresErrorCodes.InvalidParameterValue, invalidDuration.SqlState);
        var excessiveDuration = await Assert.ThrowsAsync<PostgresException>(async () =>
        {
            await using var claim = dispatcherConnection.CreateCommand();
            claim.CommandText =
                "SELECT * FROM appsurface_durable.claim_schedule_dispatch('role-test-dispatcher', interval '10 minutes 1 second');";
            await claim.ExecuteNonQueryAsync();
        });
        Assert.Equal(PostgresErrorCodes.InvalidParameterValue, excessiveDuration.SqlState);
        await using (var claim = dispatcherConnection.CreateCommand())
        {
            claim.CommandText =
                "SELECT scope_id, schedule_id, dispatch_revision FROM appsurface_durable.claim_schedule_dispatch('role-test-dispatcher', interval '10 minutes');";
            await using var reader = await claim.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal("flow-rls-scope-a", reader.GetString(0));
            Assert.Equal("role-claim-schedule", reader.GetString(1));
            Assert.Equal(1L, reader.GetInt64(2));
            Assert.False(await reader.ReadAsync());
        }

        var runtimeConnectionString = new NpgsqlConnectionStringBuilder(container.GetConnectionString())
        {
            Username = "durable_runtime",
            Password = RuntimeRoleTestPassword,
        }.ConnectionString;
        await using var runtimeDataSource = NpgsqlDataSource.Create(runtimeConnectionString);
        await using var runtimeConnection = await runtimeDataSource.OpenConnectionAsync();
        var runtimeClaim = await Assert.ThrowsAsync<PostgresException>(async () =>
        {
            await using var claim = runtimeConnection.CreateCommand();
            claim.CommandText =
                "SELECT * FROM appsurface_durable.claim_schedule_dispatch('role-test-runtime', interval '1 second');";
            await claim.ExecuteNonQueryAsync();
        });
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, runtimeClaim.SqlState);
        var runtimeDiscovery = await Assert.ThrowsAsync<PostgresException>(async () =>
        {
            await using var discover = runtimeConnection.CreateCommand();
            discover.CommandText =
                "SELECT * FROM appsurface_durable.discover_work_dispatch(ARRAY['tests.runtime-health'], ARRAY['v1'], 1);";
            await discover.ExecuteNonQueryAsync();
        });
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, runtimeDiscovery.SqlState);
        await using (var allowedRead = runtimeConnection.CreateCommand())
        {
            allowedRead.CommandText =
                "SELECT current_user = 'durable_runtime' AND EXISTS (SELECT 1 FROM appsurface_durable.store_metadata);";
            Assert.True((bool)(await allowedRead.ExecuteScalarAsync())!);
        }

        foreach (var (surfaces, expectedDueCount) in new[]
                 {
                     (1, 1L), (2, 2L), (3, 3L), (4, 0L), (5, 1L), (6, 2L), (7, 3L),
                 })
        {
            await AssertDueDispatchHealthAsync(runtimeConnection, surfaces, expectedDueCount);
        }

        await ExecuteNonQueryAsync(
            dataSource,
            """
            UPDATE appsurface_durable.schedule_dispatch
            SET lease_expires_at = statement_timestamp() - interval '1 second'
            WHERE scope_id = 'flow-rls-scope-a'
              AND schedule_id = 'role-claim-schedule'
              AND state = 'leased';
            """);
        foreach (var (surfaces, expectedDueCount) in new[]
                 {
                     (1, 1L), (2, 2L), (3, 3L), (4, 1L), (5, 2L), (6, 3L), (7, 4L),
                 })
        {
            await AssertDueDispatchHealthAsync(runtimeConnection, surfaces, expectedDueCount);
        }

        await using (var hostileObjects = runtimeConnection.CreateCommand())
        {
            hostileObjects.CommandText =
                """
                CREATE TEMP TABLE dispatch
                    (aggregate_kind text, state text, due_at timestamp with time zone);
                CREATE TEMP TABLE flow_dispatch
                    (state text, due_at timestamp with time zone);
                CREATE TEMP TABLE schedule_dispatch
                    (state text, due_at timestamp with time zone, lease_expires_at timestamp with time zone);
                INSERT INTO dispatch VALUES ('work', 'available', '-infinity');
                INSERT INTO flow_dispatch VALUES ('available', '-infinity');
                INSERT INTO schedule_dispatch VALUES ('available', '-infinity', NULL);
                SET search_path = pg_temp, public;
                """;
            await hostileObjects.ExecuteNonQueryAsync();
        }

        await AssertDueDispatchHealthAsync(runtimeConnection, 7, 4);
        foreach (var invalidSurfaces in new[] { -1, 0, 8 })
        {
            var invalidMask = await Assert.ThrowsAsync<PostgresException>(async () =>
            {
                await using var dueHealth = runtimeConnection.CreateCommand();
                dueHealth.CommandText = "SELECT * FROM appsurface_durable.runtime_due_dispatch_health(@surfaces);";
                dueHealth.Parameters.AddWithValue("surfaces", invalidSurfaces);
                await dueHealth.ExecuteNonQueryAsync();
            });
            Assert.Equal(PostgresErrorCodes.InvalidParameterValue, invalidMask.SqlState);
        }
        var nullMask = await Assert.ThrowsAsync<PostgresException>(async () =>
        {
            await using var dueHealth = runtimeConnection.CreateCommand();
            dueHealth.CommandText =
                "SELECT * FROM appsurface_durable.runtime_due_dispatch_health(NULL);";
            await dueHealth.ExecuteNonQueryAsync();
        });
        Assert.Equal(PostgresErrorCodes.InvalidParameterValue, nullMask.SqlState);

        await using (var unscopedRead = runtimeConnection.CreateCommand())
        {
            unscopedRead.CommandText = "SELECT count(*) FROM appsurface_durable.flow_dispatch;";
            Assert.Equal(0L, (long)(await unscopedRead.ExecuteScalarAsync())!);
        }
        await using (var unscopedTraceRead = runtimeConnection.CreateCommand())
        {
            unscopedTraceRead.CommandText = "SELECT count(*) FROM appsurface_durable.flow_trace_context;";
            Assert.Equal(0L, (long)(await unscopedTraceRead.ExecuteScalarAsync())!);
        }
        await using (var unscopedRepairRead = runtimeConnection.CreateCommand())
        {
            unscopedRepairRead.CommandText = "SELECT count(*) FROM appsurface_durable.flow_repair_command;";
            Assert.Equal(0L, (long)(await unscopedRepairRead.ExecuteScalarAsync())!);
        }

        await ExecuteNonQueryAsync(
            dataSource,
            """
            INSERT INTO appsurface_durable.scope (scope_id) VALUES ('retention-role-scope-a'), ('retention-role-scope-b');
            INSERT INTO appsurface_durable.flow_instance
                (scope_id, flow_instance_id, flow_id, flow_version, manifest_id, authoring_model,
                 definition_fingerprint_schema, definition_fingerprint_sha256, current_node_id, state,
                 terminal_at, terminal_code, scope_generation, runtime_epoch)
            VALUES
                ('retention-role-scope-a', 'retention-role-flow-a', 'retention.flow', 'v1', 'retention-manifest', 'tests',
                 'retention-definition-v1', repeat('a', 64), 'terminal', 'completed',
                 clock_timestamp(), 'completed', 1, gen_random_uuid()),
                ('retention-role-scope-b', 'retention-role-flow-b', 'retention.flow', 'v1', 'retention-manifest', 'tests',
                 'retention-definition-v1', repeat('a', 64), 'terminal', 'completed',
                 clock_timestamp(), 'completed', 1, gen_random_uuid());
            """);

        var retentionConnectionString = new NpgsqlConnectionStringBuilder(container.GetConnectionString())
        {
            Username = "durable_retention",
            Password = RetentionRoleTestPassword,
        }.ConnectionString;
        await using var retentionDataSource = NpgsqlDataSource.Create(retentionConnectionString);
        await using var retentionConnection = await retentionDataSource.OpenConnectionAsync();
        await using (var retentionTransaction = await retentionConnection.BeginTransactionAsync())
        {
            await using (var setScope = new NpgsqlCommand(
                "SELECT set_config('appsurface_durable.scope_id', 'retention-role-scope-a', true);",
                retentionConnection,
                retentionTransaction))
            {
                await setScope.ExecuteNonQueryAsync();
            }

            string sourceSha256;
            await using (var sourceDigest = new NpgsqlCommand(
                """
                SELECT encode(public.digest(convert_to(to_jsonb(instance)::text, 'UTF8'), 'sha256'), 'hex')
                FROM appsurface_durable.flow_instance AS instance
                WHERE instance.scope_id = 'retention-role-scope-a' AND instance.flow_instance_id = 'retention-role-flow-a';
                """,
                retentionConnection,
                retentionTransaction))
            {
                sourceSha256 = (string)(await sourceDigest.ExecuteScalarAsync())!;
            }

            await using (var createManifest = new NpgsqlCommand(
                """
                SELECT outcome
                FROM appsurface_durable.create_flow_retention_manifest(
                    'retention-role-scope-a', 'retention-role-manifest-a', 'retention-role-flow-a',
                    'durable-flow-closure-v1', repeat('a', 64), 'durable-flow-source-watermark-v1', repeat('b', 64),
                    1, 256,
                    @items::jsonb,
                    'retention-role-create', 'retention-command-v1', repeat('c', 64));
                """,
                retentionConnection,
                retentionTransaction))
            {
                createManifest.Parameters.AddWithValue(
                    "items",
                    $"[{{\"rank\":10,\"kind\":\"flow_instance\",\"key\":\"retention-role-flow-a\",\"sha256\":\"{sourceSha256}\",\"archiveable\":true}}]");
                Assert.Equal("created", (string)(await createManifest.ExecuteScalarAsync())!);
            }

            await using (var manifestAudit = new NpgsqlCommand(
                "SELECT command_id FROM appsurface_durable.flow_retention_manifest_event WHERE scope_id = 'retention-role-scope-a' AND retention_manifest_id = 'retention-role-manifest-a' AND event_type = 'manifest_created';",
                retentionConnection,
                retentionTransaction))
            {
                Assert.Equal("retention-role-create", (string)(await manifestAudit.ExecuteScalarAsync())!);
            }

            await using (var scopedRead = new NpgsqlCommand(
                "SELECT count(*) FROM appsurface_durable.flow_retention_manifest;",
                retentionConnection,
                retentionTransaction))
            {
                Assert.Equal(1L, (long)(await scopedRead.ExecuteScalarAsync())!);
            }

            await using (var crossScopeRead = new NpgsqlCommand(
                "SELECT count(*) FROM appsurface_durable.flow_retention_manifest WHERE scope_id = 'retention-role-scope-b';",
                retentionConnection,
                retentionTransaction))
            {
                Assert.Equal(0L, (long)(await crossScopeRead.ExecuteScalarAsync())!);
            }

            await using (var crossScopeProcedure = new NpgsqlCommand(
                """
                SELECT outcome
                FROM appsurface_durable.create_flow_retention_manifest(
                    'retention-role-scope-b', 'retention-role-manifest-b', 'retention-role-flow-b',
                    'durable-flow-closure-v1', repeat('a', 64), 'durable-flow-source-watermark-v1', repeat('b', 64),
                    1, 256,
                    '[{"rank":10,"kind":"flow_instance","key":"retention-role-flow-b","sha256":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","archiveable":true}]'::jsonb,
                    'retention-role-create-b', 'retention-command-v1', repeat('c', 64));
                """,
                retentionConnection,
                retentionTransaction))
            {
                Assert.Equal("scope_rejected", (string)(await crossScopeProcedure.ExecuteScalarAsync())!);
            }

            await using (var clearScope = new NpgsqlCommand(
                "SELECT set_config('appsurface_durable.scope_id', '', true);",
                retentionConnection,
                retentionTransaction))
            {
                await clearScope.ExecuteNonQueryAsync();
            }

            await using (var unsetScopeProcedure = new NpgsqlCommand(
                """
                SELECT outcome
                FROM appsurface_durable.create_flow_retention_manifest(
                    'retention-role-scope-a', 'retention-role-manifest-unset', 'retention-role-flow-a',
                    'durable-flow-closure-v1', repeat('a', 64), 'durable-flow-source-watermark-v1', repeat('b', 64),
                    1, 256,
                    '[]'::jsonb,
                    'retention-role-create-unset', 'retention-command-v1', repeat('c', 64));
                """,
                retentionConnection,
                retentionTransaction))
            {
                Assert.Equal("scope_rejected", (string)(await unsetScopeProcedure.ExecuteScalarAsync())!);
            }

            await using (var resetScope = new NpgsqlCommand(
                "SELECT set_config('appsurface_durable.scope_id', 'retention-role-scope-a', true);",
                retentionConnection,
                retentionTransaction))
            {
                await resetScope.ExecuteNonQueryAsync();
            }

            await using (var malformedReceipt = new NpgsqlCommand(
                """
                SELECT outcome
                FROM appsurface_durable.apply_flow_retention_lifecycle(
                    'retention-role-scope-a', 'retention-role-manifest-a', 'archive_receipt', 'retention-role-malformed-receipt',
                    'retention-command-v1', repeat('c', 64), 'operator', 'archive', 1,
                    NULL::text, NULL::text, NULL::char(64), NULL::text, NULL::char(64), NULL::integer, NULL::boolean);
                """,
                retentionConnection,
                retentionTransaction))
            {
                Assert.Equal("lifecycle_rejected", (string)(await malformedReceipt.ExecuteScalarAsync())!);
            }

            await using (var recordReceipt = new NpgsqlCommand(
                """
                SELECT outcome
                FROM appsurface_durable.apply_flow_retention_lifecycle(
                    'retention-role-scope-a', 'retention-role-manifest-a', 'archive_receipt', 'retention-role-receipt',
                    'retention-command-v1', repeat('c', 64), 'operator', 'archive', 1,
                    'retention-role-receipt', 'durable-flow-archive-v1', repeat('d', 64),
                    'durable-flow-closure-v1', repeat('a', 64), 1, NULL::boolean);
                """,
                retentionConnection,
                retentionTransaction))
            {
                Assert.Equal("applied", (string)(await recordReceipt.ExecuteScalarAsync())!);
            }

            await retentionTransaction.CommitAsync();
        }

        await ExecuteNonQueryAsync(
            dataSource,
            "UPDATE appsurface_durable.flow_instance SET current_node_id = 'changed' WHERE scope_id = 'retention-role-scope-a' AND flow_instance_id = 'retention-role-flow-a';");
        await using (var verificationTransaction = await retentionConnection.BeginTransactionAsync())
        {
            await using (var setScope = new NpgsqlCommand(
                "SELECT set_config('appsurface_durable.scope_id', 'retention-role-scope-a', true);",
                retentionConnection,
                verificationTransaction))
            {
                await setScope.ExecuteNonQueryAsync();
            }

            await using (var verifyChangedSource = new NpgsqlCommand(
                """
                SELECT outcome
                FROM appsurface_durable.apply_flow_retention_lifecycle(
                    'retention-role-scope-a', 'retention-role-manifest-a', 'verify', 'retention-role-verify',
                    'retention-command-v1', repeat('c', 64), 'operator', 'verify', 2,
                    NULL::text, NULL::text, NULL::char(64), NULL::text, NULL::char(64), NULL::integer, NULL::boolean);
                """,
                retentionConnection,
                verificationTransaction))
            {
                Assert.Equal("lifecycle_rejected", (string)(await verifyChangedSource.ExecuteScalarAsync())!);
            }

            await verificationTransaction.RollbackAsync();
        }

        foreach (var sql in new[]
                 {
                     "DELETE FROM appsurface_durable.flow_history WHERE scope_id = 'retention-role-scope-a';",
                     "UPDATE appsurface_durable.flow_instance SET current_node_id = 'bypassed' WHERE scope_id = 'retention-role-scope-a';",
                     "INSERT INTO appsurface_durable.flow_retention_manifest (scope_id, retention_manifest_id, flow_instance_id, closure_schema, closure_sha256, source_watermark_schema, source_watermark_sha256, closure_item_count, archive_byte_count) VALUES ('retention-role-scope-a', 'bypass', 'retention-role-flow-a', 'bypass', repeat('a', 64), 'bypass', repeat('b', 64), 1, 1);",
                 })
        {
            var deniedMutation = await Assert.ThrowsAsync<PostgresException>(async () =>
            {
                await using var command = new NpgsqlCommand(sql, retentionConnection);
                await command.ExecuteNonQueryAsync();
            });
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, deniedMutation.SqlState);
        }

        await using (var scopedTransaction = await runtimeConnection.BeginTransactionAsync())
        {
            await using (var setScope = new NpgsqlCommand(
                "SELECT set_config('appsurface_durable.scope_id', @scope_id, true);",
                runtimeConnection,
                scopedTransaction))
            {
                setScope.Parameters.AddWithValue("scope_id", "flow-rls-scope-a");
                await setScope.ExecuteNonQueryAsync();
            }

            await using (var scopedRead = new NpgsqlCommand(
                "SELECT scope_id FROM appsurface_durable.flow_dispatch ORDER BY scope_id;",
                runtimeConnection,
                scopedTransaction))
            await using (var reader = await scopedRead.ExecuteReaderAsync())
            {
                Assert.True(await reader.ReadAsync());
                Assert.Equal("flow-rls-scope-a", reader.GetString(0));
                Assert.False(await reader.ReadAsync());
            }

            await using (var scopedTraceRead = new NpgsqlCommand(
                "SELECT scope_id FROM appsurface_durable.flow_trace_context ORDER BY scope_id;",
                runtimeConnection,
                scopedTransaction))
            await using (var reader = await scopedTraceRead.ExecuteReaderAsync())
            {
                Assert.True(await reader.ReadAsync());
                Assert.Equal("flow-rls-scope-a", reader.GetString(0));
                Assert.False(await reader.ReadAsync());
            }

            await using (var scopedRepairRead = new NpgsqlCommand(
                "SELECT scope_id, command_id FROM appsurface_durable.flow_repair_command ORDER BY scope_id, command_id;",
                runtimeConnection,
                scopedTransaction))
            await using (var reader = await scopedRepairRead.ExecuteReaderAsync())
            {
                Assert.True(await reader.ReadAsync());
                Assert.Equal("flow-rls-scope-a", reader.GetString(0));
                Assert.Equal("flow-rls-repair-a", reader.GetString(1));
                Assert.False(await reader.ReadAsync());
            }

            await using (var scopedRepairCollisionRead = new NpgsqlCommand(
                "SELECT scope_id, command_id, conflicting_request_sha256 FROM appsurface_durable.flow_repair_collision ORDER BY scope_id, command_id;",
                runtimeConnection,
                scopedTransaction))
            await using (var reader = await scopedRepairCollisionRead.ExecuteReaderAsync())
            {
                Assert.True(await reader.ReadAsync());
                Assert.Equal("flow-rls-scope-a", reader.GetString(0));
                Assert.Equal("flow-rls-repair-a", reader.GetString(1));
                Assert.Equal(new string('2', 64), reader.GetString(2));
                Assert.False(await reader.ReadAsync());
            }

            await using (var scopedTraceInsert = new NpgsqlCommand(
                """
                INSERT INTO appsurface_durable.flow_trace_context
                    (trace_context_id, scope_id, flow_instance_id, contract_version, traceparent,
                     correlation_token, cause_kind)
                VALUES
                    (@trace_context_id, 'flow-rls-scope-a', 'flow-rls-instance-a', 1,
                     '00-00112233445566778899aabbccddeeff-0011223344556677-01',
                     @correlation_token, 'evaluation_committed');
                """,
                runtimeConnection,
                scopedTransaction))
            {
                scopedTraceInsert.Parameters.AddWithValue("trace_context_id", Guid.NewGuid());
                scopedTraceInsert.Parameters.AddWithValue("correlation_token", Guid.NewGuid());
                Assert.Equal(1, await scopedTraceInsert.ExecuteNonQueryAsync());
            }

            await using (var scopedUpdate = new NpgsqlCommand(
                "UPDATE appsurface_durable.flow_dispatch SET due_at = due_at + interval '1 second' WHERE scope_id = @scope_id;",
                runtimeConnection,
                scopedTransaction))
            {
                scopedUpdate.Parameters.AddWithValue("scope_id", "flow-rls-scope-a");
                Assert.Equal(1, await scopedUpdate.ExecuteNonQueryAsync());
            }

            await using (var crossScopeUpdate = new NpgsqlCommand(
                "UPDATE appsurface_durable.flow_dispatch SET due_at = due_at + interval '1 second' WHERE scope_id = @scope_id;",
                runtimeConnection,
                scopedTransaction))
            {
                crossScopeUpdate.Parameters.AddWithValue("scope_id", "flow-rls-scope-b");
                Assert.Equal(0, await crossScopeUpdate.ExecuteNonQueryAsync());
            }

            await scopedTransaction.CommitAsync();
        }

        await using (var rejectedRepairTransaction = await runtimeConnection.BeginTransactionAsync())
        {
            await using (var setScope = new NpgsqlCommand(
                "SELECT set_config('appsurface_durable.scope_id', @scope_id, true);",
                runtimeConnection,
                rejectedRepairTransaction))
            {
                setScope.Parameters.AddWithValue("scope_id", "flow-rls-scope-a");
                await setScope.ExecuteNonQueryAsync();
            }

            var crossScopeRepair = await Assert.ThrowsAsync<PostgresException>(async () =>
            {
                await using var insert = new NpgsqlCommand(
                    "INSERT INTO appsurface_durable.flow_repair_collision (scope_id, command_id, conflicting_request_schema, conflicting_request_sha256) VALUES ('flow-rls-scope-b', 'flow-rls-repair-rejected', 'tests.flow-repair.v1', repeat('4', 64));",
                    runtimeConnection,
                    rejectedRepairTransaction);
                await insert.ExecuteNonQueryAsync();
            });
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, crossScopeRepair.SqlState);
            await rejectedRepairTransaction.RollbackAsync();
        }

        await using (var rejectedRepairCommandTransaction = await runtimeConnection.BeginTransactionAsync())
        {
            await using (var setScope = new NpgsqlCommand(
                "SELECT set_config('appsurface_durable.scope_id', @scope_id, true);",
                runtimeConnection,
                rejectedRepairCommandTransaction))
            {
                setScope.Parameters.AddWithValue("scope_id", "flow-rls-scope-a");
                await setScope.ExecuteNonQueryAsync();
            }

            var crossScopeRepairCommand = await Assert.ThrowsAsync<PostgresException>(async () =>
            {
                await using var insert = new NpgsqlCommand(
                    """
                    INSERT INTO appsurface_durable.flow_repair_command
                        (scope_id, command_id, flow_instance_id, action, request_schema, request_sha256,
                         expected_flow_revision, suspension_descriptor_sha256, child_work_id,
                         expected_child_work_revision, child_work_history_event_id, expected_child_result_sha256,
                         actor_id, reason_code, outcome)
                    VALUES
                        ('flow-rls-scope-b', 'flow-rls-repair-command-rejected', 'flow-rls-instance-b',
                         'assert_child_effect_completed', 'tests.flow-repair.v1', repeat('5', 64), 1,
                         repeat('5', 64), 'flow-rls-child-b', 1, 1, repeat('5', 64), 'operator', 'test', 'refused');
                    """,
                    runtimeConnection,
                    rejectedRepairCommandTransaction);
                await insert.ExecuteNonQueryAsync();
            });
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, crossScopeRepairCommand.SqlState);
            await rejectedRepairCommandTransaction.RollbackAsync();
        }

        var denied = await Assert.ThrowsAsync<PostgresException>(async () =>
        {
            await using var disableRls = runtimeConnection.CreateCommand();
            disableRls.CommandText = "ALTER TABLE appsurface_durable.work DISABLE ROW LEVEL SECURITY;";
            await disableRls.ExecuteNonQueryAsync();
        });
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
    }

    [Fact]
    public async Task RoleRecipe_ReconcilesFullAndWorkOnlyPairsAndRejectsOmissionAtomically()
    {
        _output.WriteLine("RoleRecipe pair-reconciliation test: locating repository and packing provider.");
        var repositoryRoot = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
        var packagedRecipe = await PackagedRoleRecipeAsync(repositoryRoot, _output.WriteLine);
        const string containerRecipePath = "/tmp/configure-postgresql-roles.sql";
        _output.WriteLine("RoleRecipe pair-reconciliation test: package extracted; constructing PostgreSQL container.");
        await using var container = new PostgreSqlBuilder(PostgreSqlTestContainerImage.Reference)
            .WithDatabase(RoleRecipeDatabase)
            .WithUsername(RoleRecipeUsername)
            .WithPassword(RoleRecipePassword)
            .WithResourceMapping(packagedRecipe, FilePath.Of(containerRecipePath))
            .Build();
        _output.WriteLine("RoleRecipe pair-reconciliation test: starting PostgreSQL container.");
        await StartRoleRecipeContainerAsync(container, _output.WriteLine);
        _output.WriteLine("RoleRecipe pair-reconciliation test: PostgreSQL container started; applying schema.");
        await using var dataSource = NpgsqlDataSource.Create(container.GetConnectionString());
        await new PostgreSqlDurableRuntimeSchemaManager(
            dataSource, DurablePostgreSqlMigrationCatalog.Load().Take(11).ToArray()).ApplyAsync();
        await ExecuteNonQueryAsync(
            dataSource,
            """
            CREATE ROLE durable_owner NOLOGIN NOSUPERUSER NOBYPASSRLS;
            CREATE ROLE durable_dispatcher LOGIN PASSWORD 'durable-dispatcher-test-password' NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;
            CREATE ROLE durable_runtime LOGIN PASSWORD 'durable-runtime-test-password' NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;
            CREATE ROLE durable_retention LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;
            """);

        var manifest = CreateRolePairsManifest(("durable_dispatcher", "durable_runtime", "full"));
        var historicalSnapshot = await ReadRoleRecipeCatalogSnapshotAsync(dataSource);
        var historical = await RunRoleRecipeAsync(container, containerRecipePath, "durable_owner", manifest);
        Assert.NotEqual(0, historical.ExitCode);
        Assert.Contains("requires schema 12", historical.Stdout, StringComparison.Ordinal);
        Assert.Contains("Cause:", historical.Stdout, StringComparison.Ordinal);
        Assert.Contains("Fix:", historical.Stdout, StringComparison.Ordinal);
        Assert.Contains("Guide: Durable/migrations/execution-policies-v1.md", historical.Stdout, StringComparison.Ordinal);
        Assert.Equal(historicalSnapshot, await ReadRoleRecipeCatalogSnapshotAsync(dataSource));

        // Missing metadata must receive the same refusal before catalog reconciliation, never a raw missing table.
        await ExecuteNonQueryAsync(dataSource, "ALTER TABLE appsurface_durable.store_metadata RENAME TO unavailable_store_metadata;");
        try
        {
            var missingSnapshot = await ReadRoleRecipeCatalogSnapshotAsync(dataSource);
            var missing = await RunRoleRecipeAsync(container, containerRecipePath, "durable_owner", manifest);
            Assert.NotEqual(0, missing.ExitCode);
            Assert.Contains("requires schema 12", missing.Stdout, StringComparison.Ordinal);
            Assert.Equal(missingSnapshot, await ReadRoleRecipeCatalogSnapshotAsync(dataSource));
        }
        finally
        {
            await ExecuteNonQueryAsync(dataSource, "ALTER TABLE appsurface_durable.unavailable_store_metadata RENAME TO store_metadata;");
        }

        var schema = new PostgreSqlDurableRuntimeSchemaManager(dataSource);
        await schema.ApplyAsync();
        var epoch = Guid.NewGuid();
        await schema.InitializeRuntimeEpochAsync(epoch, "role-pair-tests", "initial");
        var storeId = (await schema.GetStatusAsync()).StoreId;
        var forwardingManifest = CreateRolePairsManifest(("durable_dispatcher", "durable_runtime", "full"));
        var firstPairApplied = await RunRoleRecipeAsync(
            container,
            containerRecipePath,
            "durable_owner",
            forwardingManifest);
        Assert.True(
            firstPairApplied.ExitCode == 0,
            $"Initial forwarding-pair role recipe failed. stdout: {firstPairApplied.Stdout} stderr: {firstPairApplied.Stderr}");

        await AssertForwardingDispatcherCapabilitiesAsync(dataSource);
        await AssertForwardingFlowScheduleDiscoveryAsync(
            container.GetConnectionString(), DispatcherRoleTestPassword);
        await RunRegisteredWorkThroughProviderAsync(
            container.GetConnectionString(), "durable_dispatcher", DispatcherRoleTestPassword,
            "durable_runtime", RuntimeRoleTestPassword, epoch, storeId,
            "forwarding-before-enrollment", "forwarding-before-enrollment");

        await ExecuteNonQueryAsync(
            dataSource,
            "CREATE ROLE source_dispatcher LOGIN PASSWORD 'durable-dispatcher-test-password' NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS; " +
            "CREATE ROLE source_runtime LOGIN PASSWORD 'durable-runtime-test-password' NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;");
        var fullManifest = CreateRolePairsManifest(
            ("durable_dispatcher", "durable_runtime", "full"),
            ("source_dispatcher", "source_runtime", "work_only"));
        var applied = await RunRoleRecipeAsync(container, containerRecipePath, "durable_owner", fullManifest);
        Assert.True(applied.ExitCode == 0, $"Two-pair role recipe failed. stdout: {applied.Stdout} stderr: {applied.Stderr}");

        await ExecuteNonQueryAsync(
            dataSource,
            "ALTER FUNCTION appsurface_durable.discover_work_dispatch(text[], text[], integer) OWNER TO source_runtime;");
        var serviceOwnedFunctionSnapshot = await ReadRoleRecipeCatalogSnapshotAsync(dataSource);
        var serviceOwnedFunction = await RunRoleRecipeAsync(
            container,
            containerRecipePath,
            "durable_owner",
            fullManifest);
        Assert.NotEqual(0, serviceOwnedFunction.ExitCode);
        var serviceOwnedFunctionOutput = $"{serviceOwnedFunction.Stdout}\n{serviceOwnedFunction.Stderr}";
        Assert.Contains("Rejected Durable ownership by manifest service role", serviceOwnedFunctionOutput, StringComparison.Ordinal);
        Assert.Contains("source_runtime", serviceOwnedFunctionOutput, StringComparison.Ordinal);
        Assert.Contains("discover_work_dispatch", serviceOwnedFunctionOutput, StringComparison.Ordinal);
        Assert.Equal(serviceOwnedFunctionSnapshot, await ReadRoleRecipeCatalogSnapshotAsync(dataSource));
        await ExecuteNonQueryAsync(
            dataSource,
            "ALTER FUNCTION appsurface_durable.discover_work_dispatch(text[], text[], integer) OWNER TO durable_owner;");

        var beforeMissingManifest = await ReadRoleRecipeCatalogSnapshotAsync(dataSource);
        var missingManifest = await container.ExecAsync(
            [
                "env",
                $"PGAPPNAME={RoleRecipeApplicationName}",
                "psql",
                "-U", RoleRecipeUsername,
                "-d", RoleRecipeDatabase,
                "-v", "migration_owner_role=durable_owner",
                "-v", "retention_operator_role=durable_retention",
                "-f", containerRecipePath,
            ]).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.NotEqual(0, missingManifest.ExitCode);
        Assert.Contains(
            "role_pairs_json",
            $"{missingManifest.Stdout}\n{missingManifest.Stderr}",
            StringComparison.OrdinalIgnoreCase);
        Assert.Equal(beforeMissingManifest, await ReadRoleRecipeCatalogSnapshotAsync(dataSource));
        await AssertForwardingDispatcherCapabilitiesAsync(dataSource);
        await AssertForwardingFlowScheduleDiscoveryAsync(
            container.GetConnectionString(), DispatcherRoleTestPassword);
        await RunRegisteredWorkThroughProviderAsync(
            container.GetConnectionString(), "durable_dispatcher", DispatcherRoleTestPassword,
            "durable_runtime", RuntimeRoleTestPassword, epoch, storeId,
            "forwarding-after-enrollment", "forwarding-after-enrollment");
        await RunRegisteredWorkThroughProviderAsync(
            container.GetConnectionString(), "source_dispatcher", DispatcherRoleTestPassword,
            "source_runtime", RuntimeRoleTestPassword, epoch, storeId,
            "source-work-only", "source-work-only");
        await AssertSourcePumpSurfaceRefusedAsync(
            container.GetConnectionString(), epoch, storeId, DurableRuntimeSurface.All);
        await AssertSourcePumpSurfaceRefusedAsync(
            container.GetConnectionString(), epoch, storeId, DurableRuntimeSurface.Flow);
        await AssertSourcePumpSurfaceRefusedAsync(
            container.GetConnectionString(), epoch, storeId, DurableRuntimeSurface.Schedule);

        await using (var capabilities = dataSource.CreateCommand(
            """
            SELECT has_schema_privilege('source_dispatcher', 'appsurface_durable', 'USAGE'),
                   has_function_privilege(
                       'source_dispatcher',
                       'appsurface_durable.discover_work_dispatch(text[], text[], integer)',
                       'EXECUTE'),
                   has_function_privilege(
                       'durable_dispatcher',
                       'appsurface_durable.discover_work_dispatch(text[], text[], integer)',
                       'EXECUTE'),
                   has_table_privilege('durable_dispatcher', 'appsurface_durable.flow_dispatch', 'SELECT'),
                   has_function_privilege(
                       'durable_dispatcher',
                       'appsurface_durable.claim_schedule_dispatch(text, interval)',
                       'EXECUTE'),
                   has_function_privilege(
                       'durable_runtime',
                       'appsurface_durable.prune_runtime_heartbeats(interval, integer, text, uuid)',
                       'EXECUTE'),
                   has_function_privilege(
                       'source_runtime',
                       'appsurface_durable.prune_runtime_heartbeats(interval, integer, text, uuid)',
                       'EXECUTE'),
                   NOT has_function_privilege(
                       'durable_dispatcher',
                       'appsurface_durable.prune_runtime_heartbeats(interval, integer, text, uuid)',
                       'EXECUTE'),
                   NOT has_function_privilege(
                       'source_dispatcher',
                       'appsurface_durable.prune_runtime_heartbeats(interval, integer, text, uuid)',
                       'EXECUTE'),
                   NOT has_table_privilege('source_dispatcher', 'appsurface_durable.flow_dispatch', 'SELECT'),
                   NOT has_function_privilege(
                       'source_dispatcher',
                       'appsurface_durable.claim_schedule_dispatch(text, interval)',
                       'EXECUTE'),
                   NOT has_table_privilege('source_dispatcher', 'appsurface_durable.work', 'SELECT'),
                   NOT has_sequence_privilege(
                       'source_dispatcher',
                       'appsurface_durable.scope_history_event_id_seq',
                       'USAGE')
            """))
        {
            await using var reader = await capabilities.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            for (var ordinal = 0; ordinal < reader.FieldCount; ordinal++)
            {
                Assert.True(reader.GetBoolean(ordinal), $"Capability assertion {ordinal} failed.");
            }
            Assert.False(await reader.ReadAsync());
        }

        await using (var sourceDataSource = CreateRoleDataSource(container.GetConnectionString(), "source_dispatcher", DispatcherRoleTestPassword))
        await using (var sourceConnection = await sourceDataSource.OpenConnectionAsync())
        {
            await using (var setRole = new NpgsqlCommand("SET ROLE source_dispatcher;", sourceConnection))
            {
                await setRole.ExecuteNonQueryAsync();
            }

            try
            {
                await using var discovery = new NpgsqlCommand(
                    "SELECT count(*) FROM appsurface_durable.discover_work_dispatch(ARRAY['tests.no_candidate'], ARRAY['v1'], 1);",
                    sourceConnection);
                Assert.Equal(0L, (long)(await discovery.ExecuteScalarAsync())!);

                var directRead = await Assert.ThrowsAsync<PostgresException>(async () =>
                {
                    await using var command = new NpgsqlCommand(
                        "SELECT count(*) FROM appsurface_durable.work;",
                        sourceConnection);
                    await command.ExecuteScalarAsync();
                });
                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, directRead.SqlState);

                var scheduleClaim = await Assert.ThrowsAsync<PostgresException>(async () =>
                {
                    await using var command = new NpgsqlCommand(
                        "SELECT * FROM appsurface_durable.claim_schedule_dispatch('role-pair-test', interval '1 minute');",
                        sourceConnection);
                    await command.ExecuteNonQueryAsync();
                });
                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, scheduleClaim.SqlState);

                var flowRead = await Assert.ThrowsAsync<PostgresException>(async () =>
                {
                    await using var command = new NpgsqlCommand(
                        "SELECT count(*) FROM appsurface_durable.flow_dispatch;",
                        sourceConnection);
                    await command.ExecuteScalarAsync();
                });
                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, flowRead.SqlState);
            }
            finally
            {
                await using var resetRole = new NpgsqlCommand("RESET ROLE;", sourceConnection);
                await resetRole.ExecuteNonQueryAsync();
            }
        }

        var beforeRejectedRun = await ReadRoleRecipeCatalogSnapshotAsync(dataSource);
        var repeated = await RunRoleRecipeAsync(
            container,
            containerRecipePath,
            "durable_owner",
            fullManifest);
        Assert.True(
            repeated.ExitCode == 0,
            $"Identical two-pair rerun failed. stdout: {repeated.Stdout} stderr: {repeated.Stderr}");
        var afterRepeatedRun = await ReadRoleRecipeCatalogSnapshotAsync(dataSource);
        Assert.True(
            string.Equals(beforeRejectedRun, afterRepeatedRun, StringComparison.Ordinal),
            $"Identical manifest rerun changed catalog state. Before: {beforeRejectedRun} After: {afterRepeatedRun}");

        var omittedManifest = CreateRolePairsManifest(("source_dispatcher", "source_runtime", "work_only"));
        var omitted = await RunRoleRecipeAsync(
            container,
            containerRecipePath,
            "durable_owner",
            omittedManifest);
        Assert.NotEqual(0, omitted.ExitCode);
        Assert.Equal(beforeRejectedRun, await ReadRoleRecipeCatalogSnapshotAsync(dataSource));

        var omittedSourcePair = await RunRoleRecipeAsync(
            container,
            containerRecipePath,
            "durable_owner",
            forwardingManifest);
        Assert.NotEqual(0, omittedSourcePair.ExitCode);
        Assert.Contains("source_dispatcher", omittedSourcePair.Stderr + omittedSourcePair.Stdout, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(beforeRejectedRun, await ReadRoleRecipeCatalogSnapshotAsync(dataSource));

        var invalidProfileManifest = CreateRolePairsManifest(
            ("durable_dispatcher", "durable_runtime", "full"),
            ("source_dispatcher", "source_runtime", "all"));
        var invalidProfile = await RunRoleRecipeAsync(
            container,
            containerRecipePath,
            "durable_owner",
            invalidProfileManifest);
        Assert.NotEqual(0, invalidProfile.ExitCode);
        Assert.Equal(beforeRejectedRun, await ReadRoleRecipeCatalogSnapshotAsync(dataSource));

        var malformedManifests = new[]
        {
            (Json: "{", Expected: "Invalid role_pairs_json"),
            (Json: "{\"version\":1,\"pairs\":[]}", Expected: "Invalid role_pairs_json"),
            (Json: "{\"version\":1,\"pairs\":[" + string.Join(",", Enumerable.Repeat("{}", 33)) + "]}", Expected: "Invalid role_pairs_json"),
            (Json: fullManifest.Replace("\"version\":1", "\"version\":1,\"extra\":true", StringComparison.Ordinal), Expected: "Invalid role_pairs_json"),
            (Json: fullManifest.Replace("\"version\":1", "\"version\":1,\"version\":1", StringComparison.Ordinal), Expected: "Invalid role_pairs_json"),
            (Json: fullManifest.Replace("\"dispatcher_profile\":\"work_only\"", "\"dispatcher_profile\":\"work_only\",\"dispatcher_profile\":\"work_only\"", StringComparison.Ordinal), Expected: "Invalid role_pairs_json entry"),
            (Json: fullManifest.Replace(",\"dispatcher_profile\":\"work_only\"", string.Empty, StringComparison.Ordinal), Expected: "Invalid role_pairs_json entry"),
            (Json: fullManifest.Replace("\"dispatcher_profile\":\"work_only\"", "\"dispatcher_profile\":\"work_only\",\"unknown\":true", StringComparison.Ordinal), Expected: "Invalid role_pairs_json entry"),
            (Json: fullManifest.Replace("source_dispatcher", "source\\ndispatcher", StringComparison.Ordinal), Expected: "Invalid role_pairs_json entry"),
            (Json: fullManifest.Replace("source_dispatcher", new string('x', 64), StringComparison.Ordinal), Expected: "Invalid role_pairs_json entry"),
            (Json: fullManifest.Replace("source_dispatcher", "missing_source_dispatcher", StringComparison.Ordinal), Expected: "Manifest roles must resolve to distinct restricted"),
            (Json: CreateRolePairsManifest(
                ("durable_dispatcher", "durable_runtime", "full"),
                ("durable_dispatcher", "source_runtime", "work_only")), Expected: "Manifest roles must resolve to distinct restricted"),
        };
        foreach (var malformed in malformedManifests)
        {
            var rejectedManifest = await RunRoleRecipeAsync(
                container,
                containerRecipePath,
                "durable_owner",
                malformed.Json);
            Assert.NotEqual(0, rejectedManifest.ExitCode);
            Assert.Contains(
                malformed.Expected,
                $"{rejectedManifest.Stdout}\n{rejectedManifest.Stderr}",
                StringComparison.Ordinal);
            Assert.Equal(beforeRejectedRun, await ReadRoleRecipeCatalogSnapshotAsync(dataSource));
        }

        var narrowedManifest = CreateRolePairsManifest(
            ("durable_dispatcher", "durable_runtime", "work_only"),
            ("source_dispatcher", "source_runtime", "work_only"));
        var narrowed = await RunRoleRecipeAsync(container, containerRecipePath, "durable_owner", narrowedManifest);
        Assert.NotEqual(0, narrowed.ExitCode);
        Assert.Equal(beforeRejectedRun, await ReadRoleRecipeCatalogSnapshotAsync(dataSource));

        await ExecuteNonQueryAsync(
            dataSource,
            "REVOKE EXECUTE ON FUNCTION appsurface_durable.discover_work_dispatch(text[], text[], integer) FROM source_dispatcher;");
        var beforeForcedRollback = await ReadRoleRecipeCatalogSnapshotAsync(dataSource);
        var forcedRollback = await RunRoleRecipeAsync(
            container,
            containerRecipePath,
            "durable_owner",
            fullManifest,
            forceFailure: true);
        Assert.NotEqual(0, forcedRollback.ExitCode);
        Assert.Contains(
            "Forced role-recipe test failure immediately before COMMIT",
            $"{forcedRollback.Stdout}\n{forcedRollback.Stderr}",
            StringComparison.Ordinal);
        Assert.Equal(beforeForcedRollback, await ReadRoleRecipeCatalogSnapshotAsync(dataSource));
        var restoredNarrowGrant = await RunRoleRecipeAsync(container, containerRecipePath, "durable_owner", fullManifest);
        Assert.Equal(0, restoredNarrowGrant.ExitCode);
        Assert.True(await HasSourceWorkDiscoveryAsync(dataSource));

        await ExecuteNonQueryAsync(
            dataSource,
            "GRANT SELECT ON appsurface_durable.flow_dispatch TO source_dispatcher;");
        var driftedSnapshot = await ReadRoleRecipeCatalogSnapshotAsync(dataSource);
        var drifted = await RunRoleRecipeAsync(
            container,
            containerRecipePath,
            "durable_owner",
            fullManifest);
        Assert.NotEqual(0, drifted.ExitCode);
        Assert.Equal(driftedSnapshot, await ReadRoleRecipeCatalogSnapshotAsync(dataSource));

        await ExecuteNonQueryAsync(
            dataSource,
            "REVOKE SELECT ON appsurface_durable.flow_dispatch FROM source_dispatcher;");
        var expandedManifest = CreateRolePairsManifest(
            ("durable_dispatcher", "durable_runtime", "full"),
            ("source_dispatcher", "source_runtime", "full"));
        var expanded = await RunRoleRecipeAsync(container, containerRecipePath, "durable_owner", expandedManifest);
        Assert.True(
            expanded.ExitCode == 0,
            $"Reviewed work_only-to-full expansion failed. stdout: {expanded.Stdout} stderr: {expanded.Stderr}");
        await using var expandedCapabilities = dataSource.CreateCommand(
            "SELECT has_table_privilege('source_dispatcher', 'appsurface_durable.flow_dispatch', 'SELECT') " +
            "AND has_function_privilege('source_dispatcher', " +
            "'appsurface_durable.claim_schedule_dispatch(text, interval)', 'EXECUTE');");
        Assert.True((bool)(await expandedCapabilities.ExecuteScalarAsync())!);
    }

    private static async Task<bool> HasSourceWorkDiscoveryAsync(NpgsqlDataSource dataSource)
    {
        await using var command = dataSource.CreateCommand(
            "SELECT has_function_privilege('source_dispatcher', " +
            "'appsurface_durable.discover_work_dispatch(text[], text[], integer)', 'EXECUTE');");
        return (bool)(await command.ExecuteScalarAsync())!;
    }

    private static async Task AssertForwardingDispatcherCapabilitiesAsync(NpgsqlDataSource dataSource)
    {
        await using var capabilities = dataSource.CreateCommand(
            "SELECT has_table_privilege('durable_dispatcher', 'appsurface_durable.flow_dispatch', 'SELECT'), " +
            "has_function_privilege('durable_dispatcher', 'appsurface_durable.claim_schedule_dispatch(text, interval)', 'EXECUTE'), " +
            "has_function_privilege('durable_dispatcher', 'appsurface_durable.discover_work_dispatch(text[], text[], integer)', 'EXECUTE');");
        await using var reader = await capabilities.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        for (var ordinal = 0; ordinal < reader.FieldCount; ordinal++)
        {
            Assert.True(reader.GetBoolean(ordinal), $"Forwarding capability assertion {ordinal} failed.");
        }
    }

    private static async Task AssertForwardingFlowScheduleDiscoveryAsync(string connectionString, string password)
    {
        await using var dispatcher = CreateRoleDataSource(connectionString, "durable_dispatcher", password);
        await using var connection = await dispatcher.OpenConnectionAsync();
        await using (var flowDiscovery = new NpgsqlCommand(
            "SELECT count(*) FROM appsurface_durable.flow_dispatch;",
            connection))
        {
            _ = await flowDiscovery.ExecuteScalarAsync();
        }

        await using var scheduleDiscovery = new NpgsqlCommand(
            "SELECT count(*) FROM appsurface_durable.claim_schedule_dispatch('role-pair-forwarding-proof', interval '1 minute');",
            connection);
        Assert.Equal(0L, (long)(await scheduleDiscovery.ExecuteScalarAsync())!);
    }

    private static NpgsqlDataSource CreateRoleDataSource(string connectionString, string username, string password)
    {
        var builder = new NpgsqlConnectionStringBuilder(connectionString)
        {
            Username = username,
            Password = password,
            Pooling = false,
        };
        return NpgsqlDataSource.Create(builder.ConnectionString);
    }

    private static async Task RunRegisteredWorkThroughProviderAsync(
        string connectionString,
        string dispatcherRole,
        string dispatcherPassword,
        string runtimeRole,
        string runtimePassword,
        Guid epoch,
        Guid storeId,
        string scope,
        string workerId)
    {
        await using var dispatcherDataSource = CreateRoleDataSource(connectionString, dispatcherRole, dispatcherPassword);
        await using var runtimeDataSource = CreateRoleDataSource(connectionString, runtimeRole, runtimePassword);
        var registration = new RoleRecipeWorkRegistration();
        var services = new ServiceCollection();
        services.AddSingleton<DurableWorkRegistration>(registration);
        services.AddAppSurfaceDurablePostgreSql(
            dispatcherDataSource,
            runtimeDataSource,
            new PostgreSqlDurableWorkOptions(epoch, storeId),
            new PostgreSqlDurableScheduleOptions(runtimeRole),
            options =>
            {
                options.WorkerId = workerId;
                options.SendWakeNotifications = false;
            });
        await using var provider = services.BuildServiceProvider();
        var client = provider.GetRequiredService<IDurableWorkClient>();
        var accepted = await client.EnqueueAsync(new DurableWorkRequest(
            new DurableScopeId(scope),
            new DurableCommandId(scope),
            $"{scope}-provider-key",
            RoleRecipeWorkRegistration.Name,
            "v1",
            registration.InputCodec.EncodeObject(Encoding.UTF8.GetBytes("routing-test")),
            DurableProviderSafety.Idempotent));
        Assert.True(accepted.IsSuccess, accepted.Problem?.Problem);

        var result = await provider.GetRequiredService<IDurableRuntimePump>().RunOnceAsync(
            new DurableRuntimePumpRequest(maximumItems: 1, surfaces: DurableRuntimeSurface.Work));
        Assert.Equal(1, result.Discovered);
        Assert.Equal(1, result.Claimed);
        Assert.Equal(1, result.Processed);
        Assert.Equal(0, result.Failed);
    }

    private static async Task AssertSourcePumpSurfaceRefusedAsync(
        string connectionString,
        Guid epoch,
        Guid storeId,
        DurableRuntimeSurface surfaces)
    {
        await using var dispatcherDataSource = CreateRoleDataSource(
            connectionString,
            "source_dispatcher",
            DispatcherRoleTestPassword);
        await using var runtimeDataSource = CreateRoleDataSource(
            connectionString,
            "source_runtime",
            RuntimeRoleTestPassword);
        var registration = new RoleRecipeWorkRegistration();
        var services = new ServiceCollection();
        services.AddSingleton<DurableWorkRegistration>(registration);
        services.AddAppSurfaceDurablePostgreSql(
            dispatcherDataSource,
            runtimeDataSource,
            new PostgreSqlDurableWorkOptions(epoch, storeId),
            new PostgreSqlDurableScheduleOptions("source_runtime"),
            options =>
            {
                options.WorkerId = $"source-refused-{surfaces}";
                options.SendWakeNotifications = false;
            });
        await using var provider = services.BuildServiceProvider();

        var exception = await Assert.ThrowsAsync<PostgresException>(async () =>
            await provider.GetRequiredService<IDurableRuntimePump>().RunOnceAsync(
                new DurableRuntimePumpRequest(maximumItems: 1, surfaces: surfaces)));

        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, exception.SqlState);
    }

    private sealed class RoleRecipeWorkRegistration : DurableWorkRegistration
    {
        internal const string Name = "tests.role-recipe.registered-work";

        internal RoleRecipeWorkRegistration()
            : base(
                Name,
                "v1",
                DurableProviderSafety.Idempotent,
                new PostgreSqlOpaqueTestCodec("tests.role-recipe.input", "v1"),
                new PostgreSqlOpaqueTestCodec("tests.role-recipe.result", "v1"))
        {
        }

        internal IDurablePayloadCodec InputCodec => WorkCodec;

        public override bool CanReconcile => false;

        public override DurablePreparedWork Prepare(IServiceProvider services, DurableWorkExecutionContext work)
        {
            _ = WorkCodec.DecodeObject(work.Payload);
            return new RoleRecipePreparedWork(ResultCodec.EncodeObject(Encoding.UTF8.GetBytes("processed")));
        }

        public override ValueTask<DurableEncodedPayload> InvokeAsync(
            IServiceProvider services,
            DurableWorkExecutionContext work,
            CancellationToken cancellationToken = default) => Prepare(services, work).InvokeAsync(cancellationToken);

        public override ValueTask<DurableEncodedEffectReconciliation> ReconcileAsync(
            IServiceProvider services,
            DurableWorkExecutionContext work,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Idempotent role recipe test work does not reconcile.");
    }

    private sealed class RoleRecipePreparedWork(DurableEncodedPayload result) : DurablePreparedWork
    {
        public override ValueTask<DurableEncodedPayload> InvokeAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(result);
    }

    private static async Task<string> ReadRoleRecipeCatalogSnapshotAsync(NpgsqlDataSource dataSource)
    {
        await using var command = dataSource.CreateCommand(
            """
            WITH target_roles AS
            (
                SELECT oid, rolname
                FROM pg_catalog.pg_roles
                WHERE rolname IN
                    ('durable_dispatcher', 'durable_runtime', 'source_dispatcher', 'source_runtime')
            ),
            durable_schema AS
            (
                SELECT namespace.oid, namespace.nspacl, owner_role.rolname AS owner_name
                FROM pg_catalog.pg_namespace AS namespace
                JOIN pg_catalog.pg_roles AS owner_role ON owner_role.oid = namespace.nspowner
                WHERE namespace.nspname = 'appsurface_durable'
            ),
            relations AS
            (
                SELECT relation.oid, relation.relname, relation.relkind, relation.relacl,
                       owner_role.rolname AS owner_name
                FROM pg_catalog.pg_class AS relation
                JOIN pg_catalog.pg_namespace AS namespace ON namespace.oid = relation.relnamespace
                JOIN pg_catalog.pg_roles AS owner_role ON owner_role.oid = relation.relowner
                WHERE namespace.nspname = 'appsurface_durable'
                  AND relation.relkind IN ('r', 'p', 'v', 'm', 'f')
            ),
            sequences AS
            (
                SELECT sequence.oid, sequence.relname, sequence.relacl,
                       owner_role.rolname AS owner_name
                FROM pg_catalog.pg_class AS sequence
                JOIN pg_catalog.pg_namespace AS namespace ON namespace.oid = sequence.relnamespace
                JOIN pg_catalog.pg_roles AS owner_role ON owner_role.oid = sequence.relowner
                WHERE namespace.nspname = 'appsurface_durable' AND sequence.relkind = 'S'
            ),
            functions AS
            (
                SELECT routine.oid, routine.proname, routine.proacl,
                       pg_catalog.pg_get_function_identity_arguments(routine.oid) AS arguments,
                       owner_role.rolname AS owner_name
                FROM pg_catalog.pg_proc AS routine
                JOIN pg_catalog.pg_namespace AS namespace ON namespace.oid = routine.pronamespace
                JOIN pg_catalog.pg_roles AS owner_role ON owner_role.oid = routine.proowner
                WHERE namespace.nspname = 'appsurface_durable'
            )
            SELECT pg_catalog.md5(pg_catalog.jsonb_build_object(
                'schema',
                (
                    SELECT pg_catalog.jsonb_build_object(
                        'oid', durable_schema.oid,
                        'owner', durable_schema.owner_name,
                        'acl', CASE WHEN durable_schema.nspacl IS NULL THEN NULL ELSE coalesce((
                            SELECT pg_catalog.jsonb_agg(acl_item::text ORDER BY acl_item::text)
                            FROM pg_catalog.unnest(durable_schema.nspacl) AS acl_items(acl_item)
                        ), '[]'::jsonb) END,
                        'effective', coalesce((
                            SELECT pg_catalog.jsonb_agg(pg_catalog.jsonb_build_object(
                                'role', target_roles.rolname,
                                'usage', pg_catalog.has_schema_privilege(target_roles.oid, durable_schema.oid, 'USAGE'),
                                'create', pg_catalog.has_schema_privilege(target_roles.oid, durable_schema.oid, 'CREATE'),
                                'usage_grant_option', pg_catalog.has_schema_privilege(target_roles.oid, durable_schema.oid, 'USAGE WITH GRANT OPTION'),
                                'create_grant_option', pg_catalog.has_schema_privilege(target_roles.oid, durable_schema.oid, 'CREATE WITH GRANT OPTION')
                            ) ORDER BY target_roles.rolname)
                            FROM target_roles
                        ), '[]'::jsonb)
                    )
                    FROM durable_schema
                ),
                'relations', coalesce((
                    SELECT pg_catalog.jsonb_agg(pg_catalog.jsonb_build_object(
                        'oid', relations.oid,
                        'name', relations.relname,
                        'kind', relations.relkind,
                        'owner', relations.owner_name,
                        'acl', CASE WHEN relations.relacl IS NULL THEN NULL ELSE coalesce((
                            SELECT pg_catalog.jsonb_agg(acl_item::text ORDER BY acl_item::text)
                            FROM pg_catalog.unnest(relations.relacl) AS acl_items(acl_item)
                        ), '[]'::jsonb) END,
                        'effective', coalesce((
                            SELECT pg_catalog.jsonb_agg(pg_catalog.jsonb_build_object(
                                'role', target_roles.rolname,
                                'select', pg_catalog.has_table_privilege(target_roles.oid, relations.oid, 'SELECT'),
                                'insert', pg_catalog.has_table_privilege(target_roles.oid, relations.oid, 'INSERT'),
                                'update', pg_catalog.has_table_privilege(target_roles.oid, relations.oid, 'UPDATE'),
                                'delete', pg_catalog.has_table_privilege(target_roles.oid, relations.oid, 'DELETE'),
                                'truncate', pg_catalog.has_table_privilege(target_roles.oid, relations.oid, 'TRUNCATE'),
                                'references', pg_catalog.has_table_privilege(target_roles.oid, relations.oid, 'REFERENCES'),
                                'trigger', pg_catalog.has_table_privilege(target_roles.oid, relations.oid, 'TRIGGER'),
                                'select_grant_option', pg_catalog.has_table_privilege(target_roles.oid, relations.oid, 'SELECT WITH GRANT OPTION'),
                                'insert_grant_option', pg_catalog.has_table_privilege(target_roles.oid, relations.oid, 'INSERT WITH GRANT OPTION'),
                                'update_grant_option', pg_catalog.has_table_privilege(target_roles.oid, relations.oid, 'UPDATE WITH GRANT OPTION'),
                                'delete_grant_option', pg_catalog.has_table_privilege(target_roles.oid, relations.oid, 'DELETE WITH GRANT OPTION'),
                                'truncate_grant_option', pg_catalog.has_table_privilege(target_roles.oid, relations.oid, 'TRUNCATE WITH GRANT OPTION'),
                                'references_grant_option', pg_catalog.has_table_privilege(target_roles.oid, relations.oid, 'REFERENCES WITH GRANT OPTION'),
                                'trigger_grant_option', pg_catalog.has_table_privilege(target_roles.oid, relations.oid, 'TRIGGER WITH GRANT OPTION')
                            ) ORDER BY target_roles.rolname)
                            FROM target_roles
                        ), '[]'::jsonb)
                    ) ORDER BY relations.relname)
                    FROM relations
                ), '[]'::jsonb),
                'columns', coalesce((
                    SELECT pg_catalog.jsonb_agg(pg_catalog.jsonb_build_object(
                        'relation_oid', relation.oid,
                        'relation', relation.relname,
                        'column', attribute.attname,
                        'acl', CASE WHEN attribute.attacl IS NULL THEN NULL ELSE coalesce((
                            SELECT pg_catalog.jsonb_agg(acl_item::text ORDER BY acl_item::text)
                            FROM pg_catalog.unnest(attribute.attacl) AS acl_items(acl_item)
                        ), '[]'::jsonb) END,
                        'effective', coalesce((
                            SELECT pg_catalog.jsonb_agg(pg_catalog.jsonb_build_object(
                                'role', target_roles.rolname,
                                'select', pg_catalog.has_column_privilege(target_roles.oid, relation.oid, attribute.attnum, 'SELECT'),
                                'insert', pg_catalog.has_column_privilege(target_roles.oid, relation.oid, attribute.attnum, 'INSERT'),
                                'update', pg_catalog.has_column_privilege(target_roles.oid, relation.oid, attribute.attnum, 'UPDATE'),
                                'references', pg_catalog.has_column_privilege(target_roles.oid, relation.oid, attribute.attnum, 'REFERENCES'),
                                'select_grant_option', pg_catalog.has_column_privilege(target_roles.oid, relation.oid, attribute.attnum, 'SELECT WITH GRANT OPTION'),
                                'insert_grant_option', pg_catalog.has_column_privilege(target_roles.oid, relation.oid, attribute.attnum, 'INSERT WITH GRANT OPTION'),
                                'update_grant_option', pg_catalog.has_column_privilege(target_roles.oid, relation.oid, attribute.attnum, 'UPDATE WITH GRANT OPTION'),
                                'references_grant_option', pg_catalog.has_column_privilege(target_roles.oid, relation.oid, attribute.attnum, 'REFERENCES WITH GRANT OPTION')
                            ) ORDER BY target_roles.rolname)
                            FROM target_roles
                        ), '[]'::jsonb)
                    ) ORDER BY relation.relname, attribute.attnum)
                    FROM pg_catalog.pg_attribute AS attribute
                    JOIN relations AS relation ON relation.oid = attribute.attrelid
                    WHERE attribute.attnum > 0 AND NOT attribute.attisdropped
                ), '[]'::jsonb),
                'sequences', coalesce((
                    SELECT pg_catalog.jsonb_agg(pg_catalog.jsonb_build_object(
                        'oid', sequences.oid,
                        'name', sequences.relname,
                        'owner', sequences.owner_name,
                        'acl', CASE WHEN sequences.relacl IS NULL THEN NULL ELSE coalesce((
                            SELECT pg_catalog.jsonb_agg(acl_item::text ORDER BY acl_item::text)
                            FROM pg_catalog.unnest(sequences.relacl) AS acl_items(acl_item)
                        ), '[]'::jsonb) END,
                        'effective', coalesce((
                            SELECT pg_catalog.jsonb_agg(pg_catalog.jsonb_build_object(
                                'role', target_roles.rolname,
                                'usage', pg_catalog.has_sequence_privilege(target_roles.oid, sequences.oid, 'USAGE'),
                                'select', pg_catalog.has_sequence_privilege(target_roles.oid, sequences.oid, 'SELECT'),
                                'update', pg_catalog.has_sequence_privilege(target_roles.oid, sequences.oid, 'UPDATE'),
                                'usage_grant_option', pg_catalog.has_sequence_privilege(target_roles.oid, sequences.oid, 'USAGE WITH GRANT OPTION'),
                                'select_grant_option', pg_catalog.has_sequence_privilege(target_roles.oid, sequences.oid, 'SELECT WITH GRANT OPTION'),
                                'update_grant_option', pg_catalog.has_sequence_privilege(target_roles.oid, sequences.oid, 'UPDATE WITH GRANT OPTION')
                            ) ORDER BY target_roles.rolname)
                            FROM target_roles
                        ), '[]'::jsonb)
                    ) ORDER BY sequences.relname)
                    FROM sequences
                ), '[]'::jsonb),
                'functions', coalesce((
                    SELECT pg_catalog.jsonb_agg(pg_catalog.jsonb_build_object(
                        'oid', functions.oid,
                        'name', functions.proname,
                        'arguments', functions.arguments,
                        'owner', functions.owner_name,
                        'acl', CASE WHEN functions.proacl IS NULL THEN NULL ELSE coalesce((
                            SELECT pg_catalog.jsonb_agg(acl_item::text ORDER BY acl_item::text)
                            FROM pg_catalog.unnest(functions.proacl) AS acl_items(acl_item)
                        ), '[]'::jsonb) END,
                        'effective', coalesce((
                            SELECT pg_catalog.jsonb_agg(pg_catalog.jsonb_build_object(
                                'role', target_roles.rolname,
                                'execute', pg_catalog.has_function_privilege(target_roles.oid, functions.oid, 'EXECUTE'),
                                'execute_grant_option', pg_catalog.has_function_privilege(target_roles.oid, functions.oid, 'EXECUTE WITH GRANT OPTION')
                            ) ORDER BY target_roles.rolname)
                            FROM target_roles
                        ), '[]'::jsonb)
                    ) ORDER BY functions.proname, functions.arguments)
                    FROM functions
                ), '[]'::jsonb),
                'policies', coalesce((
                    SELECT pg_catalog.jsonb_agg(pg_catalog.jsonb_build_object(
                        'oid', policy.oid,
                        'relation_oid', policy.polrelid,
                        'name', policy.polname,
                        'command', policy.polcmd,
                        'permissive', policy.polpermissive,
                        'roles', policy.polroles::text,
                        'using', pg_catalog.pg_get_expr(policy.polqual, policy.polrelid),
                        'check', pg_catalog.pg_get_expr(policy.polwithcheck, policy.polrelid)
                    ) ORDER BY policy.polrelid, policy.polname)
                    FROM pg_catalog.pg_policy AS policy
                    JOIN pg_catalog.pg_class AS relation ON relation.oid = policy.polrelid
                    JOIN pg_catalog.pg_namespace AS namespace ON namespace.oid = relation.relnamespace
                    WHERE namespace.nspname = 'appsurface_durable'
                ), '[]'::jsonb)
            )::text);
            """);
        return (string)(await command.ExecuteScalarAsync())!;
    }

    [Fact]
    public async Task RenamedMigrationHistory_FailsClosed()
    {
        await using var database = await PostgreSqlIntegrationTestDatabase.TryCreateAsync();
        var manager = new PostgreSqlDurableRuntimeSchemaManager(database.DataSource);
        await manager.ApplyAsync();
        await ExecuteNonQueryAsync(
            database.DataSource,
            "UPDATE appsurface_durable.schema_migration SET name = 'renamed' WHERE version = 1;");

        var status = await manager.GetStatusAsync();

        Assert.Equal(DurableRuntimeSchemaCompatibility.Inconsistent, status.Compatibility);
        Assert.Contains("does not match", status.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NonContiguousMigrationHistory_FailsClosed()
    {
        await using var database = await PostgreSqlIntegrationTestDatabase.TryCreateAsync();
        var manager = new PostgreSqlDurableRuntimeSchemaManager(database.DataSource);
        await manager.ApplyAsync();
        await ExecuteNonQueryAsync(
            database.DataSource,
            "DELETE FROM appsurface_durable.schema_migration WHERE version = 1;");

        var status = await manager.GetStatusAsync();
        var exception = await Assert.ThrowsAsync<DurableRuntimeSchemaException>(async () =>
            await manager.ValidateAsync());

        Assert.Equal(DurableRuntimeSchemaCompatibility.Inconsistent, status.Compatibility);
        Assert.Contains("not contiguous at version 1", status.Problem, StringComparison.Ordinal);
        Assert.Equal(status.Problem, exception.Status.Problem);
    }

    [Fact]
    public async Task SchemaStatus_ClassifiesIncompleteInvalidUpgradeAndUnsupportedStores()
    {
        await using var database = await PostgreSqlIntegrationTestDatabase.TryCreateAsync();
        var manager = new PostgreSqlDurableRuntimeSchemaManager(database.DataSource);

        await ExecuteNonQueryAsync(database.DataSource, "CREATE SCHEMA appsurface_durable;");
        var incomplete = await manager.GetStatusAsync();
        Assert.Equal(DurableRuntimeSchemaCompatibility.Inconsistent, incomplete.Compatibility);
        Assert.Contains("incomplete", incomplete.Problem, StringComparison.Ordinal);
        var incompleteApply = await Assert.ThrowsAsync<DurableRuntimeSchemaException>(
            async () => await manager.ApplyAsync());
        Assert.Equal(DurableRuntimeSchemaCompatibility.Inconsistent, incompleteApply.Status.Compatibility);

        await ExecuteNonQueryAsync(database.DataSource, "DROP SCHEMA appsurface_durable CASCADE;");
        await manager.ApplyAsync();

        await ExecuteNonQueryAsync(
            database.DataSource,
            "UPDATE appsurface_durable.store_metadata SET schema_version = 1 WHERE singleton;");
        var invalid = await manager.GetStatusAsync();
        Assert.Equal(DurableRuntimeSchemaCompatibility.Inconsistent, invalid.Compatibility);
        Assert.Contains("invalid", invalid.Problem, StringComparison.Ordinal);
        var invalidApply = await Assert.ThrowsAsync<DurableRuntimeSchemaException>(
            async () => await manager.ApplyAsync());
        Assert.Equal(DurableRuntimeSchemaCompatibility.Inconsistent, invalidApply.Status.Compatibility);

        await ExecuteNonQueryAsync(
            database.DataSource,
            """
           UPDATE appsurface_durable.store_metadata
           SET schema_version = 12,
               minimum_reader_version = 1,
               maximum_reader_version = 1,
               minimum_writer_version = 1,
               maximum_writer_version = 1
           WHERE singleton;
           """);
        var unsupported = await manager.GetStatusAsync();
        Assert.Equal(DurableRuntimeSchemaCompatibility.StoreTooNew, unsupported.Compatibility);
        Assert.Equal(1, unsupported.MaximumReaderVersion);
        Assert.Equal(1, unsupported.MaximumWriterVersion);
        var unsupportedValidation = await Assert.ThrowsAsync<DurableRuntimeSchemaException>(
            async () => await manager.ValidateAsync());
        Assert.Equal(DurableRuntimeSchemaCompatibility.StoreTooNew, unsupportedValidation.Status.Compatibility);
        var unsupportedApply = await Assert.ThrowsAsync<DurableRuntimeSchemaException>(
            async () => await manager.ApplyAsync());
        Assert.Equal(DurableRuntimeSchemaCompatibility.StoreTooNew, unsupportedApply.Status.Compatibility);

        await ExecuteNonQueryAsync(
            database.DataSource,
            """
           DELETE FROM appsurface_durable.schema_migration WHERE version IN (3, 4, 5, 6, 7, 8, 9, 10, 11, 12);
           UPDATE appsurface_durable.store_metadata
           SET schema_version = 2,
               minimum_reader_version = 1,
               maximum_reader_version = 2,
               minimum_writer_version = 1,
               maximum_writer_version = 2
           WHERE singleton;
           """);
        var upgrade = await manager.GetStatusAsync();
        Assert.Equal(DurableRuntimeSchemaCompatibility.UpgradeRequired, upgrade.Compatibility);
        Assert.Equal([1, 2], upgrade.AppliedVersions);
        Assert.Equal([3, 4, 5, 6, 7, 8, 9, 10, 11, 12], upgrade.PendingVersions);
        var upgradeValidation = await Assert.ThrowsAsync<DurableRuntimeSchemaException>(
            async () => await manager.ValidateAsync());
        Assert.Equal(DurableRuntimeSchemaCompatibility.UpgradeRequired, upgradeValidation.Status.Compatibility);

        await ExecuteNonQueryAsync(database.DataSource, "DELETE FROM appsurface_durable.store_metadata WHERE singleton;");
        var missingMetadata = await manager.GetStatusAsync();
        Assert.Equal(DurableRuntimeSchemaCompatibility.Inconsistent, missingMetadata.Compatibility);
        Assert.Contains("metadata is missing", missingMetadata.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConcurrentApply_SerializesAndRecordsEachMigrationOnce()
    {
        await using var database = await PostgreSqlIntegrationTestDatabase.TryCreateAsync();
        var first = new PostgreSqlDurableRuntimeSchemaManager(database.DataSource);
        var second = new PostgreSqlDurableRuntimeSchemaManager(database.DataSource);

        var results = await Task.WhenAll(first.ApplyAsync().AsTask(), second.ApplyAsync().AsTask())
            .WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12], results.SelectMany(result => result.AppliedVersions).Order().ToArray());
        Assert.Contains(results, result => result.AppliedVersions.SequenceEqual([1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12]));
        Assert.Contains(results, result => result.AppliedVersions.Count == 0);
        await using var count = database.DataSource.CreateCommand(
            "SELECT count(*) FROM appsurface_durable.schema_migration;");
        Assert.Equal(12, (long)(await count.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task SchemaStatus_WaitsForTheMigrationFenceBeforeReadingAConsistentGeneration()
    {
        await using var database = await PostgreSqlIntegrationTestDatabase.TryCreateAsync();
        var initialManager = new PostgreSqlDurableRuntimeSchemaManager(database.DataSource);
        await initialManager.ApplyAsync();
        await using var blocker = await database.DataSource.OpenConnectionAsync();
        await using (var acquire = new NpgsqlCommand("SELECT pg_advisory_lock(@lock_id);", blocker))
        {
            acquire.Parameters.AddWithValue("lock_id", MigrationAdvisoryLock);
            await acquire.ExecuteNonQueryAsync();
        }

        var applicationName = $"schema-status-fence-{Guid.NewGuid():N}";
        var statusConnection = new NpgsqlConnectionStringBuilder(database.ConnectionString)
        {
            ApplicationName = applicationName,
        };
        await using var statusDataSource = NpgsqlDataSource.Create(statusConnection.ConnectionString);
        var manager = new PostgreSqlDurableRuntimeSchemaManager(statusDataSource);
        var statusTask = manager.GetStatusAsync().AsTask();
        _ = await WaitForBackendAsync(database.DataSource, applicationName);
        Assert.False(statusTask.IsCompleted);

        await using (var release = new NpgsqlCommand("SELECT pg_advisory_unlock(@lock_id);", blocker))
        {
            release.Parameters.AddWithValue("lock_id", MigrationAdvisoryLock);
            await release.ExecuteNonQueryAsync();
        }

        var status = await statusTask.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(status.IsCompatible);
        Assert.Equal(12, status.InstalledVersion);
        Assert.Equal(12, status.RequiredVersion);
    }

    [Fact]
    public async Task ApplyCancellationWhileWaitingForLock_DoesNotLeakLockAndCanRetry()
    {
        await using var database = await PostgreSqlIntegrationTestDatabase.TryCreateAsync();
        await using var blocker = await database.DataSource.OpenConnectionAsync();
        await using (var acquire = new NpgsqlCommand("SELECT pg_advisory_lock(@lock_id);", blocker))
        {
            acquire.Parameters.AddWithValue("lock_id", MigrationAdvisoryLock);
            await acquire.ExecuteNonQueryAsync();
        }

        var manager = new PostgreSqlDurableRuntimeSchemaManager(database.DataSource);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await manager.ApplyAsync(cancellation.Token));

        await using (var release = new NpgsqlCommand("SELECT pg_advisory_unlock(@lock_id);", blocker))
        {
            release.Parameters.AddWithValue("lock_id", MigrationAdvisoryLock);
            await release.ExecuteNonQueryAsync();
        }

        var applied = await manager.ApplyAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12], applied.AppliedVersions);
    }

    [Fact]
    public async Task ApplyLockContentionTimesOutWithActionableDiagnosticsAndCanRetry()
    {
        await using var database = await PostgreSqlIntegrationTestDatabase.TryCreateAsync();
        await using var blocker = await database.DataSource.OpenConnectionAsync();
        await using (var acquire = new NpgsqlCommand("SELECT pg_advisory_lock(@lock_id);", blocker))
        {
            acquire.Parameters.AddWithValue("lock_id", MigrationAdvisoryLock);
            await acquire.ExecuteNonQueryAsync();
        }

        var manager = new PostgreSqlDurableRuntimeSchemaManager(
            database.DataSource,
            DurablePostgreSqlMigrationCatalog.Load(),
            migrationLockAcquireTimeout: TimeSpan.FromMilliseconds(250),
            sampleMigrationLockRetryDelayMilliseconds: () => 100);
        var exception = await Assert.ThrowsAsync<TimeoutException>(async () => await manager.ApplyAsync());

        Assert.Contains("Timed out after 0.25 seconds", exception.Message, StringComparison.Ordinal);
        Assert.Contains("migration advisory lock", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("pg_stat_activity", exception.Message, StringComparison.Ordinal);

        await using (var release = new NpgsqlCommand("SELECT pg_advisory_unlock(@lock_id);", blocker))
        {
            release.Parameters.AddWithValue("lock_id", MigrationAdvisoryLock);
            Assert.True((bool)(await release.ExecuteScalarAsync())!);
        }

        var applied = await manager.ApplyAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12], applied.AppliedVersions);
    }

    [Fact]
    public async Task ApplyLockContention_RejectsOutOfRangeRetryJitterAndCanRetry()
    {
        await using var database = await PostgreSqlIntegrationTestDatabase.TryCreateAsync();
        await using var blocker = await database.DataSource.OpenConnectionAsync();
        await using (var acquire = new NpgsqlCommand("SELECT pg_advisory_lock(@lock_id);", blocker))
        {
            acquire.Parameters.AddWithValue("lock_id", MigrationAdvisoryLock);
            await acquire.ExecuteNonQueryAsync();
        }

        var manager = new PostgreSqlDurableRuntimeSchemaManager(
            database.DataSource,
            DurablePostgreSqlMigrationCatalog.Load(),
            migrationLockAcquireTimeout: TimeSpan.FromSeconds(2),
            sampleMigrationLockRetryDelayMilliseconds: () => 74);
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () => await manager.ApplyAsync());

        Assert.Contains("jitter sampler returned a value outside the supported range", exception.Message, StringComparison.Ordinal);

        await using (var release = new NpgsqlCommand("SELECT pg_advisory_unlock(@lock_id);", blocker))
        {
            release.Parameters.AddWithValue("lock_id", MigrationAdvisoryLock);
            Assert.True((bool)(await release.ExecuteScalarAsync())!);
        }

        var applied = await manager.ApplyAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12], applied.AppliedVersions);
    }

    [Fact]
    public async Task GeneratedScriptLockContentionTimesOutBeforeMigrationAndCanRetry()
    {
        await using var database = await PostgreSqlIntegrationTestDatabase.TryCreateAsync();
        await using var blocker = await database.DataSource.OpenConnectionAsync();
        await using (var acquire = new NpgsqlCommand("SELECT pg_advisory_lock(@lock_id);", blocker))
        {
            acquire.Parameters.AddWithValue("lock_id", MigrationAdvisoryLock);
            await acquire.ExecuteNonQueryAsync();
        }

        var manager = new PostgreSqlDurableRuntimeSchemaManager(
            database.DataSource,
            DurablePostgreSqlMigrationCatalog.Load(),
            migrationLockAcquireTimeout: TimeSpan.FromMilliseconds(250),
            sampleMigrationLockRetryDelayMilliseconds: () => 100);
        var script = manager.GenerateScript();
        Assert.Contains("interval '0.25 seconds'", script, StringComparison.Ordinal);
        Assert.Contains("pg_sleep(LEAST(", script, StringComparison.Ordinal);
        Assert.Contains("v_retry_delay_ms / 1000.0", script, StringComparison.Ordinal);

        await using (var blockedConnection = await database.DataSource.OpenConnectionAsync())
        await using (var blockedCommand = new NpgsqlCommand(script, blockedConnection))
        {
            var exception = await Assert.ThrowsAsync<PostgresException>(
                async () => await blockedCommand.ExecuteNonQueryAsync());
            Assert.Equal(LockNotAvailableSqlState, exception.SqlState);
            Assert.Contains("Timed out after 0.25 seconds", exception.MessageText, StringComparison.Ordinal);
            Assert.Contains("migration advisory lock", exception.MessageText, StringComparison.Ordinal);
        }

        await using (var schemaCheck = database.DataSource.CreateCommand(
            "SELECT to_regnamespace('appsurface_durable') IS NULL;"))
        {
            Assert.True((bool)(await schemaCheck.ExecuteScalarAsync())!);
        }

        await using (var release = new NpgsqlCommand("SELECT pg_advisory_unlock(@lock_id);", blocker))
        {
            release.Parameters.AddWithValue("lock_id", MigrationAdvisoryLock);
            Assert.True((bool)(await release.ExecuteScalarAsync())!);
        }

        await using var retryConnection = await database.DataSource.OpenConnectionAsync();
        await using var retryCommand = new NpgsqlCommand(script, retryConnection);
        await retryCommand.ExecuteNonQueryAsync();

        var status = await manager.GetStatusAsync();
        Assert.True(status.IsCompatible);
        Assert.Equal(12, status.InstalledVersion);
    }

    [Fact]
    public async Task EpochActivation_WaitsForTheSchemaAdvisoryLock()
    {
        await using var database = await PostgreSqlIntegrationTestDatabase.TryCreateAsync();
        var manager = new PostgreSqlDurableRuntimeSchemaManager(database.DataSource);
        await manager.ApplyAsync();
        await using var blocker = await database.DataSource.OpenConnectionAsync();
        await using (var acquire = new NpgsqlCommand("SELECT pg_advisory_lock(@lock_id);", blocker))
        {
            acquire.Parameters.AddWithValue("lock_id", MigrationAdvisoryLock);
            await acquire.ExecuteNonQueryAsync();
        }

        var epoch = Guid.NewGuid();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await manager.InitializeRuntimeEpochAsync(epoch, "tests", "initial", cancellation.Token));
        await using (var release = new NpgsqlCommand("SELECT pg_advisory_unlock(@lock_id);", blocker))
        {
            release.Parameters.AddWithValue("lock_id", MigrationAdvisoryLock);
            await release.ExecuteNonQueryAsync();
        }

        var activated = await manager.InitializeRuntimeEpochAsync(epoch, "tests", "initial");
        Assert.Equal(epoch, activated.ActiveEpoch);
    }

    [Fact]
    public async Task ApplyConnectionLossDuringBoundedLockPolling_CanRecoverOnANewSession()
    {
        await using var database = await PostgreSqlIntegrationTestDatabase.TryCreateAsync();
        await using var blocker = await database.DataSource.OpenConnectionAsync();
        await using (var acquire = new NpgsqlCommand("SELECT pg_advisory_lock(@lock_id);", blocker))
        {
            acquire.Parameters.AddWithValue("lock_id", MigrationAdvisoryLock);
            await acquire.ExecuteNonQueryAsync();
        }

        var applicationName = $"slice3-loss-{Guid.NewGuid():N}";
        var managerConnection = new NpgsqlConnectionStringBuilder(database.ConnectionString)
        {
            ApplicationName = applicationName,
        };
        await using var managerDataSource = NpgsqlDataSource.Create(managerConnection.ConnectionString);
        var manager = new PostgreSqlDurableRuntimeSchemaManager(managerDataSource);
        var apply = manager.ApplyAsync().AsTask();
        var backendPid = await WaitForBackendByApplicationNameAsync(database.DataSource, applicationName);
        await using (var terminate = database.DataSource.CreateCommand("SELECT pg_terminate_backend(@pid);"))
        {
            terminate.Parameters.AddWithValue("pid", backendPid);
            Assert.True((bool)(await terminate.ExecuteScalarAsync())!);
        }

        await Assert.ThrowsAnyAsync<NpgsqlException>(async () =>
            await apply.WaitAsync(TimeSpan.FromSeconds(30)));
        await using (var release = new NpgsqlCommand("SELECT pg_advisory_unlock(@lock_id);", blocker))
        {
            release.Parameters.AddWithValue("lock_id", MigrationAdvisoryLock);
            await release.ExecuteNonQueryAsync();
        }

        var applied = await manager.ApplyAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12], applied.AppliedVersions);
    }

    [Fact]
    public async Task ApplyConnectionLossAfterAcquiringLock_PreservesFailureAndCanRetry()
    {
        await using var database = await PostgreSqlIntegrationTestDatabase.TryCreateAsync();
        var initialManager = new PostgreSqlDurableRuntimeSchemaManager(database.DataSource);
        await initialManager.ApplyAsync();
        await using var blocker = await database.DataSource.OpenConnectionAsync();
        await using var blockerTransaction = await blocker.BeginTransactionAsync();
        await using (var lockTable = new NpgsqlCommand(
            "LOCK TABLE appsurface_durable.schema_migration IN ACCESS EXCLUSIVE MODE;",
            blocker,
            blockerTransaction))
        {
            await lockTable.ExecuteNonQueryAsync();
        }

        var applicationName = $"slice3-post-lock-loss-{Guid.NewGuid():N}";
        var managerConnection = new NpgsqlConnectionStringBuilder(database.ConnectionString)
        {
            ApplicationName = applicationName,
        };
        await using var managerDataSource = NpgsqlDataSource.Create(managerConnection.ConnectionString);
        var manager = new PostgreSqlDurableRuntimeSchemaManager(managerDataSource);
        var apply = manager.ApplyAsync().AsTask();
        var backendPid = await WaitForBackendAsync(database.DataSource, applicationName, "relation");
        await using (var terminate = database.DataSource.CreateCommand("SELECT pg_terminate_backend(@pid);"))
        {
            terminate.Parameters.AddWithValue("pid", backendPid);
            Assert.True((bool)(await terminate.ExecuteScalarAsync())!);
        }

        await Assert.ThrowsAnyAsync<NpgsqlException>(async () =>
            await apply.WaitAsync(TimeSpan.FromSeconds(30)));
        await blockerTransaction.RollbackAsync();

        var retried = await manager.ApplyAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Empty(retried.AppliedVersions);
    }

    [Fact]
    public async Task RoleIdentifierFormatting_RoundTripsExactHostileNames()
    {
        await using var database = await PostgreSqlIntegrationTestDatabase.TryCreateAsync();
        var roleNames = new[]
        {
            $"Durable Mixed {Guid.NewGuid():N}",
            $"durable-role.{Guid.NewGuid():N}",
            $"durable\"quote-{Guid.NewGuid():N}",
            $"durable\";drop role x;--{Guid.NewGuid():N}",
        };

        foreach (var roleName in roleNames)
        {
            await using var format = database.DataSource.CreateCommand("SELECT format('%I', @role_name);");
            format.Parameters.AddWithValue("role_name", roleName);
            var identifier = (string)(await format.ExecuteScalarAsync())!;
            await using var create = database.DataSource.CreateCommand($"CREATE ROLE {identifier};");
            await create.ExecuteNonQueryAsync();
            try
            {
                await using var exists = database.DataSource.CreateCommand(
                    "SELECT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = @role_name);");
                exists.Parameters.AddWithValue("role_name", roleName);
                Assert.True((bool)(await exists.ExecuteScalarAsync())!);
            }
            finally
            {
                await using var drop = database.DataSource.CreateCommand($"DROP ROLE {identifier};");
                await drop.ExecuteNonQueryAsync();
            }
        }
    }

    private static ValueTask<int> WaitForBackendAsync(NpgsqlDataSource dataSource, string applicationName)
        => WaitForBackendAsync(dataSource, applicationName, "advisory");

    private static async Task<byte[]> PackagedRoleRecipeAsync(string repositoryRoot, Action<string> report)
    {
        var projectPath = TestPathUtils.PathUnder(
            repositoryRoot,
            "Durable/ForgeTrust.AppSurface.Durable.PostgreSql/ForgeTrust.AppSurface.Durable.PostgreSql.csproj");
        var canonicalRecipePath = TestPathUtils.PathUnder(repositoryRoot, "Durable/configure-postgresql-roles.sql");
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent?.Name ?? "Debug";
        var packageDirectory = Path.Combine(Path.GetTempPath(), $"appsurface-role-recipe-{Guid.NewGuid():N}");
        Directory.CreateDirectory(packageDirectory);
        try
        {
            report("RoleRecipe package stage: starting dotnet pack (60-second timeout, single MSBuild node).");
            var startInfo = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = repositoryRoot,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            startInfo.ArgumentList.Add("pack");
            startInfo.ArgumentList.Add(projectPath);
            startInfo.ArgumentList.Add("--no-build");
            startInfo.ArgumentList.Add("--no-restore");
            startInfo.ArgumentList.Add("--verbosity");
            startInfo.ArgumentList.Add("minimal");
            startInfo.ArgumentList.Add("-m:1");
            startInfo.ArgumentList.Add("-nr:false");
            startInfo.ArgumentList.Add("--configuration");
            startInfo.ArgumentList.Add(configuration);
            startInfo.ArgumentList.Add("--output");
            startInfo.ArgumentList.Add(packageDirectory);
            startInfo.ArgumentList.Add("-p:PackageVersion=0.0.0-role-pairs-test");

            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Could not start dotnet pack for the PostgreSQL provider.");
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                report("RoleRecipe package stage: dotnet pack timed out; terminating its process tree.");
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                    // The process exited between timeout observation and termination.
                }

                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                var timedOutOutput = await stdout.WaitAsync(TimeSpan.FromSeconds(10));
                var timedOutError = await stderr.WaitAsync(TimeSpan.FromSeconds(10));
                throw new TimeoutException(
                    $"dotnet pack exceeded 60 seconds. stdout: {timedOutOutput} stderr: {timedOutError}");
            }

            var output = await stdout;
            var error = await stderr;
            Assert.True(
                process.ExitCode == 0,
                $"Could not pack the PostgreSQL provider. stdout: {output} stderr: {error}");

            var packagePath = Assert.Single(Directory.GetFiles(packageDirectory, "*.nupkg"));
            report($"RoleRecipe package stage: pack exited successfully; extracting {Path.GetFileName(packagePath)}.");
            using var package = ZipFile.OpenRead(packagePath);
            var entry = package.GetEntry("contentFiles/any/any/configure-postgresql-roles.sql");
            Assert.NotNull(entry);
            await using var content = entry!.Open();
            using var recipe = new MemoryStream();
            await content.CopyToAsync(recipe);
            var packagedBytes = recipe.ToArray();
            Assert.Equal(await File.ReadAllBytesAsync(canonicalRecipePath), packagedBytes);
            report($"RoleRecipe package stage: extracted {packagedBytes.Length} byte-identical recipe bytes.");
            return packagedBytes;
        }
        finally
        {
            Directory.Delete(packageDirectory, recursive: true);
        }
    }

    private static async Task StartRoleRecipeContainerAsync(PostgreSqlContainer container, Action<string> report)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        try
        {
            await container.StartAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            report("RoleRecipe container stage: PostgreSQL startup exceeded 90 seconds.");
            throw new TimeoutException("The RoleRecipe PostgreSQL container did not start within 90 seconds.");
        }
    }

    private static async ValueTask<int> WaitForBackendByApplicationNameAsync(
        NpgsqlDataSource dataSource,
        string applicationName)
    {
        for (var attempt = 0; attempt < 50; attempt++)
        {
            await using var command = dataSource.CreateCommand(
                "SELECT pid FROM pg_catalog.pg_stat_activity WHERE application_name = @application_name LIMIT 1;");
            command.Parameters.AddWithValue("application_name", applicationName);
            if (await command.ExecuteScalarAsync() is int backendPid)
            {
                return backendPid;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100));
        }

        throw new TimeoutException("The migration session did not become visible while polling for the advisory lock.");
    }

    private static async ValueTask AssertDueDispatchHealthAsync(
        NpgsqlConnection connection,
        int surfaces,
        long expectedDueCount)
    {
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT health.due_count,
                   EXISTS
                   (
                       SELECT 1
                       FROM pg_catalog.pg_proc AS routine
                       JOIN pg_catalog.pg_namespace AS namespace ON namespace.oid = routine.pronamespace
                       JOIN pg_catalog.pg_roles AS owner_role ON owner_role.oid = routine.proowner
                       WHERE namespace.nspname = 'appsurface_durable'
                         AND routine.oid = 'appsurface_durable.runtime_due_dispatch_health(integer)'::pg_catalog.regprocedure
                         AND owner_role.rolname = 'durable_owner'
                   ) AS owned_by_migration_owner
            FROM appsurface_durable.runtime_due_dispatch_health(@surfaces) AS health;
            """;
        command.Parameters.AddWithValue("surfaces", surfaces);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(expectedDueCount, reader.GetInt64(0));
        Assert.True(reader.GetBoolean(1));
        Assert.False(await reader.ReadAsync());
    }

    private static Task<DotNet.Testcontainers.Containers.ExecResult> RunRoleRecipeAsync(
        PostgreSqlContainer container,
        string recipePath,
        string owner,
        string rolePairsJson,
        string retention = "durable_retention",
        bool forceFailure = false)
    {
        var arguments = new List<string>
        {
            "env",
            $"PGAPPNAME={RoleRecipeApplicationName}",
            "psql",
            "-U", RoleRecipeUsername,
            "-d", RoleRecipeDatabase,
            "-v", $"migration_owner_role={owner}",
            "-v", $"role_pairs_json={rolePairsJson}",
            "-v", $"retention_operator_role={retention}",
        };
        if (forceFailure)
        {
            arguments.AddRange(["-v", "role_recipe_test_force_failure=true"]);
        }

        arguments.AddRange(["-f", recipePath]);
        return container.ExecAsync(arguments);
    }

    private static string CreateRolePairsManifest(params (string Dispatcher, string Runtime, string Profile)[] pairs) =>
        JsonSerializer.Serialize(new
        {
            version = 1,
            pairs = pairs.Select(pair => new
            {
                dispatcher = pair.Dispatcher,
                runtime = pair.Runtime,
                dispatcher_profile = pair.Profile,
            }),
        });

    private static async ValueTask ExecuteNonQueryAsync(NpgsqlDataSource dataSource, string sql)
    {
        await using var command = dataSource.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }

    private static async ValueTask ExecuteNonQueryAsync(
        NpgsqlDataSource dataSource,
        string sql,
        params (string Name, object Value)[] parameters)
    {
        await using var command = dataSource.CreateCommand(sql);
        foreach (var parameter in parameters)
        {
            command.Parameters.AddWithValue(parameter.Name, parameter.Value);
        }

        await command.ExecuteNonQueryAsync();
    }

    private static async ValueTask<T> ExecuteScalarAsync<T>(
        NpgsqlDataSource dataSource,
        string sql,
        params (string Name, object Value)[] parameters)
    {
        await using var command = dataSource.CreateCommand(sql);
        foreach (var parameter in parameters)
        {
            command.Parameters.AddWithValue(parameter.Name, parameter.Value);
        }

        return (T)(await command.ExecuteScalarAsync())!;
    }

    private static async ValueTask<int> WaitForBackendAsync(
        NpgsqlDataSource dataSource,
        string applicationName,
        string waitEvent)
    {
        for (var attempt = 0; attempt < 50; attempt++)
        {
            await using var command = dataSource.CreateCommand(
                """
                SELECT pid
                FROM pg_catalog.pg_stat_activity
                WHERE application_name = @application_name
                  AND (wait_event = @wait_event OR wait_event_type = @wait_event)
                LIMIT 1;
                """);
            command.Parameters.AddWithValue("application_name", applicationName);
            command.Parameters.AddWithValue("wait_event", waitEvent);
            if (await command.ExecuteScalarAsync() is int backendPid)
            {
                return backendPid;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100));
        }

        throw new TimeoutException($"The migration session did not begin waiting for the {waitEvent} lock.");
    }

    private static async ValueTask<int> WaitForRoleRecipeLockPollingBackendAsync(
        NpgsqlDataSource dataSource,
        string applicationName)
    {
        for (var attempt = 0; attempt < 50; attempt++)
        {
            await using var command = dataSource.CreateCommand(
                """
                SELECT pid
                FROM pg_catalog.pg_stat_activity
                WHERE application_name = @application_name
                  AND state = 'active'
                  AND query LIKE '%pg_try_advisory_xact_lock%'
                LIMIT 1;
                """);
            command.Parameters.AddWithValue("application_name", applicationName);
            if (await command.ExecuteScalarAsync() is int backendPid)
            {
                return backendPid;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100));
        }

        throw new TimeoutException("The role-recipe session did not enter its advisory-lock polling block.");
    }
}
