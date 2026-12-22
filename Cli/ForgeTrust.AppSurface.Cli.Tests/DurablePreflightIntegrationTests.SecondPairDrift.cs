using ForgeTrust.AppSurface.Durable.PostgreSql;
using Npgsql;

namespace ForgeTrust.AppSurface.Cli.Tests;

public sealed partial class DurableSchemaPreflightIntegrationTests
{
    /// <summary>Groups the independent second-pair catalog drift cases into their own xUnit test class.</summary>
    /// <param name="catalog">Class-owned PostgreSQL seed used only by database-scoped mutations.</param>
    public sealed class SecondPairDriftTests(SecondPairCatalog catalog) : IClassFixture<SecondPairCatalog>
    {
        [Theory]
        [InlineData("ALTER ROLE preflight_runtime_b NOLOGIN", "runtime_role", true)]
        [InlineData("ALTER ROLE preflight_runtime_b SUPERUSER", "runtime_role", true)]
        [InlineData("ALTER ROLE preflight_runtime_b CREATEDB", "runtime_role", true)]
        [InlineData("ALTER ROLE preflight_runtime_b CREATEROLE", "runtime_role", true)]
        [InlineData("ALTER ROLE preflight_runtime_b REPLICATION", "runtime_role", true)]
        [InlineData("ALTER ROLE preflight_runtime_b BYPASSRLS", "runtime_role", true)]
        [InlineData("GRANT preflight_dispatcher_a TO preflight_runtime_b", "role_membership", true)]
        [InlineData("GRANT preflight_runtime_b TO preflight_dispatcher_a", "role_membership", true)]
        [InlineData("GRANT DELETE ON appsurface_durable.runtime_heartbeat TO preflight_runtime_b", "runtime_table_privileges", true)]
        [InlineData("GRANT TRUNCATE ON appsurface_durable.runtime_heartbeat TO preflight_runtime_b", "runtime_table_privileges", true)]
        [InlineData("GRANT DELETE ON appsurface_durable.runtime_heartbeat TO PUBLIC", "runtime_table_privileges", true)]
        [InlineData("GRANT TRUNCATE ON appsurface_durable.runtime_heartbeat TO PUBLIC", "runtime_table_privileges", true)]
        [InlineData("GRANT EXECUTE ON FUNCTION appsurface_durable.prune_runtime_heartbeats(interval,integer,text,uuid) TO PUBLIC", "function_acl", false)]
        [InlineData("GRANT EXECUTE ON FUNCTION appsurface_durable.prune_runtime_heartbeats(interval,integer,text,uuid) TO preflight_dispatcher_b", "function_acl", false)]
        [InlineData("GRANT EXECUTE ON FUNCTION appsurface_durable.prune_runtime_heartbeats(interval,integer,text,uuid) TO durable_retention", "function_acl", false)]
        [InlineData("GRANT EXECUTE ON FUNCTION appsurface_durable.prune_runtime_heartbeats(interval,integer,text,uuid) TO preflight_unrelated", "function_acl", false)]
        [InlineData("GRANT EXECUTE ON FUNCTION appsurface_durable.prune_runtime_heartbeats(interval,integer,text,uuid) TO preflight_runtime_b WITH GRANT OPTION", "function_acl", true)]
        [InlineData("REVOKE EXECUTE ON FUNCTION appsurface_durable.prune_runtime_heartbeats(interval,integer,text,uuid) FROM preflight_runtime_b", "function_acl", true)]
        [InlineData("ALTER TABLE appsurface_durable.runtime_heartbeat OWNER TO preflight_runtime_b", "runtime_ownership", true)]
        [InlineData("ALTER TABLE appsurface_durable.runtime_heartbeat DISABLE ROW LEVEL SECURITY", "forced_rls", false)]
        [InlineData("DROP POLICY flow_dispatch_runtime_scope_select ON appsurface_durable.flow_dispatch", "runtime_policy_set", false)]
        [InlineData("GRANT EXECUTE ON FUNCTION appsurface_durable.runtime_due_dispatch_health(integer) TO PUBLIC", "due_health_acl", false)]
        [InlineData("GRANT EXECUTE ON FUNCTION appsurface_durable.runtime_due_dispatch_health(integer) TO preflight_dispatcher_b", "due_health_acl", false)]
        [InlineData("GRANT EXECUTE ON FUNCTION appsurface_durable.runtime_due_dispatch_health(integer) TO durable_retention WITH GRANT OPTION", "due_health_acl", false)]
        [InlineData("GRANT EXECUTE ON FUNCTION appsurface_durable.runtime_due_dispatch_health(integer) TO preflight_runtime_b WITH GRANT OPTION", "due_health_acl", true)]
        [InlineData("REVOKE EXECUTE ON FUNCTION appsurface_durable.runtime_due_dispatch_health(integer) FROM preflight_runtime_b", "due_health_acl", true)]
        [InlineData("ALTER POLICY runtime_heartbeat_runtime_role ON appsurface_durable.runtime_heartbeat TO PUBLIC", "heartbeat_policies", false)]
        [InlineData("ALTER POLICY runtime_heartbeat_runtime_role ON appsurface_durable.runtime_heartbeat TO preflight_runtime_a, preflight_dispatcher_b", "heartbeat_policies", false)]
        [InlineData("ALTER POLICY runtime_heartbeat_runtime_role ON appsurface_durable.runtime_heartbeat TO preflight_runtime_a, durable_retention", "heartbeat_policies", false)]
        [InlineData("ALTER POLICY runtime_heartbeat_runtime_role ON appsurface_durable.runtime_heartbeat USING (false)", "heartbeat_policies", false)]
        [InlineData("ALTER POLICY runtime_heartbeat_runtime_role ON appsurface_durable.runtime_heartbeat WITH CHECK (false)", "heartbeat_policies", false)]
        [InlineData("DROP POLICY runtime_heartbeat_runtime_role ON appsurface_durable.runtime_heartbeat; CREATE POLICY runtime_heartbeat_runtime_role ON appsurface_durable.runtime_heartbeat AS RESTRICTIVE FOR ALL TO preflight_runtime_a, preflight_runtime_b USING (true) WITH CHECK (true)", "heartbeat_policies", false)]
        [InlineData("ALTER POLICY runtime_heartbeat_migration_owner ON appsurface_durable.runtime_heartbeat TO preflight_runtime_b", "heartbeat_policies", false)]
        [InlineData("ALTER POLICY flow_dispatch_runtime_scope_select ON appsurface_durable.flow_dispatch TO preflight_runtime_a", "runtime_policy_set", false)]
        [InlineData("ALTER POLICY schedule_dispatch_runtime_scope_select ON appsurface_durable.schedule_dispatch TO preflight_runtime_a", "runtime_policy_set", false)]
        [InlineData("ALTER POLICY schedule_dispatch_scope_update ON appsurface_durable.schedule_dispatch TO preflight_runtime_a", "runtime_policy_set", false)]
        [InlineData("ALTER POLICY flow_dispatch_runtime_scope_select ON appsurface_durable.flow_dispatch TO preflight_runtime_a, durable_retention", "runtime_policy_set", false)]
        [InlineData("DROP INDEX appsurface_durable.ix_runtime_heartbeat_retention", "retention_index", false)]
        [InlineData("ALTER FUNCTION appsurface_durable.prune_runtime_heartbeats(interval,integer,text,uuid) OWNER TO appsurface", "function_owner", false)]
        [InlineData("ALTER ROLE preflight_runtime_b RENAME TO preflight_runtime_b_missing", "role_resolution", false)]
        [InlineData("ALTER ROLE preflight_migration_owner RENAME TO preflight_migration_owner_missing", "role_resolution", false)]
        [InlineData("ALTER DATABASE appsurface_durable OWNER TO preflight_runtime_b", "runtime_ownership", true)]
        [InlineData("ALTER SCHEMA appsurface_durable OWNER TO preflight_runtime_b", "runtime_ownership", true)]
        [InlineData("CREATE SEQUENCE appsurface_durable.issue845_runtime_owned_sequence; ALTER SEQUENCE appsurface_durable.issue845_runtime_owned_sequence OWNER TO preflight_runtime_b", "runtime_ownership", true)]
        [InlineData("CREATE FUNCTION appsurface_durable.issue845_runtime_owned_function() RETURNS integer LANGUAGE sql AS 'SELECT 1'; ALTER FUNCTION appsurface_durable.issue845_runtime_owned_function() OWNER TO preflight_runtime_b", "runtime_ownership", true)]
        public async Task Drift_on_second_pair_is_reported_with_stable_pair_and_role(string mutation, string category, bool pairQualified)
        {
            // Only reviewed database-local mutations can use a clone. Cluster roles, membership edges,
            // role renames and any new categories default to their own disposable cluster.
            var result = category is "runtime_table_privileges" or "function_acl" or "runtime_ownership"
                or "forced_rls" or "runtime_policy_set" or "due_health_acl" or "heartbeat_policies"
                or "retention_index" or "function_owner"
                ? await catalog.RunAsync(mutation, category)
                : await RunSecondPairMutationAsync(mutation, category);

            Assert.Contains(category, result.FailedChecks.Select(CategoryOf), StringComparer.Ordinal);
            if (pairQualified)
            {
                Assert.Contains(result.FailedChecks, failure =>
                    failure.StartsWith(category + "[pair=2,role=\"preflight_runtime_b\"]", StringComparison.Ordinal));
            }
        }
    }

    /// <summary>
    /// Owns one prepared PostgreSQL database for the serial cases of <see cref="SecondPairDriftTests"/>.
    /// Each database-local case receives a fresh physical copy. PostgreSQL roles span databases, so this
    /// fixture must never be used for a role or membership mutation.
    /// </summary>
    public sealed class SecondPairCatalog : IAsyncLifetime
    {
        private Fixture? _seed;
        private string? _signature;

        /// <summary>Defers startup so a filtered cluster-only test never starts a second server.</summary>
        /// <returns>A completed task.</returns>
        public Task InitializeAsync() => Task.CompletedTask;

        /// <summary>Runs one database-scoped mutation through the same three real callers as a standalone case.</summary>
        /// <param name="mutation">Reviewed database-local SQL. The database name remains appsurface_durable.</param>
        /// <param name="category">Expected diagnostic for every connectable caller.</param>
        /// <returns>The first runtime's preflight result.</returns>
        internal async Task<DurablePreflightResult> RunAsync(string mutation, string category)
        {
            _seed ??= await Fixture.CreateAsync();
            await using var admin = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(_seed.OwnerConnection)
            {
                Database = "postgres",
                Pooling = false
            }.ConnectionString);
            await admin.OpenAsync();
            if (_signature is null)
            {
                _signature = await _seed.ReadCatalogSignatureAsync();
                Assert.NotNull(_signature);
                _seed.ClearIdleOwnerConnections();
                await ExecuteAsync("ALTER DATABASE appsurface_durable RENAME TO preflight_seed");
            }

            await ExecuteAsync("CREATE DATABASE appsurface_durable TEMPLATE preflight_seed");
            try
            {
                Assert.Equal(_signature, await _seed.ReadCatalogSignatureAsync());
                await _seed.MutateAsync(mutation);
                return await RunMutationForCallersAsync(_seed, mutation, category, RuntimeA, [RuntimeA, RuntimeB, Owner]);
            }
            finally
            {
                // Do not force disconnection. A leaked caller must still fail the case.
                _seed.ClearIdleOwnerConnections();
                await ExecuteAsync("DROP DATABASE appsurface_durable");
            }

            async Task ExecuteAsync(string sql)
            {
                await using var command = new NpgsqlCommand(sql, admin);
                await command.ExecuteNonQueryAsync();
            }
        }

        /// <summary>Disposes the cluster and manifest when the class finishes, including failed cases.</summary>
        /// <returns>A task that completes after the owned resources are removed.</returns>
        public async Task DisposeAsync()
        {
            if (_seed is not null)
            {
                await _seed.DisposeAsync();
            }
        }
    }
}
