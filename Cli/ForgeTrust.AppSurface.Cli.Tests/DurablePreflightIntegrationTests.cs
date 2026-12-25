using System.Diagnostics;
using System.Text;
using ForgeTrust.AppSurface.Cli;
using ForgeTrust.AppSurface.Durable.PostgreSql;
using ForgeTrust.AppSurface.Testing;
using Npgsql;
using Xunit.Abstractions;

namespace ForgeTrust.AppSurface.Cli.Tests;

/// <summary>Exercises complete role-set preflight against the pinned PostgreSQL catalog implementation.</summary>
public sealed partial class DurableSchemaPreflightIntegrationTests
{
    private const string Owner = "preflight_migration_owner";
    private const string DispatcherA = "preflight_dispatcher_a";
    private const string RuntimeA = "preflight_runtime_a";
    private const string DispatcherB = "preflight_dispatcher_b";
    private const string RuntimeB = "preflight_runtime_b";
    private const string RolePassword = "durable-preflight-test-password";
    private readonly ITestOutputHelper _output;

    public DurableSchemaPreflightIntegrationTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public async Task Two_pair_recipe_passes_for_each_runtime_and_owner_is_only_diagnostic()
    {
        var setupTimer = System.Diagnostics.Stopwatch.StartNew();
        await using var fixture = await Fixture.CreateAsync();
        setupTimer.Stop();
        _output.WriteLine($"issue845 stage=fixture_setup pair_count=2 elapsed_ms={setupTimer.Elapsed.TotalMilliseconds:F3}");

        var before = await fixture.ReadStatusAsync();
        var catalogBefore = await fixture.ReadCatalogSignatureAsync();
        var first = await RunTimedAsync(fixture, RuntimeA, pairCount: 2);
        var second = await RunTimedAsync(fixture, RuntimeB, pairCount: 2);
        var owner = await RunTimedAsync(fixture, Owner, pairCount: 2);
        var catalogAfter = await fixture.ReadCatalogSignatureAsync();
        var after = await fixture.ReadStatusAsync();

        Assert.Equal("runtime", first.CallerEvidenceKind);
        Assert.Equal(1, first.PairIndex);
        Assert.Equal(RuntimeA, first.CallerRole);
        Assert.Equal("runtime", second.CallerEvidenceKind);
        Assert.Equal(2, second.PairIndex);
        Assert.Equal(RuntimeB, second.CallerRole);
        Assert.Equal("owner-diagnostic", owner.CallerEvidenceKind);
        Assert.Null(owner.PairIndex);
        Assert.Equal(Owner, owner.CallerRole);
        Assert.NotEqual(Guid.Empty, first.StoreId);
        Assert.Equal(first.StoreId, second.StoreId);
        Assert.Equal(first.ActiveRuntimeEpoch, second.ActiveRuntimeEpoch);
        Assert.Null(first.ActiveRuntimeEpoch);
        Assert.Equal(before.StoreId, first.StoreId);
        Assert.Equal(before.StoreId, after.StoreId);
        Assert.Null(before.ActiveRuntimeEpoch);
        Assert.Equal(before.ActiveRuntimeEpoch, after.ActiveRuntimeEpoch);
        Assert.Equal(catalogBefore, catalogAfter);
        Assert.Empty(first.FailedChecks);
        Assert.Empty(second.FailedChecks);
        Assert.Empty(owner.FailedChecks);
        await fixture.AssertNoFenceLocksAsync();
        Assert.Equal(0, await fixture.CountPreflightSessionsAsync());
    }

    [Fact]
    public async Task Quoted_case_distinct_unicode_runtime_resolves_only_from_a_fresh_manifest()
    {
        const string selectedRuntime = "Preflight Runtime Ω";
        const string caseDistinctDecoy = "preflight runtime Ω";

        var setupTimer = System.Diagnostics.Stopwatch.StartNew();
        await using var fixture = await Fixture.CreateAsync(pairCount: 1);
        setupTimer.Stop();
        _output.WriteLine($"issue845 stage=fixture_setup pair_count=1 elapsed_ms={setupTimer.Elapsed.TotalMilliseconds:F3}");

        await fixture.MutateAsync(
            "ALTER ROLE preflight_runtime_a RENAME TO \"Preflight Runtime Ω\"; " +
            "CREATE ROLE \"preflight runtime Ω\" LOGIN PASSWORD 'durable-preflight-test-password' " +
            "NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS; " +
            "GRANT USAGE ON SCHEMA appsurface_durable TO \"preflight runtime Ω\"; " +
            "GRANT SELECT ON ALL TABLES IN SCHEMA appsurface_durable TO \"preflight runtime Ω\"");
        var request = await fixture.ReadRequestAsync(selectedRuntime);
        var catalogBefore = await fixture.ReadCatalogSignatureAsync();

        var selected = await RunTimedAsync(fixture, selectedRuntime, pairCount: 1, request: request);
        var decoy = await RunTimedAsync(fixture, caseDistinctDecoy, pairCount: 1, request: request);
        var owner = await RunTimedAsync(fixture, Owner, pairCount: 1, request);
        var catalogAfter = await fixture.ReadCatalogSignatureAsync();

        Assert.Equal("runtime", selected.CallerEvidenceKind);
        Assert.Equal(1, selected.PairIndex);
        Assert.Equal(selectedRuntime, selected.CallerRole);
        Assert.Empty(selected.FailedChecks);
        Assert.Equal("unresolved", decoy.CallerEvidenceKind);
        Assert.Null(decoy.PairIndex);
        Assert.Contains("caller_role", decoy.FailedChecks.Select(CategoryOf), StringComparer.Ordinal);
        Assert.Equal("owner-diagnostic", owner.CallerEvidenceKind);
        Assert.Empty(owner.FailedChecks);
        Assert.Equal(catalogBefore, catalogAfter);
        await fixture.AssertNoFenceLocksAsync();
        Assert.Equal(0, await fixture.CountPreflightSessionsAsync());
    }

    [Fact]
    public async Task Schema_ten_owner_preflight_reports_all_pending_migrations_without_structural_findings_or_catalog_changes()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.DowngradeToSchemaTenAsync();
        var before = await fixture.ReadStatusAsync();
        var catalogBefore = await fixture.ReadCatalogSignatureAsync();

        var result = await fixture.RunAsync(Owner);
        var commandError = await fixture.RunCommandAsync(Owner);

        var after = await fixture.ReadStatusAsync();
        Assert.Equal(DurableRuntimeSchemaCompatibility.UpgradeRequired, before.Compatibility);
        Assert.Equal(10, before.InstalledVersion);
        Assert.Equal(12, before.RequiredVersion);
        Assert.Equal([11, 12], before.PendingVersions);
        Assert.Equal(before.Compatibility, result.Status.Compatibility);
        Assert.Equal(before.InstalledVersion, result.Status.InstalledVersion);
        Assert.Equal(before.RequiredVersion, result.Status.RequiredVersion);
        Assert.Equal([11, 12], result.Status.PendingVersions);
        Assert.Empty(result.FailedChecks);
        Assert.Equal("unresolved", result.CallerEvidenceKind);
        Assert.Contains("preflight is UpgradeRequired", commandError.Message, StringComparison.Ordinal);
        Assert.Contains("generate a reviewed forward script", commandError.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("structural preflight failed", commandError.Message, StringComparison.Ordinal);
        Assert.Equal(before.Compatibility, after.Compatibility);
        Assert.Equal(before.StoreId, after.StoreId);
        Assert.Equal(before.ActiveRuntimeEpoch, after.ActiveRuntimeEpoch);
        Assert.Equal(catalogBefore, await fixture.ReadCatalogSignatureAsync());
    }

    [Fact]
    public async Task Missing_schema_preflight_stays_incompatible_and_does_not_create_catalog_objects()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.MutateAsync("DROP SCHEMA appsurface_durable CASCADE");
        var before = await fixture.ReadStatusAsync();
        var catalogBefore = await fixture.ReadCatalogSignatureAsync();

        var result = await fixture.RunAsync(Owner);
        var commandError = await fixture.RunCommandAsync(Owner);

        var after = await fixture.ReadStatusAsync();
        Assert.Equal(DurableRuntimeSchemaCompatibility.Missing, result.Status.Compatibility);
        Assert.Equal(0, result.Status.InstalledVersion);
        Assert.Empty(result.FailedChecks);
        Assert.Contains("preflight is Missing", commandError.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("structural preflight failed", commandError.Message, StringComparison.Ordinal);
        Assert.Equal(before.Compatibility, after.Compatibility);
        Assert.Equal(before.StoreId, after.StoreId);
        Assert.Equal(catalogBefore, await fixture.ReadCatalogSignatureAsync());
    }

    [Fact]
    public async Task Thirty_two_pairs_and_large_unrelated_role_catalog_remain_bounded_and_exact()
    {
        var setupTimer = System.Diagnostics.Stopwatch.StartNew();
        await using var fixture = await Fixture.CreateAsync(pairCount: 32, unrelatedRoleCount: 256);
        setupTimer.Stop();
        _output.WriteLine($"issue845 stage=fixture_setup pair_count=32 unrelated_roles=256 elapsed_ms={setupTimer.Elapsed.TotalMilliseconds:F3}");

        var first = await RunTimedAsync(fixture, RuntimeA, pairCount: 32);
        var lastRole = Fixture.RuntimeRole(32);
        var last = await RunTimedAsync(fixture, lastRole, pairCount: 32);

        Assert.Empty(first.FailedChecks);
        Assert.Equal(1, first.PairIndex);
        Assert.Equal(RuntimeA, first.CallerRole);
        Assert.Empty(last.FailedChecks);
        Assert.Equal(32, last.PairIndex);
        Assert.Equal(lastRole, last.CallerRole);
        Assert.True(last.FailedChecks.Count <= 12 + (32 * 7));
        await fixture.AssertNoFenceLocksAsync();
        Assert.Equal(0, await fixture.CountPreflightSessionsAsync());
    }
    [Fact]
    public async Task Dispatcher_retention_and_unknown_callers_are_not_runtime_evidence()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.CreateUnreviewedCallerAsync();
        await fixture.MutateAsync(
            "GRANT USAGE ON SCHEMA appsurface_durable TO preflight_dispatcher_a, durable_retention, preflight_unrelated; " +
            "GRANT SELECT ON ALL TABLES IN SCHEMA appsurface_durable TO preflight_dispatcher_a, durable_retention, preflight_unrelated");
        var catalogBefore = await fixture.ReadCatalogSignatureAsync();

        foreach (var role in new[] { DispatcherA, "durable_retention", "preflight_unrelated" })
        {
            var result = await fixture.RunAsync(role);
            Assert.Equal("unresolved", result.CallerEvidenceKind);
            Assert.Contains("caller_role", result.FailedChecks);
            Assert.Null(result.PairIndex);
        }
        Assert.Equal(catalogBefore, await fixture.ReadCatalogSignatureAsync());
        await fixture.AssertNoFenceLocksAsync();
    }

    [Fact]
    public async Task Set_role_on_the_same_fenced_snapshot_fails_runtime_credential_classification()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.MutateAsync($"GRANT {DispatcherA} TO {RuntimeA} WITH SET TRUE");
        var catalogBefore = await fixture.ReadCatalogSignatureAsync();
        const string applicationName = "issue845-set-role-classifier";
        var connectionSettings = new NpgsqlConnectionStringBuilder(fixture.RuntimeConnection(RuntimeA, pooling: false, maxPoolSize: 1))
        {
            ApplicationName = applicationName,
        };
        await using (var connection = new NpgsqlConnection(connectionSettings.ConnectionString))
        {
            await connection.OpenAsync();
            await using (var acquireFence = new NpgsqlCommand("SELECT pg_catalog.pg_advisory_lock_shared(@key)", connection))
            {
                acquireFence.Parameters.AddWithValue("key", fixture.AdvisoryLockKey);
                await acquireFence.ExecuteNonQueryAsync();
            }
            await using (var setRole = new NpgsqlCommand($"SET ROLE {DispatcherA}", connection))
            {
                await setRole.ExecuteNonQueryAsync();
            }

            await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead);
            await using (var readOnly = new NpgsqlCommand("SET TRANSACTION READ ONLY", connection, transaction))
            {
                await readOnly.ExecuteNonQueryAsync();
            }
            await using (var identity = new NpgsqlCommand("SELECT session_user::text, current_user::text", connection, transaction))
            await using (var reader = await identity.ExecuteReaderAsync())
            {
                Assert.True(await reader.ReadAsync());
                Assert.Equal(RuntimeA, reader.GetString(0));
                Assert.Equal(DispatcherA, reader.GetString(1));
            }

            var caller = await DurableSchemaPreflightVerifier.ReadCallerAsync(
                connection, transaction, fixture.Request, CancellationToken.None);
            Assert.Equal(("unresolved", (string?)null, (int?)null, "caller_identity"), caller);
            await using (var stillOwned = new NpgsqlCommand("SELECT 1", connection, transaction))
            {
                Assert.Equal(1, await stillOwned.ExecuteScalarAsync());
            }
            await transaction.CommitAsync();
            await using var releaseFence = new NpgsqlCommand("SELECT pg_catalog.pg_advisory_unlock_shared(@key)", connection);
            releaseFence.Parameters.AddWithValue("key", fixture.AdvisoryLockKey);
            Assert.True(await releaseFence.ExecuteScalarAsync() is true);
        }

        Assert.Equal(catalogBefore, await fixture.ReadCatalogSignatureAsync());
        Assert.Equal(0, await fixture.CountSessionsAsync(applicationName));
        await fixture.AssertNoFenceLocksAsync();
    }

    [Fact]
    public async Task Missing_second_pair_and_reviewed_owner_are_reported_without_accepting_the_first_pair()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.MutateAsync("ALTER ROLE preflight_runtime_b RENAME TO preflight_runtime_b_missing");

        foreach (var caller in new[] { RuntimeA, Owner })
        {
            var result = await fixture.RunAsync(caller);
            Assert.Contains("role_resolution", result.FailedChecks.Select(CategoryOf), StringComparer.Ordinal);
            Assert.NotEmpty(result.FailedChecks);
        }
        await Assert.ThrowsAnyAsync<NpgsqlException>(async () => await fixture.RunAsync(RuntimeB));
        await fixture.AssertNoFenceLocksAsync();
    }

    [Fact]
    public async Task Missing_first_runtime_is_reported_to_the_second_runtime_and_owner()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.MutateAsync("ALTER ROLE preflight_runtime_a RENAME TO preflight_runtime_a_missing");

        await AssertFailureForEveryCallerAsync(
            fixture,
            "role_resolution",
            unavailableCallers: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [RuntimeA] = "28P01",
            });
    }

    [Fact]
    public async Task Consistent_reassignment_of_schema_tables_functions_and_owner_policy_does_not_replace_reviewed_owner()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.MutateAsync(
            "CREATE ROLE preflight_reassigned_owner LOGIN PASSWORD 'durable-preflight-test-password'; " +
            "REASSIGN OWNED BY preflight_migration_owner TO preflight_reassigned_owner; " +
            "ALTER POLICY runtime_heartbeat_migration_owner ON appsurface_durable.runtime_heartbeat TO preflight_reassigned_owner; " +
            "GRANT USAGE ON SCHEMA appsurface_durable TO preflight_migration_owner; " +
            "GRANT SELECT ON ALL TABLES IN SCHEMA appsurface_durable TO preflight_migration_owner");

        foreach (var caller in new[] { RuntimeA, RuntimeB, Owner })
        {
            var result = await fixture.RunAsync(caller);
            Assert.Contains("function_owner", result.FailedChecks.Select(CategoryOf), StringComparer.Ordinal);
            Assert.NotEmpty(result.FailedChecks);
        }
        await fixture.AssertNoFenceLocksAsync();
    }

    [Fact]
    public async Task Default_public_execute_acl_for_recreated_routines_fails_for_every_caller()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.RecreateFunctionWithDefaultAclAsync(
            "appsurface_durable.prune_runtime_heartbeats(interval, integer, text, uuid)",
            "prune_runtime_heartbeats_before_default_acl_test");
        await fixture.RecreateFunctionWithDefaultAclAsync(
            "appsurface_durable.runtime_due_dispatch_health(integer)",
            "runtime_due_dispatch_health_before_default_acl_test");
        Assert.True(await fixture.HasNullFunctionAclAsync("appsurface_durable.prune_runtime_heartbeats(interval, integer, text, uuid)"));
        Assert.True(await fixture.HasNullFunctionAclAsync("appsurface_durable.runtime_due_dispatch_health(integer)"));

        foreach (var caller in new[] { RuntimeA, RuntimeB, Owner })
        {
            var result = await fixture.RunAsync(caller);
            Assert.Contains("function_acl", result.FailedChecks.Select(CategoryOf), StringComparer.Ordinal);
            Assert.Contains("due_health_acl", result.FailedChecks.Select(CategoryOf), StringComparer.Ordinal);
        }
        await fixture.AssertNoFenceLocksAsync();
    }

    [Fact]
    public async Task Public_delete_and_truncate_fail_for_both_runtime_pairs_and_owner_diagnostic()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.MutateAsync(
            "GRANT DELETE, TRUNCATE ON appsurface_durable.runtime_heartbeat TO PUBLIC");
        var before = await fixture.ReadCatalogSignatureAsync();

        foreach (var caller in new[] { RuntimeA, RuntimeB, Owner })
        {
            var result = await fixture.RunAsync(caller);
            var failures = result.FailedChecks.Where(check => CategoryOf(check) == "runtime_table_privileges").ToArray();
            Assert.Contains(failures, failure => failure.StartsWith("runtime_table_privileges[pair=1,role=\"preflight_runtime_a\"]", StringComparison.Ordinal));
            Assert.Contains(failures, failure => failure.StartsWith("runtime_table_privileges[pair=2,role=\"preflight_runtime_b\"]", StringComparison.Ordinal));
        }

        Assert.Equal(before, await fixture.ReadCatalogSignatureAsync());
        await fixture.AssertNoFenceLocksAsync();
    }

    [Fact]
    public async Task Max_pool_size_one_and_repeated_success_release_every_owned_backend_and_lock()
    {
        await using var fixture = await Fixture.CreateAsync();
        var result = await fixture.RunAsync(RuntimeA);
        Assert.Empty(result.FailedChecks);

        await using var pooled = NpgsqlDataSource.Create(fixture.RuntimeConnection(RuntimeA, pooling: true, maxPoolSize: 1));
        await using var connection = await pooled.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("SELECT 1", connection);
        Assert.Equal(1, await command.ExecuteScalarAsync());
        await fixture.AssertNoFenceLocksAsync();
        Assert.Equal(0, await fixture.CountPreflightSessionsAsync());
    }

    [Fact]
    public async Task Shared_fence_waits_for_preceding_writer_then_reads_the_committed_catalog_state()
    {
        await using var fixture = await Fixture.CreateAsync();
        await using var writer = await fixture.OpenOwnerConnectionAsync();
        await using var transaction = await writer.BeginTransactionAsync();
        await using (var lockCommand = new NpgsqlCommand("SELECT pg_catalog.pg_advisory_xact_lock(@key)", writer, transaction))
        {
            lockCommand.Parameters.AddWithValue("key", fixture.AdvisoryLockKey);
            await lockCommand.ExecuteNonQueryAsync();
        }
        await using (var drift = new NpgsqlCommand($"ALTER ROLE {RuntimeB} BYPASSRLS", writer, transaction))
        {
            await drift.ExecuteNonQueryAsync();
        }

        const string readerName = "issue845-reader-after-writer";
        using var completionDeadline = new CancellationTokenSource(DurableSchemaPreflightVerifier.TotalTimeout);
        var reader = fixture.RunAsync(RuntimeA, applicationName: readerName, cancellationToken: completionDeadline.Token);
        await fixture.WaitForWaitEventAsync(readerName, "advisory");
        await transaction.CommitAsync();
        var result = await reader.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Contains(result.FailedChecks, failure => failure.StartsWith("runtime_role[pair=2,role=\"preflight_runtime_b\"]", StringComparison.Ordinal));
        await fixture.AssertNoFenceLocksAsync();
        // A released fence can be visible before PostgreSQL removes the reader from pg_stat_activity.
        await fixture.WaitForSessionExitAsync(readerName, completionDeadline.Token);
        Assert.Equal(0, await fixture.CountSessionsAsync(readerName));
    }

    [Fact]
    public async Task Cancellation_while_waiting_for_writer_fence_fails_and_releases_reader_session()
    {
        await using var fixture = await Fixture.CreateAsync();
        await AssertCancellationWhileWriterFenceAsync(fixture);
    }

    /// <summary>Checks cancellation and server exit before releasing the test's preceding writer.</summary>
    /// <remarks>
    /// Starts the 400 ms work cancellation once the reader is waiting, and observes server exit in the existing ten-second window,
    /// within the same 30-second deadline started before the call. The writer is never released to make exit pass.
    /// </remarks>
    /// <param name="fixture">Owns the real database and independent session observer.</param>
    /// <param name="sessionObserved">Regression barrier after a nonzero session count; cannot certify exit.</param>
    private static async Task AssertCancellationWhileWriterFenceAsync(
        Fixture fixture,
        Func<Task>? sessionObserved = null)
    {
        await using var writer = await fixture.OpenOwnerConnectionAsync();
        await using var transaction = await writer.BeginTransactionAsync();
        await using (var command = new NpgsqlCommand("SELECT pg_catalog.pg_advisory_xact_lock(@key)", writer, transaction))
        {
            command.Parameters.AddWithValue("key", fixture.AdvisoryLockKey);
            await command.ExecuteNonQueryAsync();
        }

        const string readerName = "issue845-cancelled-reader";
        using var completionDeadline = new CancellationTokenSource(DurableSchemaPreflightVerifier.TotalTimeout);
        using var cancellation = new CancellationTokenSource();
        var read = fixture.RunAsync(RuntimeA, applicationName: readerName, cancellationToken: cancellation.Token);
        await fixture.WaitForWaitEventAsync(readerName, "advisory");

        // Cancel once the server shows the reader waiting on the fence. A timer started before the call could fire
        // before the wait exists on a busy machine, and then there is no session to observe.
        cancellation.CancelAfter(TimeSpan.FromMilliseconds(400));
        var error = await Record.ExceptionAsync(async () => await read);
        Assert.NotNull(error);
        if (error is DurablePreflightException preflightError)
        {
            Assert.Equal("timeout", preflightError.Category);
        }
        // Client close is one-way; observe server exit before releasing the preceding writer.
        await fixture.WaitForSessionExitAsync(readerName, completionDeadline.Token, sessionObserved);
        Assert.Equal(0, await fixture.CountSessionsAsync(readerName));
        await transaction.CommitAsync();
        await fixture.AssertNoFenceLocksAsync();
    }

    [Fact]
    public async Task Cancellation_during_repeatable_read_catalog_wait_closes_backend_and_releases_fence()
    {
        await using var fixture = await Fixture.CreateAsync();
        await using var blocker = await fixture.OpenOwnerConnectionAsync();
        await using var blockerTransaction = await blocker.BeginTransactionAsync();
        await using (var lockCommand = new NpgsqlCommand(
            "LOCK TABLE appsurface_durable.store_metadata IN ACCESS EXCLUSIVE MODE", blocker, blockerTransaction))
        {
            await lockCommand.ExecuteNonQueryAsync();
        }

        const string readerName = "issue845-cancelled-catalog-reader";
        using var cancellation = new CancellationTokenSource();
        var read = fixture.RunAsync(RuntimeA, applicationName: readerName, cancellationToken: cancellation.Token);
        await fixture.WaitForWaitEventAsync(readerName, "relation");
        using var completionDeadline = new CancellationTokenSource(DurableSchemaPreflightVerifier.TotalTimeout);
        var cancelElapsed = Stopwatch.StartNew();
        cancellation.Cancel();
        var error = await Record.ExceptionAsync(async () => await read);
        Assert.NotNull(error);
        await fixture.WaitForSessionExitAsync(readerName, completionDeadline.Token);
        cancelElapsed.Stop();
        Assert.True(cancelElapsed.Elapsed < DurableSchemaPreflightVerifier.TotalTimeout,
            $"Npgsql cancellation, physical close, and verifier cleanup took {cancelElapsed.Elapsed}.");
        Assert.Equal(0, await fixture.CountSessionsAsync(readerName));
        await fixture.AssertNoFenceLocksAsync();
        await blockerTransaction.CommitAsync();
    }

    [Fact]
    public async Task Writer_waiting_after_shared_fence_proceeds_only_after_read_snapshot_finishes()
    {
        await using var fixture = await Fixture.CreateAsync();
        await using var blocker = await fixture.OpenOwnerConnectionAsync();
        await using var blockerTransaction = await blocker.BeginTransactionAsync();
        await using (var lockCommand = new NpgsqlCommand(
            "LOCK TABLE appsurface_durable.store_metadata IN ACCESS EXCLUSIVE MODE", blocker, blockerTransaction))
        {
            await lockCommand.ExecuteNonQueryAsync();
        }

        const string readerName = "issue845-reader-before-writer";
        var reader = fixture.RunAsync(RuntimeA, applicationName: readerName);
        await fixture.WaitForWaitEventAsync(readerName, "relation");

        const string writerName = "issue845-writer-after-reader";
        var writerSettings = new NpgsqlConnectionStringBuilder(fixture.OwnerConnection) { ApplicationName = writerName };
        await using var writer = new NpgsqlConnection(writerSettings.ConnectionString);
        await writer.OpenAsync();
        await using var writerTransaction = await writer.BeginTransactionAsync();
        await using var fenceAttempt = new NpgsqlCommand(
            "SELECT pg_catalog.pg_advisory_xact_lock(@key)", writer, writerTransaction);
        fenceAttempt.Parameters.AddWithValue("key", fixture.AdvisoryLockKey);
        var writerWait = fenceAttempt.ExecuteNonQueryAsync();
        await fixture.WaitForWaitEventAsync(writerName, "advisory");

        await blockerTransaction.CommitAsync();
        var result = await reader.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Empty(result.FailedChecks);
        await writerWait.WaitAsync(TimeSpan.FromSeconds(10));
        await writerTransaction.CommitAsync();
        await fixture.AssertNoFenceLocksAsync();
        Assert.Equal(0, await fixture.CountSessionsAsync(readerName));
    }

    [Fact]
    public async Task Terminated_backend_during_catalog_transaction_releases_snapshot_and_shared_fence()
    {
        await using var fixture = await Fixture.CreateAsync();
        await using var blocker = await fixture.OpenOwnerConnectionAsync();
        await using var blockerTransaction = await blocker.BeginTransactionAsync();
        await using (var lockCommand = new NpgsqlCommand(
            "LOCK TABLE appsurface_durable.store_metadata IN ACCESS EXCLUSIVE MODE", blocker, blockerTransaction))
        {
            await lockCommand.ExecuteNonQueryAsync();
        }

        const string readerName = "issue845-terminated-catalog-reader";
        var read = fixture.RunAsync(RuntimeA, applicationName: readerName);
        await fixture.WaitForWaitEventAsync(readerName, "relation");
        var pid = await fixture.WaitForBackendAsync(readerName);
        using var completionDeadline = new CancellationTokenSource(DurableSchemaPreflightVerifier.TotalTimeout);
        var terminateElapsed = Stopwatch.StartNew();
        await fixture.TerminateBackendAsync(pid);
        await Assert.ThrowsAnyAsync<Exception>(async () => await read);
        // PostgreSQL can close the client socket before removing the backend from pg_stat_activity.
        await fixture.WaitForSessionExitAsync(readerName, completionDeadline.Token);
        terminateElapsed.Stop();
        Assert.True(terminateElapsed.Elapsed < DurableSchemaPreflightVerifier.TotalTimeout,
            $"Backend termination, socket teardown, and verifier cleanup took {terminateElapsed.Elapsed}.");
        Assert.Equal(0, await fixture.CountSessionsAsync(readerName));
        await fixture.AssertNoFenceLocksAsync();
        await blockerTransaction.CommitAsync();
    }

    [Fact]
    public async Task Terminated_waiting_backend_never_returns_success_or_leaves_a_session()
    {
        await using var fixture = await Fixture.CreateAsync();
        await using var writer = await fixture.OpenOwnerConnectionAsync();
        await using var transaction = await writer.BeginTransactionAsync();
        await using (var command = new NpgsqlCommand("SELECT pg_catalog.pg_advisory_xact_lock(@key)", writer, transaction))
        {
            command.Parameters.AddWithValue("key", fixture.AdvisoryLockKey);
            await command.ExecuteNonQueryAsync();
        }

        const string readerName = "issue845-terminated-reader";
        var read = fixture.RunAsync(RuntimeA, applicationName: readerName);
        var pid = await fixture.WaitForBackendAsync(readerName);
        using var completionDeadline = new CancellationTokenSource(DurableSchemaPreflightVerifier.TotalTimeout);
        var terminateElapsed = Stopwatch.StartNew();
        await fixture.TerminateBackendAsync(pid);
        await Assert.ThrowsAnyAsync<Exception>(async () => await read);
        await fixture.WaitForSessionExitAsync(readerName, completionDeadline.Token);
        terminateElapsed.Stop();
        Assert.True(terminateElapsed.Elapsed < DurableSchemaPreflightVerifier.TotalTimeout,
            $"Waiting-backend termination, socket teardown, and verifier cleanup took {terminateElapsed.Elapsed}.");
        Assert.Equal(0, await fixture.CountSessionsAsync(readerName));
        await transaction.CommitAsync();
        await fixture.AssertNoFenceLocksAsync();
    }

    [Fact]
    public async Task Two_shared_preflights_finish_before_a_queued_writer_mutates_the_catalog()
    {
        await using var fixture = await Fixture.CreateAsync();
        await using var blocker = await fixture.OpenOwnerConnectionAsync();
        await using var blockerTransaction = await blocker.BeginTransactionAsync();
        await using (var lockCommand = new NpgsqlCommand(
            "LOCK TABLE appsurface_durable.store_metadata IN ACCESS EXCLUSIVE MODE", blocker, blockerTransaction))
        {
            await lockCommand.ExecuteNonQueryAsync();
        }

        const string firstName = "issue845-concurrent-reader-a";
        const string secondName = "issue845-concurrent-reader-b";
        const string writerName = "issue845-concurrent-writer";
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        var writerSettings = new NpgsqlConnectionStringBuilder(fixture.OwnerConnection)
        {
            ApplicationName = writerName,
            CommandTimeout = 10,
        };
        await using var writer = new NpgsqlConnection(writerSettings.ConnectionString);
        await writer.OpenAsync();
        await using var writerTransaction = await writer.BeginTransactionAsync();
        await using var writerLock = new NpgsqlCommand(
            "SELECT pg_catalog.pg_advisory_xact_lock(@key)", writer, writerTransaction);
        writerLock.Parameters.AddWithValue("key", fixture.AdvisoryLockKey);

        Task<DurablePreflightResult>? first = null;
        Task<DurablePreflightResult>? second = null;
        Task<int>? writerWait = null;
        var blockerReleased = false;
        var writerCommitted = false;
        try
        {
            first = fixture.RunAsync(RuntimeA, applicationName: firstName, cancellationToken: cancellation.Token);
            second = fixture.RunAsync(RuntimeB, applicationName: secondName, cancellationToken: cancellation.Token);

            // Relation waits prove both preflights already hold their session-level shared fence.
            await fixture.WaitForWaitEventAsync(firstName, "relation");
            await fixture.WaitForWaitEventAsync(secondName, "relation");
            Assert.Equal(2, await fixture.CountGrantedSharedFenceOwnersAsync(firstName, secondName));

            writerWait = writerLock.ExecuteNonQueryAsync();
            await fixture.WaitForWaitEventAsync(writerName, "advisory");
            Assert.False(writerWait.IsCompleted, "The exclusive writer must remain queued behind both shared fences.");

            await blockerTransaction.RollbackAsync();
            blockerReleased = true;
            var results = await Task.WhenAll(first, second);
            Assert.All(results, result => Assert.Empty(result.FailedChecks));
            await writerWait;

            // The writer's mutation follows both passing snapshots; a later preflight must observe it.
            await using (var mutation = new NpgsqlCommand($"ALTER ROLE {RuntimeB} BYPASSRLS", writer, writerTransaction))
            {
                await mutation.ExecuteNonQueryAsync();
            }
            await writerTransaction.CommitAsync();
            writerCommitted = true;
        }
        finally
        {
            cancellation.Cancel();
            if (!blockerReleased)
            {
                try { await blockerTransaction.RollbackAsync(); }
                catch (NpgsqlException) { }
                catch (InvalidOperationException) { }
            }

            if (first is not null && second is not null)
            {
                try { await Task.WhenAll(first, second); }
                catch (Exception) { /* Both verifier tasks are observed and drained. */ }
            }

            if (writerWait is not null)
            {
                try { await writerWait; }
                catch (NpgsqlException) { }
                catch (InvalidOperationException) { }
            }
            if (!writerCommitted)
            {
                try { await writerTransaction.RollbackAsync(); }
                catch (NpgsqlException) { }
                catch (InvalidOperationException) { }
            }
        }

        var afterWriter = await fixture.RunAsync(RuntimeA);
        Assert.Contains(afterWriter.FailedChecks, failure =>
            failure.StartsWith("runtime_role[pair=2,role=\"preflight_runtime_b\"]", StringComparison.Ordinal));
        await fixture.AssertNoFenceLocksAsync();
        Assert.Equal(0, await fixture.CountSessionsAsync(firstName));
        Assert.Equal(0, await fixture.CountSessionsAsync(secondName));
    }

    [Theory]
    [InlineData("ALTER DATABASE {database} OWNER TO preflight_runtime_a", "runtime_ownership", "runtime_ownership[pair=1,role=\"preflight_runtime_a\"]")]
    [InlineData("ALTER SCHEMA appsurface_durable OWNER TO preflight_runtime_a", "runtime_ownership", "runtime_ownership[pair=1,role=\"preflight_runtime_a\"]")]
    [InlineData("CREATE SEQUENCE appsurface_durable.issue845_first_runtime_owned_sequence; ALTER SEQUENCE appsurface_durable.issue845_first_runtime_owned_sequence OWNER TO preflight_runtime_a", "runtime_ownership", "runtime_ownership[pair=1,role=\"preflight_runtime_a\"]")]
    [InlineData("CREATE FUNCTION appsurface_durable.issue845_first_runtime_owned_function() RETURNS integer LANGUAGE sql AS 'SELECT 1'; ALTER FUNCTION appsurface_durable.issue845_first_runtime_owned_function() OWNER TO preflight_runtime_a", "runtime_ownership", "runtime_ownership[pair=1,role=\"preflight_runtime_a\"]")]
    public async Task First_pair_ownership_drift_is_reported_for_every_caller(string mutation, string category, string expectedPrefix)
    {
        var result = await RunSecondPairMutationAsync(mutation, category);

        Assert.Contains(category, result.FailedChecks.Select(CategoryOf), StringComparer.Ordinal);
        Assert.Contains(result.FailedChecks, failure =>
            failure.StartsWith(expectedPrefix, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(2, false)]
    public async Task Membership_under_noinherit_on_either_runtime_fails_for_every_connectable_caller(int pairIndex, bool dispatcherIsGrantedToRuntime)
    {
        await using var fixture = await Fixture.CreateAsync();
        var runtime = Fixture.RuntimeRole(pairIndex);
        var dispatcher = Fixture.DispatcherRole(pairIndex);
        var grant = dispatcherIsGrantedToRuntime
            ? $"GRANT {dispatcher} TO {runtime} WITH INHERIT FALSE"
            : $"GRANT {runtime} TO {dispatcher} WITH INHERIT FALSE";
        await fixture.MutateAsync($"ALTER ROLE {runtime} NOINHERIT; {grant}");

        var expected = $"role_membership[pair={pairIndex},role=\"{runtime}\"]";
        await AssertFailureForEveryCallerAsync(
            fixture, "role_membership", expectedFailurePrefix: expected);
    }

    [Theory]
    [InlineData("ALTER FUNCTION appsurface_durable.prune_runtime_heartbeats(interval,integer,text,uuid) RENAME TO missing_prune", "function_signature")]
    [InlineData("ALTER FUNCTION appsurface_durable.prune_runtime_heartbeats(interval,integer,text,uuid) SECURITY INVOKER", "security_definer")]
    [InlineData("ALTER FUNCTION appsurface_durable.prune_runtime_heartbeats(interval,integer,text,uuid) SET search_path = public", "search_path")]
    [InlineData("ALTER TABLE appsurface_durable.runtime_heartbeat NO FORCE ROW LEVEL SECURITY", "forced_rls")]
    [InlineData("ALTER ROLE preflight_runtime_a BYPASSRLS", "runtime_role")]
    [InlineData("GRANT TRUNCATE ON appsurface_durable.runtime_heartbeat TO preflight_runtime_a", "runtime_table_privileges")]
    public async Task Existing_singleton_guards_still_fail_closed(string mutation, string category)
    {
        var result = await RunSinglePairMutationAsync(mutation, category);
        Assert.Contains(category, result.FailedChecks.Select(CategoryOf), StringComparer.Ordinal);
    }

    [Theory]
    [InlineData("non-btree")]
    [InlineData("unique")]
    [InlineData("wrong-keys")]
    [InlineData("include")]
    [InlineData("expression")]
    [InlineData("predicate")]
    [InlineData("opclass")]
    [InlineData("ordering")]
    [InlineData("null-order")]
    public async Task Constructible_retention_index_shapes_fail_for_every_caller(string variant)
    {
        await using var fixture = await Fixture.CreateAsync();
        var createIndex = variant switch
        {
            "non-btree" =>
                "CREATE INDEX ix_runtime_heartbeat_retention ON appsurface_durable.runtime_heartbeat " +
                "USING gin (pg_catalog.to_tsvector('pg_catalog.simple'::pg_catalog.regconfig, worker_id))",
            "unique" =>
                "CREATE UNIQUE INDEX ix_runtime_heartbeat_retention ON appsurface_durable.runtime_heartbeat (last_heartbeat_at, worker_id)",
            "wrong-keys" =>
                "CREATE INDEX ix_runtime_heartbeat_retention ON appsurface_durable.runtime_heartbeat (worker_id, last_heartbeat_at)",
            "include" =>
                "CREATE INDEX ix_runtime_heartbeat_retention ON appsurface_durable.runtime_heartbeat (last_heartbeat_at, worker_id) INCLUDE (draining)",
            "expression" =>
                "CREATE INDEX ix_runtime_heartbeat_retention ON appsurface_durable.runtime_heartbeat (last_heartbeat_at, (pg_catalog.length(worker_id)))",
            "predicate" =>
                "CREATE INDEX ix_runtime_heartbeat_retention ON appsurface_durable.runtime_heartbeat (last_heartbeat_at, worker_id) WHERE draining IS FALSE",
            "opclass" =>
                "CREATE INDEX ix_runtime_heartbeat_retention ON appsurface_durable.runtime_heartbeat (last_heartbeat_at, worker_id pg_catalog.text_pattern_ops)",
            "ordering" =>
                "CREATE INDEX ix_runtime_heartbeat_retention ON appsurface_durable.runtime_heartbeat (last_heartbeat_at DESC, worker_id)",
            "null-order" =>
                "CREATE INDEX ix_runtime_heartbeat_retention ON appsurface_durable.runtime_heartbeat (last_heartbeat_at NULLS FIRST, worker_id)",
            _ => throw new ArgumentOutOfRangeException(nameof(variant), variant, "Unknown index shape."),
        };
        await fixture.MutateAsync(
            "DROP INDEX appsurface_durable.ix_runtime_heartbeat_retention; " + createIndex);

        await AssertFailureForEveryCallerAsync(fixture, "retention_index");
    }

    [Fact]
    public async Task Canceled_concurrent_retention_index_build_is_observed_invalid_not_ready_and_rejected()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.MutateAsync("DROP INDEX appsurface_durable.ix_runtime_heartbeat_retention");

        const string indexName = "ix_runtime_heartbeat_retention";
        const string builderName = "issue845-index-build";
        var blockerSettings = new NpgsqlConnectionStringBuilder(fixture.OwnerConnection)
        {
            Pooling = false,
            Timeout = 5,
            CommandTimeout = 5,
        };
        await using var blocker = new NpgsqlConnection(blockerSettings.ConnectionString);
        using var blockerOpenTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await blocker.OpenAsync(blockerOpenTimeout.Token);
        await using var blockerTransaction = await blocker.BeginTransactionAsync(blockerOpenTimeout.Token);
        await using (var tableLock = new NpgsqlCommand(
            "LOCK TABLE appsurface_durable.runtime_heartbeat IN ROW EXCLUSIVE MODE", blocker, blockerTransaction)
        {
            CommandTimeout = 5,
        })
        {
            await tableLock.ExecuteNonQueryAsync(blockerOpenTimeout.Token);
        }

        int blockerPid;
        await using (var pidCommand = new NpgsqlCommand(
            "SELECT pg_catalog.pg_backend_pid()", blocker, blockerTransaction)
        {
            CommandTimeout = 5,
        })
        {
            blockerPid = Convert.ToInt32(
                await pidCommand.ExecuteScalarAsync(blockerOpenTimeout.Token),
                System.Globalization.CultureInfo.InvariantCulture);
        }

        var buildSettings = new NpgsqlConnectionStringBuilder(fixture.OwnerConnection)
        {
            ApplicationName = builderName,
            Pooling = false,
            Timeout = 5,
            CommandTimeout = 15,
        };
        await using var builder = new NpgsqlConnection(buildSettings.ConnectionString);
        using var builderOpenTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await builder.OpenAsync(builderOpenTimeout.Token);
        await using var createIndex = new NpgsqlCommand(
            "CREATE INDEX CONCURRENTLY ix_runtime_heartbeat_retention " +
            "ON appsurface_durable.runtime_heartbeat (last_heartbeat_at, worker_id)", builder)
        {
            CommandTimeout = 15,
        };
        using var cancellation = new CancellationTokenSource();
        var buildTask = createIndex.ExecuteNonQueryAsync(cancellation.Token);
        var buildTaskObserved = false;
        Exception? primaryFailure = null;
        var cleanupFailures = new List<Exception>();

        try
        {
            using var waitTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var waitingOnPid = await fixture.WaitForIndexBuildWaiterAsync(
                builderName, indexName, waitTimeout.Token);
            Assert.Equal(blockerPid, waitingOnPid);

            using var beforeCancelTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var beforeCancel = await fixture.ReadIndexReadinessAsync(indexName, beforeCancelTimeout.Token);
            Assert.False(beforeCancel.Ready);
            Assert.False(beforeCancel.Valid);

            cancellation.Cancel();
            var cancellationError = await Record.ExceptionAsync(async () => await buildTask);
            buildTaskObserved = true;
            Assert.True(
                IsExpectedBuildCancellation(cancellationError),
                cancellationError?.ToString() ?? "The concurrent index build completed despite explicit cancellation.");

            using var afterCancelTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var afterCancel = await fixture.ReadIndexReadinessAsync(indexName, afterCancelTimeout.Token);
            Assert.False(afterCancel.Ready);
            Assert.False(afterCancel.Valid);
        }
        catch (Exception exception)
        {
            primaryFailure = exception;
        }
        finally
        {
            cancellation.Cancel();
            if (!buildTaskObserved)
            {
                var buildCleanupError = await Record.ExceptionAsync(async () => await buildTask);
                if (!IsExpectedBuildCancellation(buildCleanupError))
                {
                    cleanupFailures.Add(
                        buildCleanupError ??
                        new InvalidOperationException("The concurrent index build completed without observed cancellation."));
                }
            }

            var closeError = await Record.ExceptionAsync(async () => await builder.CloseAsync());
            if (closeError is not null)
            {
                cleanupFailures.Add(closeError);
            }

            using var rollbackTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var rollbackError = await Record.ExceptionAsync(
                async () => await blockerTransaction.RollbackAsync(rollbackTimeout.Token));
            if (rollbackError is not null)
            {
                cleanupFailures.Add(rollbackError);
            }

            using var sessionExitTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var sessionExitError = await Record.ExceptionAsync(
                async () => await fixture.WaitForSessionExitAsync(builderName, sessionExitTimeout.Token));
            if (sessionExitError is not null)
            {
                cleanupFailures.Add(sessionExitError);
            }
        }

        var failures = new List<Exception>();
        if (primaryFailure is not null)
        {
            failures.Add(primaryFailure);
        }
        failures.AddRange(cleanupFailures);
        if (failures.Count == 1)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
        }
        if (failures.Count > 1)
        {
            throw new AggregateException("The canceled index build assertion or cleanup failed.", failures);
        }

        await AssertFailureForEveryCallerAsync(fixture, "retention_index");
    }

    private static bool IsExpectedBuildCancellation(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is OperationCanceledException ||
                current is PostgresException { SqlState: "57014" })
            {
                return true;
            }
        }

        return false;
    }

    [Theory]
    [InlineData("wrong-arguments")]
    [InlineData("wrong-result")]
    [InlineData("procedure")]
    [InlineData("set-returning")]
    public async Task Prune_routine_argument_result_kind_and_set_shapes_fail_for_every_caller(string shape)
    {
        await using var fixture = await Fixture.CreateAsync();
        var replacement = shape switch
        {
            "wrong-arguments" =>
                "CREATE FUNCTION appsurface_durable.prune_runtime_heartbeats(p_maximum_rows integer) RETURNS integer " +
                "LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, appsurface_durable, pg_temp AS 'SELECT 0'; " +
                "ALTER FUNCTION appsurface_durable.prune_runtime_heartbeats(integer) OWNER TO preflight_migration_owner; " +
                "REVOKE ALL ON FUNCTION appsurface_durable.prune_runtime_heartbeats(integer) FROM PUBLIC; " +
                "GRANT EXECUTE ON FUNCTION appsurface_durable.prune_runtime_heartbeats(integer) TO preflight_runtime_a, preflight_runtime_b;",
            "wrong-result" =>
                "CREATE FUNCTION appsurface_durable.prune_runtime_heartbeats(interval, integer, text, uuid) RETURNS bigint " +
                "LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, appsurface_durable, pg_temp AS 'SELECT 0::bigint'; " +
                "ALTER FUNCTION appsurface_durable.prune_runtime_heartbeats(interval, integer, text, uuid) OWNER TO preflight_migration_owner; " +
                "REVOKE ALL ON FUNCTION appsurface_durable.prune_runtime_heartbeats(interval, integer, text, uuid) FROM PUBLIC; " +
                "GRANT EXECUTE ON FUNCTION appsurface_durable.prune_runtime_heartbeats(interval, integer, text, uuid) TO preflight_runtime_a, preflight_runtime_b;",
            "set-returning" =>
                "CREATE FUNCTION appsurface_durable.prune_runtime_heartbeats(interval, integer, text, uuid) RETURNS SETOF integer " +
                "LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, appsurface_durable, pg_temp AS 'SELECT 0'; " +
                "ALTER FUNCTION appsurface_durable.prune_runtime_heartbeats(interval, integer, text, uuid) OWNER TO preflight_migration_owner; " +
                "REVOKE ALL ON FUNCTION appsurface_durable.prune_runtime_heartbeats(interval, integer, text, uuid) FROM PUBLIC; " +
                "GRANT EXECUTE ON FUNCTION appsurface_durable.prune_runtime_heartbeats(interval, integer, text, uuid) TO preflight_runtime_a, preflight_runtime_b;",
            "procedure" =>
                "CREATE PROCEDURE appsurface_durable.prune_runtime_heartbeats(interval, integer, text, uuid) " +
                "LANGUAGE plpgsql AS 'BEGIN NULL; END;'; " +
                "ALTER PROCEDURE appsurface_durable.prune_runtime_heartbeats(interval, integer, text, uuid) OWNER TO preflight_migration_owner; " +
                "REVOKE ALL ON PROCEDURE appsurface_durable.prune_runtime_heartbeats(interval, integer, text, uuid) FROM PUBLIC;",
            _ => throw new ArgumentOutOfRangeException(nameof(shape), shape, "Unknown routine shape."),
        };
        await fixture.MutateAsync(
            "ALTER FUNCTION appsurface_durable.prune_runtime_heartbeats(interval, integer, text, uuid) " +
            "RENAME TO issue845_original_prune; " +
            "DROP FUNCTION appsurface_durable.issue845_original_prune(interval, integer, text, uuid); " +
            replacement);

        await AssertFailureForEveryCallerAsync(fixture, "function_signature");
    }

    [Fact]
    public void Catalog_projection_rejects_unknown_duplicate_and_unconstructible_raw_target_shapes()
    {
        var request = CreateRequest();
        Assert.Equal(new[] { "catalog_result" }, DurableSchemaPreflightVerifier.MapCatalogResult(null, request));
        Assert.Equal(new[] { "catalog_result" }, DurableSchemaPreflightVerifier.MapCatalogResult(new[] { "role_resolution", "unexpected" }, request));
        Assert.Equal(new[] { "catalog_result" }, DurableSchemaPreflightVerifier.MapCatalogResult(new[] { "role_resolution", "role_resolution" }, request));

        var mapped = DurableSchemaPreflightVerifier.MapCatalogResult(
            new[] { "due_health_acl:2", "runtime_table_privileges:2", "function_acl:1", "runtime_role:1" }, request);
        Assert.Equal(new[]
        {
            "runtime_role[pair=1,role=\"preflight_runtime_a\"]",
            "function_acl[pair=1,role=\"preflight_runtime_a\"]",
            "runtime_table_privileges[pair=2,role=\"preflight_runtime_b\"]",
            "due_health_acl[pair=2,role=\"preflight_runtime_b\"]",
        }, mapped);
    }

    [Fact]
    public async Task Exact_role_set_predicate_checks_null_empty_public_missing_extra_duplicate_and_ordered_sets()
    {
        await using var fixture = await Fixture.CreateAsync();
        var cases = new (uint[]? Targets, uint[] Expected, bool Pass, string Name)[]
        {
            (null, [101, 202], false, "null"),
            ([], [101, 202], false, "empty"),
            ([0, 101, 202], [101, 202], false, "PUBLIC"),
            ([202], [101, 202], false, "missing-first"),
            ([101], [101, 202], false, "missing-second"),
            ([101, 202, 303], [101, 202], false, "extra-unresolved"),
            ([101, 101, 202], [101, 202], false, "duplicate"),
            ([202, 101], [101, 202], true, "unordered-exact"),
        };

        foreach (var item in cases)
        {
            Assert.Equal(item.Pass, await fixture.EvaluateRoleSetAsync(item.Targets, item.Expected));
        }
    }

    [Fact]
    public void Session_settings_disable_pooling_enlistment_and_multiplexing_and_bound_driver_timeouts()
    {
        var settings = DurableSchemaPreflightVerifier.CreateSessionSettings(
            "Host=localhost;Database=appsurface_durable;Username=appsurface;Pooling=true;Enlist=true;Multiplexing=true;Timeout=0;Command Timeout=0");

        Assert.False(settings.Pooling);
        Assert.False(settings.Enlist);
        Assert.False(settings.Multiplexing);
        Assert.Equal(-1, settings.CancellationTimeout);
        Assert.Equal(28, settings.Timeout);
        Assert.Equal(28, settings.CommandTimeout);
    }

    private async Task<DurablePreflightResult> RunTimedAsync(
        Fixture fixture,
        string role,
        int pairCount,
        DurablePreflightRequest? request = null)
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        // Client disposal cannot acknowledge when PostgreSQL removes the backend from pg_stat_activity.
        var result = await fixture.RunAndObserveSessionExitAsync(role, request);
        timer.Stop();
        _output.WriteLine(
            $"issue845 stage=preflight pair_count={pairCount} caller={role} elapsed_ms={timer.Elapsed.TotalMilliseconds:F3}");
        return result;
    }

    private static async Task AssertFailureForEveryCallerAsync(
        Fixture fixture,
        string category,
        string? expectedFailurePrefix = null,
        string[]? callers = null,
        DurablePreflightRequest? request = null,
        IReadOnlyDictionary<string, string>? unavailableCallers = null)
    {
        var catalogBefore = await fixture.ReadCatalogSignatureAsync();
        foreach (var caller in callers ?? [RuntimeA, RuntimeB, Owner])
        {
            if (unavailableCallers is not null &&
                unavailableCallers.TryGetValue(caller, out var unavailableSqlState))
            {
                await AssertConnectionRejectedAsync(fixture, caller, unavailableSqlState);
                continue;
            }

            var result = await fixture.RunAndObserveSessionExitAsync(caller, request);
            Assert.Contains(result.FailedChecks, failure => CategoryOf(failure) == category);
            if (expectedFailurePrefix is not null)
            {
                Assert.Contains(result.FailedChecks, failure =>
                    failure.StartsWith(expectedFailurePrefix, StringComparison.Ordinal));
            }
        }

        Assert.Equal(catalogBefore, await fixture.ReadCatalogSignatureAsync());
        await fixture.AssertNoFenceLocksAsync();
        Assert.Equal(0, await fixture.CountPreflightSessionsAsync());
    }

    /// <summary>Checks the expected rejection and observes backend exit within one original total deadline.</summary>
    /// <param name="fixture">Owns the database, caller and server-side session observations.</param>
    /// <param name="caller">Exact fixture role whose connection must be rejected.</param>
    /// <param name="expectedSqlState">Required server rejection code.</param>
    /// <param name="sessionObserved">Optional regression barrier after a visible backend; cannot certify exit or suppress failure.</param>
    /// <param name="cancellationToken">Optional caller deadline combined with the existing total timeout; never renewed by observation.</param>
    private static async Task AssertConnectionRejectedAsync(
        Fixture fixture,
        string caller,
        string expectedSqlState,
        Func<Task>? sessionObserved = null,
        CancellationToken cancellationToken = default)
    {
        using var completionDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        completionDeadline.CancelAfter(DurableSchemaPreflightVerifier.TotalTimeout);
        var exception = await Record.ExceptionAsync(async () =>
            await fixture.RunAsync(caller, cancellationToken: completionDeadline.Token));
        Assert.NotNull(exception);
        Assert.IsAssignableFrom<NpgsqlException>(exception);
        var serverError = exception as PostgresException ??
            (exception as NpgsqlException)?.InnerException as PostgresException;
        Assert.NotNull(serverError);
        Assert.Equal(expectedSqlState, serverError.SqlState);
        await fixture.AssertNoFenceLocksAsync();
        // Client disposal is one-way; observe the server's backend exit within the original total budget.
        await fixture.WaitForSessionExitAsync($"issue845-{caller}", completionDeadline.Token, sessionObserved);
        Assert.Equal(0, await fixture.CountSessionsAsync($"issue845-{caller}"));
    }

    private static async Task<DurablePreflightResult> RunMutationForCallersAsync(
        Fixture fixture,
        string mutation,
        string? expectedCategory,
        string primaryCaller,
        string[] callers)
    {
        var catalogBefore = await fixture.ReadCatalogSignatureAsync();
        DurablePreflightResult? primaryResult = null;
        foreach (var caller in callers)
        {
            var unavailableState = ExpectedMutationConnectionFailure(mutation, caller);
            if (unavailableState is not null)
            {
                await AssertConnectionRejectedAsync(fixture, caller, unavailableState);
                continue;
            }

            var result = await fixture.RunAndObserveSessionExitAsync(caller);
            Assert.NotEmpty(result.FailedChecks);
            if (expectedCategory is not null)
            {
                Assert.Contains(expectedCategory, result.FailedChecks.Select(CategoryOf), StringComparer.Ordinal);
            }
            if (caller == primaryCaller)
            {
                primaryResult = result;
            }
        }

        Assert.NotNull(primaryResult);
        Assert.Equal(catalogBefore, await fixture.ReadCatalogSignatureAsync());
        await fixture.AssertNoFenceLocksAsync();
        Assert.Equal(0, await fixture.CountPreflightSessionsAsync());
        return primaryResult!;
    }

    private static string? ExpectedMutationConnectionFailure(string mutation, string caller)
    {
        if (mutation.Contains($"ALTER ROLE {caller} NOLOGIN", StringComparison.Ordinal))
        {
            return "28000";
        }

        if (mutation.Contains($"ALTER ROLE {caller} RENAME TO", StringComparison.Ordinal))
        {
            return "28P01";
        }

        if (mutation.Contains($"REVOKE USAGE ON SCHEMA appsurface_durable FROM {caller}", StringComparison.Ordinal) ||
            mutation.Contains($"REVOKE ALL ON SCHEMA appsurface_durable FROM {caller}", StringComparison.Ordinal) ||
            (caller == Owner && mutation.Contains("ALTER SCHEMA appsurface_durable OWNER TO preflight_runtime_", StringComparison.Ordinal)))
        {
            return "42501";
        }

        return null;
    }

    internal static async Task<DurablePreflightResult> RunSinglePairMutationAsync(
        string mutation,
        string? expectedCategory = null)
    {
        await using var fixture = await Fixture.CreateAsync(pairCount: 1);
        await fixture.MutateAsync(mutation);
        return await RunMutationForCallersAsync(
            fixture, mutation, expectedCategory, RuntimeA, [RuntimeA, Owner]);
    }

    internal static async Task<DurablePreflightResult> RunSecondPairMutationAsync(
        string mutation,
        string? expectedCategory = null)
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.MutateAsync(mutation);
        return await RunMutationForCallersAsync(
            fixture, mutation, expectedCategory, RuntimeA, [RuntimeA, RuntimeB, Owner]);
    }

    [Fact]
    public async Task Fixtures_reuse_one_server_and_leave_no_roles_or_database_behind()
    {
        string firstServer;
        string firstDatabase;
        await using (var first = await Fixture.CreateAsync(pairCount: 1))
        {
            var connection = new NpgsqlConnectionStringBuilder(first.OwnerConnection);
            firstServer = $"{connection.Host}:{connection.Port}";
            firstDatabase = connection.Database!;
            await first.MutateAsync(
                "ALTER ROLE preflight_runtime_a RENAME TO preflight_runtime_a_renamed; " +
                "CREATE ROLE preflight_left_behind NOLOGIN; " +
                "ALTER DATABASE {database} OWNER TO preflight_left_behind");
        }

        await using var second = await Fixture.CreateAsync(pairCount: 1);
        var secondConnection = new NpgsqlConnectionStringBuilder(second.OwnerConnection);

        // A discarded server is replaced by a new container on a new port, so the same address proves reuse.
        Assert.Equal(firstServer, $"{secondConnection.Host}:{secondConnection.Port}");
        Assert.NotEqual(firstDatabase, secondConnection.Database);
        Assert.Equal(0L, await second.CountAsync(
            "SELECT count(*) FROM pg_catalog.pg_roles WHERE rolname IN ('preflight_runtime_a_renamed', 'preflight_left_behind')"));
        Assert.Equal(0L, await second.CountAsync(
            "SELECT count(*) FROM pg_catalog.pg_database WHERE datname = @name", firstDatabase));
        Assert.Empty((await second.RunAsync(RuntimeA)).FailedChecks);
    }

    internal static string CategoryOf(string failure) => failure.Split('[', 2)[0];

    private static DurablePreflightRequest CreateRequest()
    {
        var json = SerializeRolePairs([RuntimeA, RuntimeB]);
        return new DurablePreflightRequest(DurableRoleManifest.Parse(Encoding.UTF8.GetBytes(json)), Owner);
    }

    /// <summary>Builds the same ordered role manifest for the SQL recipe, file inputs and in-memory requests.</summary>
    private static string SerializeRolePairs(IEnumerable<string> runtimeRoles)
    {
        var pairs = runtimeRoles.Select((runtime, index) => new
        {
            dispatcher = Fixture.DispatcherRole(index + 1),
            runtime,
            dispatcher_profile = index == 0 ? "full" : "work_only",
        });
        return System.Text.Json.JsonSerializer.Serialize(new { version = 1, pairs });
    }
}
