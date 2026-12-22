using System.Text;
using CliFx;
using CliFx.Infrastructure;
using ForgeTrust.AppSurface.Cli;
using ForgeTrust.AppSurface.Durable.PostgreSql;
using ForgeTrust.AppSurface.Testing;
using Npgsql;
using Testcontainers.PostgreSql;

namespace ForgeTrust.AppSurface.Cli.Tests;

public sealed partial class DurableSchemaPreflightIntegrationTests
{
    /// <summary>Owns one disposable PostgreSQL cluster and its role manifest for a preflight case.</summary>
    private sealed class Fixture : IAsyncDisposable
    {
        private readonly PostgreSqlContainer _container;
        private readonly NpgsqlDataSource _ownerDataSource;
        private readonly TestDirectory _manifestDirectory;
        private readonly string _manifestPath;
        private readonly DurablePreflightRequest _request;

        private Fixture(PostgreSqlContainer container, NpgsqlDataSource ownerDataSource, TestDirectory manifestDirectory, string manifestPath, DurablePreflightRequest request)
        {
            _container = container;
            _ownerDataSource = ownerDataSource;
            _manifestDirectory = manifestDirectory;
            _manifestPath = manifestPath;
            _request = request;
        }

        internal long AdvisoryLockKey => 4_707_181_168_775_217_740;

        internal string OwnerConnection => _container.GetConnectionString();

        internal DurablePreflightRequest Request => _request;

        internal static string DispatcherRole(int pairIndex) => pairIndex switch
        {
            1 => DispatcherA,
            2 => DispatcherB,
            _ => $"preflight_dispatcher_p{pairIndex:00}",
        };

        internal static string RuntimeRole(int pairIndex) => pairIndex switch
        {
            1 => RuntimeA,
            2 => RuntimeB,
            _ => $"preflight_runtime_p{pairIndex:00}",
        };

        internal async Task<DurablePreflightRequest> ReadRequestAsync(params string[] runtimeRoles)
        {
            var pairs = runtimeRoles.Select((runtime, index) => new
            {
                dispatcher = DispatcherRole(index + 1),
                runtime,
                dispatcher_profile = index == 0 ? "full" : "work_only",
            });
            var json = System.Text.Json.JsonSerializer.Serialize(new { version = 1, pairs });
            var path = TestPathUtils.PathUnder(_manifestDirectory.Path, "renamed-runtime-role-pairs.json");
            await File.WriteAllTextAsync(path, json, new UTF8Encoding(false));
            var manifest = await DurableRoleManifest.ReadAsync(path, CancellationToken.None);
            return new DurablePreflightRequest(manifest, Owner);
        }

        internal static async Task<Fixture> CreateAsync(int pairCount = 2, int unrelatedRoleCount = 0)
        {
            Assert.InRange(pairCount, 1, 32);
            Assert.InRange(unrelatedRoleCount, 0, 512);
            var repositoryRoot = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
            var recipe = TestPathUtils.PathUnder(repositoryRoot, "Durable", "configure-postgresql-roles.sql");
            // Each test owns a disposable real cluster, so initdb can skip durable flushes.
            var container = new PostgreSqlBuilder(Image)
                .WithDatabase("appsurface_durable")
                .WithUsername("appsurface")
                .WithPassword("appsurface-test-password")
                .WithTmpfsMount("/var/lib/postgresql/data")
                .WithEnvironment("POSTGRES_INITDB_ARGS", "--no-sync")
                .WithCreateParameterModifier(PostgreSqlTestPortBindings.BindLocalDaemonToLoopback)
                .WithResourceMapping(recipe, "/tmp")
                .Build();
            await container.StartAsync();
            try
            {
                var dataSource = NpgsqlDataSource.Create(container.GetConnectionString());
                await new PostgreSqlDurableRuntimeSchemaManager(dataSource).ApplyAsync();
                var roles = new[] { Owner, "durable_retention" }
                    .Concat(Enumerable.Range(1, pairCount).SelectMany(index => new[] { DispatcherRole(index), RuntimeRole(index) }))
                    .Select(role => $"CREATE ROLE {role} LOGIN PASSWORD '{RolePassword}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS");
                await using (var command = dataSource.CreateCommand(string.Join(';', roles)))
                {
                    await command.ExecuteNonQueryAsync();
                }

                var pairJson = Enumerable.Range(1, pairCount)
                    .Select(index => $"{{\"dispatcher\":\"{DispatcherRole(index)}\",\"runtime\":\"{RuntimeRole(index)}\",\"dispatcher_profile\":\"{(index == 1 ? "full" : "work_only")}\"}}");
                var json = $"{{\"version\":1,\"pairs\":[{string.Join(',', pairJson)}]}}";
                if (unrelatedRoleCount > 0)
                {
                    var noiseRoles = Enumerable.Range(1, unrelatedRoleCount)
                        .Select(index => $"CREATE ROLE issue845_noise_{index:000} NOLOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS");
                    await using var noise = dataSource.CreateCommand(string.Join(';', noiseRoles));
                    await noise.ExecuteNonQueryAsync();
                }
                var result = await container.ExecAsync([
                    "psql", "-U", "appsurface", "-d", "appsurface_durable",
                    "-v", $"migration_owner_role={Owner}",
                    "-v", "retention_operator_role=durable_retention",
                    "-v", $"role_pairs_json={json}",
                    "-f", "/tmp/configure-postgresql-roles.sql",
                ]).WaitAsync(TimeSpan.FromSeconds(30));
                Assert.True(result.ExitCode == 0, $"Canonical role recipe failed: {result.Stdout}\n{result.Stderr}");

                await using (var unrelated = dataSource.CreateCommand(
                    "CREATE ROLE preflight_unrelated LOGIN PASSWORD 'durable-preflight-test-password' NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS"))
                {
                    await unrelated.ExecuteNonQueryAsync();
                }

                var temp = TestDirectory.Create();
                var manifestPath = TestPathUtils.PathUnder(temp.Path, "role-pairs.json");
                await File.WriteAllTextAsync(manifestPath, json, new UTF8Encoding(false));
                var manifest = await DurableRoleManifest.ReadAsync(manifestPath, CancellationToken.None);
                return new Fixture(container, dataSource, temp, manifestPath, new DurablePreflightRequest(manifest, Owner));
            }
            catch
            {
                await container.DisposeAsync();
                throw;
            }
        }

        internal async Task<DurablePreflightResult> RunAsync(
            string role,
            string? applicationName = null,
            string? options = null,
            CancellationToken cancellationToken = default,
            DurablePreflightRequest? request = null)
        {
            var connection = new NpgsqlConnectionStringBuilder(OwnerConnection)
            {
                Username = role,
                Password = RolePassword,
                Pooling = true,
                Enlist = true,
                Multiplexing = true,
                MaxPoolSize = 1,
                ApplicationName = applicationName ?? $"issue845-{role}",
                Options = options,
            };
            return await new DurableSchemaCommandService().PreflightAsync(connection.ConnectionString, request ?? _request, cancellationToken);
        }

        /// <summary>Observes backend exit after one-way client close within the verifier's existing total budget.</summary>
        /// <remarks>Only sequential caller checks use this barrier; aggregate zero-session assertions remain unchanged.</remarks>
        internal async Task<DurablePreflightResult> RunAndObserveSessionExitAsync(
            string role,
            DurablePreflightRequest? request = null)
        {
            using var completionDeadline = new CancellationTokenSource(DurableSchemaPreflightVerifier.TotalTimeout);
            var result = await RunAsync(role, cancellationToken: completionDeadline.Token, request: request);
            await WaitForSessionExitAsync($"issue845-{role}", completionDeadline.Token);
            return result;
        }

        internal async Task<CommandException> RunCommandAsync(string role)
        {
            const string variable = "ISSUE845_TEST_PREFLIGHT_CONNECTION";
            using var environment = new EnvironmentVariableScope(variable, RuntimeConnection(role, pooling: true, maxPoolSize: 1));
            using var console = new FakeInMemoryConsole();
            var command = new DurableSchemaPreflightCommand(new DurableSchemaCommandService())
            {
                RolePairsFile = _manifestPath,
                MigrationOwnerRole = Owner,
                ConnectionEnvironmentVariable = variable,
            };
            return await Assert.ThrowsAsync<CommandException>(async () => await command.ExecuteAsync(console));
        }

        internal async Task DowngradeToSchemaTenAsync()
        {
            const string sql = """
                DROP POLICY runtime_heartbeat_migration_owner ON appsurface_durable.runtime_heartbeat;
                DROP INDEX appsurface_durable.ix_runtime_heartbeat_retention;
                DROP FUNCTION appsurface_durable.prune_runtime_heartbeats(interval, integer, text, uuid);
                DELETE FROM appsurface_durable.schema_migration WHERE version >= 11;
                UPDATE appsurface_durable.store_metadata
                SET schema_version = 10,
                    minimum_reader_version = 10,
                    maximum_reader_version = 10,
                    minimum_writer_version = 10,
                    maximum_writer_version = 10
                WHERE singleton;
                """;
            await using var command = _ownerDataSource.CreateCommand(sql);
            await command.ExecuteNonQueryAsync();
        }

        internal string RuntimeConnection(string role, bool pooling, int maxPoolSize) => new NpgsqlConnectionStringBuilder(OwnerConnection)
        {
            Username = role,
            Password = RolePassword,
            Pooling = pooling,
            MaxPoolSize = maxPoolSize,
        }.ConnectionString;

        internal async ValueTask<DurableRuntimeSchemaStatus> ReadStatusAsync() =>
            await new PostgreSqlDurableRuntimeSchemaManager(_ownerDataSource).GetStatusAsync();

        internal async Task<string?> ReadCatalogSignatureAsync()
        {
            const string sql = """
                SELECT pg_catalog.md5(concat_ws('|',
                  COALESCE((SELECT string_agg(concat_ws(':', rolname, rolsuper, rolcreaterole, rolcreatedb, rolreplication, rolbypassrls, rolcanlogin, rolinherit), ';' ORDER BY rolname)
                    FROM pg_catalog.pg_roles
                    WHERE rolname LIKE 'preflight_%'
                       OR rolname IN ('Preflight Runtime Ω', 'preflight runtime Ω', 'durable_retention')), ''),
                  COALESCE((SELECT string_agg(concat_ws(':', nspname, nspowner, nspacl::text), ';' ORDER BY nspname)
                    FROM pg_catalog.pg_namespace WHERE nspname = 'appsurface_durable'), ''),
                  COALESCE((SELECT string_agg(concat_ws(':', relation.relname, policy.polname, policy.polcmd, policy.polpermissive, policy.polroles::text,
                    pg_catalog.pg_get_expr(policy.polqual, policy.polrelid), pg_catalog.pg_get_expr(policy.polwithcheck, policy.polrelid)), ';' ORDER BY relation.relname, policy.polname)
                    FROM pg_catalog.pg_policy policy JOIN pg_catalog.pg_class relation ON relation.oid = policy.polrelid
                    JOIN pg_catalog.pg_namespace namespace ON namespace.oid = relation.relnamespace WHERE namespace.nspname = 'appsurface_durable'), ''),
                  COALESCE((SELECT string_agg(concat_ws(':', routine.proname, routine.proowner, routine.proacl::text, routine.proconfig::text,
                    routine.pronargs, routine.proargtypes::text, routine.prorettype, routine.proretset, routine.prokind), ';' ORDER BY routine.proname, routine.oid)
                    FROM pg_catalog.pg_proc routine JOIN pg_catalog.pg_namespace namespace ON namespace.oid = routine.pronamespace WHERE namespace.nspname = 'appsurface_durable'), ''),
                  COALESCE((SELECT string_agg(concat_ws(':', relation.relname, relation.relowner, relation.relrowsecurity, relation.relforcerowsecurity, relation.relacl::text), ';' ORDER BY relation.relname)
                    FROM pg_catalog.pg_class relation JOIN pg_catalog.pg_namespace namespace ON namespace.oid = relation.relnamespace WHERE namespace.nspname = 'appsurface_durable'), ''),
                  COALESCE((SELECT string_agg(concat_ws(':', relation.relname, method.amname, index_meta.indisvalid, index_meta.indisready,
                    index_meta.indisunique, index_meta.indnkeyatts, index_meta.indnatts, index_meta.indkey::text,
                    index_meta.indclass::text,
                    (SELECT string_agg(opnamespace.nspname || '.' || opclass.opcname, ',' ORDER BY key.ordinality)
                      FROM unnest(index_meta.indclass) WITH ORDINALITY key(opclass_oid, ordinality)
                      JOIN pg_catalog.pg_opclass opclass ON opclass.oid = key.opclass_oid
                      JOIN pg_catalog.pg_namespace opnamespace ON opnamespace.oid = opclass.opcnamespace),
                    index_meta.indoption::text,
                    pg_catalog.pg_get_expr(index_meta.indpred, index_meta.indrelid),
                    pg_catalog.pg_get_expr(index_meta.indexprs, index_meta.indrelid),
                    pg_catalog.pg_get_indexdef(index_meta.indexrelid)), ';' ORDER BY relation.relname)
                    FROM pg_catalog.pg_index index_meta
                    JOIN pg_catalog.pg_class relation ON relation.oid = index_meta.indexrelid
                    JOIN pg_catalog.pg_namespace namespace ON namespace.oid = relation.relnamespace
                    LEFT JOIN pg_catalog.pg_am method ON method.oid = relation.relam
                    WHERE namespace.nspname = 'appsurface_durable'), ''),
                  COALESCE((SELECT string_agg(concat_ws(':', membership.roleid, membership.member, membership.admin_option,
                    membership.inherit_option, membership.set_option), ';' ORDER BY membership.roleid, membership.member)
                    FROM pg_catalog.pg_auth_members membership), '')))
                """;
            await using var command = _ownerDataSource.CreateCommand(sql);
            return await command.ExecuteScalarAsync() as string;
        }

        internal async Task<(bool Ready, bool Valid)> ReadIndexReadinessAsync(
            string indexName,
            CancellationToken cancellationToken = default)
        {
            const string sql = """
                SELECT index_meta.indisready, index_meta.indisvalid
                FROM pg_catalog.pg_index index_meta
                JOIN pg_catalog.pg_class index_class ON index_class.oid = index_meta.indexrelid
                JOIN pg_catalog.pg_namespace namespace ON namespace.oid = index_class.relnamespace
                WHERE namespace.nspname = 'appsurface_durable' AND index_class.relname = @index_name
                """;
            await using var command = _ownerDataSource.CreateCommand(sql);
            command.CommandTimeout = 5;
            command.Parameters.AddWithValue("index_name", indexName);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            Assert.True(
                await reader.ReadAsync(cancellationToken),
                $"Index {indexName} was not present in pg_index.");
            return (reader.GetBoolean(0), reader.GetBoolean(1));
        }

        internal async Task<int> WaitForIndexBuildWaiterAsync(
            string applicationName,
            string indexName,
            CancellationToken cancellationToken)
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            while (timer.Elapsed < TimeSpan.FromSeconds(10))
            {
                cancellationToken.ThrowIfCancellationRequested();
                const string sql = """
                    SELECT progress.current_locker_pid::integer
                    FROM pg_catalog.pg_stat_progress_create_index progress
                    JOIN pg_catalog.pg_stat_activity activity ON activity.pid = progress.pid
                    JOIN pg_catalog.pg_class index_class ON index_class.oid = progress.index_relid
                    JOIN pg_catalog.pg_namespace namespace ON namespace.oid = index_class.relnamespace
                    WHERE activity.application_name = @application_name
                      AND progress.command = 'CREATE INDEX CONCURRENTLY'
                      AND progress.phase = 'waiting for writers before build'
                      AND namespace.nspname = 'appsurface_durable'
                      AND index_class.relname = @index_name
                      AND progress.current_locker_pid IS NOT NULL
                    """;
                await using var command = _ownerDataSource.CreateCommand(sql);
                command.CommandTimeout = 2;
                command.Parameters.AddWithValue("application_name", applicationName);
                command.Parameters.AddWithValue("index_name", indexName);
                var value = await command.ExecuteScalarAsync(cancellationToken);
                if (value is int pid)
                {
                    return pid;
                }
                await Task.Delay(TimeSpan.FromMilliseconds(25), cancellationToken);
            }

            throw new TimeoutException(
                $"Concurrent index build {applicationName} did not reach the expected writer wait for {indexName}.");
        }

        /// <summary>Optional coordination of a test-owned backend before server-exit observation.</summary>
        /// <remarks>Only the delayed-exit regression sets this callback; it never changes the observation budget.</remarks>
        internal Func<Task>? BeforeSessionExitObservationAsync { get; set; }

        /// <summary>Polls backend disappearance using the existing ten-second window and the caller's original deadline.</summary>
        /// <param name="applicationName">Exact fixture-owned application name to observe.</param>
        /// <param name="cancellationToken">The caller's original deadline; this observer never renews it.</param>
        /// <param name="sessionObserved">Optional regression barrier after a nonzero observation; never changes the exit condition.</param>
        internal async Task WaitForSessionExitAsync(
            string applicationName,
            CancellationToken cancellationToken,
            Func<Task>? sessionObserved = null)
        {
            if (BeforeSessionExitObservationAsync is { } beforeObservation)
            {
                await beforeObservation().WaitAsync(cancellationToken);
            }
            var timer = System.Diagnostics.Stopwatch.StartNew();
            while (timer.Elapsed < TimeSpan.FromSeconds(10))
            {
                cancellationToken.ThrowIfCancellationRequested();
                await using var command = _ownerDataSource.CreateCommand(
                    "SELECT count(*) FROM pg_catalog.pg_stat_activity WHERE application_name = @application_name");
                command.CommandTimeout = 2;
                command.Parameters.AddWithValue("application_name", applicationName);
                if (Convert.ToInt32(
                    await command.ExecuteScalarAsync(cancellationToken),
                    System.Globalization.CultureInfo.InvariantCulture) == 0)
                {
                    return;
                }
                if (sessionObserved is not null)
                {
                    await sessionObserved().WaitAsync(cancellationToken);
                }
                await Task.Delay(TimeSpan.FromMilliseconds(25), cancellationToken);
            }

            throw new TimeoutException($"PostgreSQL backend {applicationName} did not exit.");
        }

        internal async Task<NpgsqlConnection> OpenOwnerConnectionAsync() => await _ownerDataSource.OpenConnectionAsync();

        internal async Task CreateUnreviewedCallerAsync()
        {
            await using var command = _ownerDataSource.CreateCommand(
                "CREATE ROLE preflight_unrelated LOGIN PASSWORD 'durable-preflight-test-password' NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS");
            try
            {
                await command.ExecuteNonQueryAsync();
            }
            catch (PostgresException exception) when (exception.SqlState == "42710")
            {
                // The fixture creates the unreviewed caller during setup for direct negative-caller checks.
            }
        }

        internal async Task<bool> EvaluateRoleSetAsync(uint[]? targets, uint[] expected)
        {
            var sql = "SELECT COALESCE((" + DurableSchemaPreflightVerifier.ExactRoleSetSql + "), false) " +
                "FROM (SELECT @targets::oid[] AS polroles) policy " +
                "CROSS JOIN (SELECT @expected::oid[] AS oids) runtimes";
            await using var command = _ownerDataSource.CreateCommand(sql);
            var targetParameter = command.Parameters.Add("targets", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Oid);
            targetParameter.Value = targets is null ? DBNull.Value : targets;
            var expectedParameter = command.Parameters.Add("expected", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Oid);
            expectedParameter.Value = expected;
            return await command.ExecuteScalarAsync() is true;
        }

        internal async Task RecreateFunctionWithDefaultAclAsync(string regprocedure, string previousName)
        {
            await using var getDefinition = _ownerDataSource.CreateCommand("SELECT pg_catalog.pg_get_functiondef(@identity::regprocedure)");
            getDefinition.Parameters.AddWithValue("identity", regprocedure);
            var definition = await getDefinition.ExecuteScalarAsync() as string;
            Assert.NotNull(definition);
            Assert.Contains("CREATE OR REPLACE FUNCTION ", definition, StringComparison.Ordinal);
            var create = definition.Replace("CREATE OR REPLACE FUNCTION ", "CREATE FUNCTION ", StringComparison.Ordinal);
            var qualifiedName = regprocedure[..regprocedure.IndexOf('(')];
            var signature = regprocedure[regprocedure.IndexOf('(')..];
            await using (var rename = _ownerDataSource.CreateCommand($"ALTER FUNCTION {regprocedure} RENAME TO {previousName}"))
            {
                await rename.ExecuteNonQueryAsync();
            }
            await using (var createFunction = _ownerDataSource.CreateCommand(create))
            {
                await createFunction.ExecuteNonQueryAsync();
            }
            await using (var setOwner = _ownerDataSource.CreateCommand($"ALTER FUNCTION {qualifiedName}{signature} OWNER TO {Owner}"))
            {
                await setOwner.ExecuteNonQueryAsync();
            }
            await using var dropOld = _ownerDataSource.CreateCommand($"DROP FUNCTION appsurface_durable.{previousName}{signature}");
            await dropOld.ExecuteNonQueryAsync();
        }

        internal async Task<bool> HasNullFunctionAclAsync(string regprocedure)
        {
            await using var command = _ownerDataSource.CreateCommand("SELECT proacl IS NULL FROM pg_catalog.pg_proc WHERE oid = @identity::regprocedure");
            command.Parameters.AddWithValue("identity", regprocedure);
            return await command.ExecuteScalarAsync() is true;
        }

        internal async Task AssertNoFenceLocksAsync()
        {
            const string sql = "SELECT count(*) FROM pg_catalog.pg_locks WHERE locktype='advisory' " +
                "AND classid::bigint=(@key >> 32) AND objid::bigint=(@key & 4294967295) AND objsubid=1";
            await using var command = _ownerDataSource.CreateCommand(sql);
            command.Parameters.AddWithValue("key", AdvisoryLockKey);
            Assert.Equal(0L, await command.ExecuteScalarAsync());
        }

        internal async Task<int> CountGrantedSharedFenceOwnersAsync(params string[] applicationNames)
        {
            const string sql = """
                SELECT count(DISTINCT activity.pid)
                FROM pg_catalog.pg_stat_activity AS activity
                JOIN pg_catalog.pg_locks AS fence ON fence.pid = activity.pid
                WHERE activity.application_name = ANY(@names::text[])
                  AND fence.locktype = 'advisory' AND fence.granted AND fence.mode = 'ShareLock'
                  AND fence.objsubid = 1
                  AND fence.classid::bigint = (@key >> 32)
                  AND fence.objid::bigint = (@key & 4294967295)
                """;
            await using var command = _ownerDataSource.CreateCommand(sql);
            command.Parameters.AddWithValue("names", applicationNames);
            command.Parameters.AddWithValue("key", AdvisoryLockKey);
            return Convert.ToInt32(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
        }

        internal async Task<int> CountPreflightSessionsAsync() => await CountSessionsAsync("issue845-%", like: true);

        internal async Task<int> CountSessionsAsync(string applicationName, bool like = false)
        {
            await using var command = _ownerDataSource.CreateCommand(like
                ? "SELECT count(*) FROM pg_catalog.pg_stat_activity WHERE application_name LIKE @name"
                : "SELECT count(*) FROM pg_catalog.pg_stat_activity WHERE application_name=@name");
            command.Parameters.AddWithValue("name", applicationName);
            return Convert.ToInt32(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
        }

        internal async Task WaitForWaitEventAsync(string applicationName, string waitEvent)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (!timeout.IsCancellationRequested)
            {
                await using var command = _ownerDataSource.CreateCommand(
                    "SELECT EXISTS (SELECT 1 FROM pg_catalog.pg_stat_activity WHERE application_name=@name AND wait_event=@wait_event)");
                command.Parameters.AddWithValue("name", applicationName);
                command.Parameters.AddWithValue("wait_event", waitEvent);
                if (await command.ExecuteScalarAsync() is true)
                {
                    return;
                }
                await Task.Delay(TimeSpan.FromMilliseconds(25), timeout.Token);
            }
            throw new TimeoutException($"PostgreSQL backend {applicationName} did not reach wait event {waitEvent}.");
        }

        internal async Task<int> WaitForBackendAsync(string applicationName)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (!timeout.IsCancellationRequested)
            {
                await using var command = _ownerDataSource.CreateCommand(
                    "SELECT pid FROM pg_catalog.pg_stat_activity WHERE application_name=@name");
                command.Parameters.AddWithValue("name", applicationName);
                var value = await command.ExecuteScalarAsync();
                if (value is int pid)
                {
                    return pid;
                }
                await Task.Delay(TimeSpan.FromMilliseconds(25), timeout.Token);
            }
            throw new TimeoutException($"PostgreSQL backend {applicationName} did not connect.");
        }

        internal async Task TerminateBackendAsync(int pid)
        {
            await using var command = _ownerDataSource.CreateCommand("SELECT pg_catalog.pg_terminate_backend(@pid)");
            command.Parameters.AddWithValue("pid", pid);
            Assert.True(await command.ExecuteScalarAsync() is true);
        }

        /// <summary>Closes idle owner connections before a database rename or drop without touching caller sessions.</summary>
        internal void ClearIdleOwnerConnections() => _ownerDataSource.Clear();

        internal async Task MutateAsync(string mutation)
        {
            await using var command = _ownerDataSource.CreateCommand(mutation);
            await command.ExecuteNonQueryAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await _ownerDataSource.DisposeAsync();
            await _container.DisposeAsync();
            _manifestDirectory.Dispose();
        }
    }
}
