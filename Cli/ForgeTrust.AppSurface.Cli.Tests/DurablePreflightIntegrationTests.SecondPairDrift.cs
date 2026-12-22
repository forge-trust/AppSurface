using ForgeTrust.AppSurface.Durable.PostgreSql;

namespace ForgeTrust.AppSurface.Cli.Tests;

public sealed partial class DurableSchemaPreflightIntegrationTests
{
    /// <summary>Groups the independent second-pair catalog drift cases into their own xUnit test class.</summary>
    public sealed class SecondPairDriftTests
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
            var result = await RunSecondPairMutationAsync(mutation, category);

            Assert.Contains(category, result.FailedChecks.Select(CategoryOf), StringComparer.Ordinal);
            if (pairQualified)
            {
                Assert.Contains(result.FailedChecks, failure =>
                    failure.StartsWith(category + "[pair=2,role=\"preflight_runtime_b\"]", StringComparison.Ordinal));
            }
        }
    }
}
