using System.Diagnostics;
using System.Text.Json;
using ForgeTrust.AppSurface.Durable;
using ForgeTrust.AppSurface.Durable.PostgreSql;
using ForgeTrust.AppSurface.Durable.Provider;
using Npgsql;

namespace ForgeTrust.AppSurface.Durable.PostgreSql.Tests;

[Collection("PostgreSQL reference evidence")]
public sealed class PostgreSqlDurableWorkExecutionProcessTests
{
    private static readonly DateTimeOffset Anchor = new(2030, 1, 2, 3, 4, 5, TimeSpan.Zero);
    private static readonly DateTimeOffset Deadline = Anchor.AddHours(1);
    private static readonly DurableProviderSafety[] SafetyClasses = Enum.GetValues<DurableProviderSafety>();
    private static readonly ExecutionCheckpoint[] Checkpoints = Enum.GetValues<ExecutionCheckpoint>();

    public static IEnumerable<object[]> CrashCases =>
        from checkpoint in Checkpoints
        from safety in SafetyClasses
        from afterCutoff in new[] { false, true }
        select new object[] { checkpoint, safety, afterCutoff };

    [Theory]
    [MemberData(nameof(CrashCases))]
    public async Task FreshProcessLoss_RecoversFromDatabaseTruthAtEachCheckpoint(
        ExecutionCheckpoint checkpoint,
        DurableProviderSafety safety,
        bool afterCutoff)
    {
        await using var lab = await Lab.CreateAsync(safety);
        var accepted = await lab.Client.EnqueueAsync(lab.Request);
        Assert.True(accepted.IsSuccess, accepted.Problem?.Problem);
        var acceptance = accepted.Value!;

        var report = await RunUntilCheckpointAndTerminateAsync(
            lab.Database.ConnectionString,
            lab.Epoch,
            lab.StoreId,
            safety,
            lab.ScopeId,
            acceptance.WorkId,
            checkpoint);

        Assert.Equal(checkpoint.ToString(), report.Checkpoint);
        Assert.Equal(lab.ScopeId.Value, report.ScopeId);
        Assert.Equal(acceptance.WorkId.Value, report.WorkId);
        Assert.Equal(1, report.AttemptNumber);

        var wasAdmitted = checkpoint >= ExecutionCheckpoint.AfterAdmission;
        var providerWasInvoked = checkpoint is ExecutionCheckpoint.AfterProviderMutation or ExecutionCheckpoint.BeforeCompletion;
        Assert.Equal(wasAdmitted, report.InvocationAdmitted);
        Assert.Equal(wasAdmitted, report.ExactPermitReplayAttempted);
        Assert.False(report.ExactPermitReplayAdmitted);
        Assert.Equal(checkpoint == ExecutionCheckpoint.BeforePermit, report.ProviderKey is null);

        var beforeRestart = await ReadCheckpointAsync(lab, acceptance.WorkId);
        Assert.Equal(providerWasInvoked ? 1 : 0, beforeRestart.ProviderKeys.Length);
        Assert.Equal(providerWasInvoked ? 1L : 0L, beforeRestart.AppliedEffects);
        Assert.Equal(wasAdmitted ? 1L : 0L, beforeRestart.AdmissionMarkers);

        var retrySafe = safety is DurableProviderSafety.Idempotent or DurableProviderSafety.ProviderKeyed;
        var canRecover = !afterCutoff && (!wasAdmitted || retrySafe);
        var restartTime = afterCutoff
            ? Deadline.AddTicks(10)
            : report.LeaseExpiresAtUtc.AddTicks(10);
        Assert.Equal(afterCutoff, restartTime >= Deadline);
        await lab.Database.SetExecutionTimeAsync(restartTime);

        var candidate = Assert.Single(await lab.Store.DiscoverAsync(10));
        var recovered = await lab.Store.TryClaimAsync(candidate, "issue765-fresh-restart");
        if (!canRecover)
        {
            Assert.Null(recovered);
            var stored = await ReadCheckpointAsync(lab, acceptance.WorkId);
            Assert.Equal(
                wasAdmitted ? DurableProblemCodes.AmbiguousExternalOutcome : DurableProblemCodes.ExecutionDeadlineReached,
                stored.TerminalCode);
            Assert.Equal(wasAdmitted, ParseWorkState(stored.State) == DurableWorkState.Suspended);
            Assert.Equal(beforeRestart.ProviderKeys.Length, stored.ProviderKeys.Length);
            Assert.Equal(beforeRestart.AppliedEffects, stored.AppliedEffects);
            return;
        }

        Assert.NotNull(recovered);
        Assert.Equal(report.ActivityId, recovered.ActivityId);
        Assert.Equal(2, recovered.AttemptNumber);
        Assert.NotNull(recovered.Execution);
        Assert.Equal(Anchor.AddSeconds(2), recovered.Execution!.NextEligibilityAtUtc);

        var registration = ExecutionCheckpointHost.CreateRegistration(safety, lab.Database.DataSource);
        var permit = await lab.Store.TryAcquireEffectPermitAsync(recovered);
        Assert.NotNull(permit);
        Assert.True(await lab.Store.TryAdmitInvocationAsync(permit!));
        var prepared = DurableProviderWorkAdapter.Prepare(
            registration,
            EmptyServiceProvider.Instance,
            permit!.Claim.ToProviderClaim());
        var result = await prepared.InvokeAsync();
        var completion = await lab.Store.RecordCompletionAsync(
            permit.Claim,
            new PostgreSqlWorkCompletion(
                PostgreSqlWorkCompletionKind.Succeeded,
                "issue765-process-proof-completed",
                "{}",
                result));
        Assert.Equal(DurableWorkState.Succeeded, completion.State);

        var invocationFacts = await ReadCheckpointAsync(lab, acceptance.WorkId);
        Assert.Equal(providerWasInvoked ? 2 : 1, invocationFacts.ProviderKeys.Length);
        Assert.Equal(1L, invocationFacts.AppliedEffects);
        Assert.Equal(1, invocationFacts.ProviderKeyCount);
        Assert.All(invocationFacts.ProviderKeys, key => Assert.Equal(invocationFacts.ProviderKeys[0], key));
        Assert.All(invocationFacts.ActivityIds, activityId => Assert.Equal(report.ActivityId, activityId));
        var expectedAttempts = providerWasInvoked ? new[] { 1, 2 } : [2];
        Assert.Equal(expectedAttempts, invocationFacts.AttemptNumbers);
        if (report.ProviderKey is not null)
        {
            Assert.All(invocationFacts.ProviderKeys, key => Assert.Equal(report.ProviderKey, key));
        }

        // Each admitted permit retains its own marker; replaying its exact prior permit never adds one.
        Assert.Equal(wasAdmitted ? 2L : 1L, invocationFacts.AdmissionMarkers);
    }

    private static async ValueTask<ExecutionCheckpointReport> RunUntilCheckpointAndTerminateAsync(
        string connectionString,
        Guid runtimeEpoch,
        Guid storeId,
        DurableProviderSafety safety,
        DurableScopeId scopeId,
        DurableWorkId workId,
        ExecutionCheckpoint checkpoint)
    {
        var startInfo = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        startInfo.ArgumentList.Add(typeof(ExecutionCheckpointHost).Assembly.Location);
        startInfo.ArgumentList.Add("execution-checkpoint");
        startInfo.ArgumentList.Add(runtimeEpoch.ToString("D"));
        startInfo.ArgumentList.Add(storeId.ToString("D"));
        startInfo.ArgumentList.Add(safety.ToString());
        startInfo.ArgumentList.Add(scopeId.Value);
        startInfo.ArgumentList.Add(workId.Value);
        startInfo.ArgumentList.Add(checkpoint.ToString());
        startInfo.Environment["APPSURFACE_POSTGRES_REFERENCE_CONNECTION"] = connectionString;

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("The execution-checkpoint child process could not start.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var standardErrorDrain = process.StandardError.ReadToEndAsync();
        try
        {
            var line = await process.StandardOutput.ReadLineAsync(timeout.Token);
            if (string.IsNullOrWhiteSpace(line))
            {
                await process.WaitForExitAsync(timeout.Token);
                _ = await standardErrorDrain.WaitAsync(timeout.Token);
                throw new InvalidOperationException(
                    $"The execution-checkpoint child exited before {checkpoint} (exit code {process.ExitCode}).");
            }

            var report = JsonSerializer.Deserialize<ExecutionCheckpointReport>(line)
                ?? throw new InvalidOperationException("The execution-checkpoint child returned an invalid report.");
            await KillAndWaitAsync(process, timeout.Token);
            _ = await standardErrorDrain.WaitAsync(timeout.Token);
            return report;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            throw new TimeoutException($"The execution-checkpoint child did not reach {checkpoint} within 30 seconds.");
        }
        finally
        {
            if (!process.HasExited)
            {
                using var cleanupTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await KillAndWaitAsync(process, cleanupTimeout.Token);
            }
        }
    }

    private static async ValueTask KillAndWaitAsync(Process process, CancellationToken cancellationToken)
    {
        if (!process.HasExited)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) when (process.HasExited)
            {
                return;
            }
        }

        await process.WaitForExitAsync(cancellationToken);
    }

    // Read once on each side of recovery. Keep scope transaction-local and observe the
    // work, its admission markers and the independent provider ledger in one SQL snapshot.
    private static async ValueTask<CheckpointFacts> ReadCheckpointAsync(Lab lab, DurableWorkId workId)
    {
        await using var connection = await lab.Database.DataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var batch = new NpgsqlBatch(connection, transaction);
        var scope = new NpgsqlBatchCommand("SELECT set_config('appsurface_durable.scope_id', @scope_id, true)");
        scope.Parameters.AddWithValue("scope_id", lab.ScopeId.Value);
        batch.BatchCommands.Add(scope);
        var facts = new NpgsqlBatchCommand("""
            SELECT w.state, w.terminal_code,
                   (SELECT count(*) FROM appsurface_durable.effect_permit
                    WHERE scope_id = w.scope_id AND work_id = w.work_id AND invocation_admitted_at IS NOT NULL),
                   (SELECT count(*) FROM public.issue765_provider_effect WHERE applied),
                   ledger.*
            FROM appsurface_durable.work AS w
            CROSS JOIN (
                SELECT count(DISTINCT provider_key),
                       COALESCE(array_agg(provider_key ORDER BY invocation_id), ARRAY[]::text[]),
                       COALESCE(array_agg(activity_id ORDER BY invocation_id), ARRAY[]::text[]),
                       COALESCE(array_agg(attempt_number ORDER BY invocation_id), ARRAY[]::integer[])
                FROM public.issue765_provider_invocation
            ) AS ledger
            WHERE w.scope_id = @scope_id AND w.work_id = @work_id
            """);
        facts.Parameters.AddWithValue("scope_id", lab.ScopeId.Value);
        facts.Parameters.AddWithValue("work_id", workId.Value);
        batch.BatchCommands.Add(facts);

        await using var reader = await batch.ExecuteReaderAsync();
        Assert.True(await reader.NextResultAsync());
        Assert.True(await reader.ReadAsync());
        return new CheckpointFacts(
            reader.GetString(0),
            reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.GetInt64(2),
            reader.GetInt64(3),
            reader.GetInt64(4),
            reader.GetFieldValue<string[]>(5),
            reader.GetFieldValue<string[]>(6),
            reader.GetFieldValue<int[]>(7));
    }

    private static DurableWorkState ParseWorkState(string persistedState) => persistedState switch
    {
        "failed" => DurableWorkState.FailedTerminal,
        "suspended_ambiguous_external_outcome" or "suspended_reconciliation_required"
            or "suspended_manual_resolution" or "suspended_contract_unavailable" => DurableWorkState.Suspended,
        _ => throw new InvalidOperationException("The recovered Work is not in a terminal or suspended state."),
    };

    private sealed record CheckpointFacts(
        string State,
        string? TerminalCode,
        long AdmissionMarkers,
        long AppliedEffects,
        long ProviderKeyCount,
        string[] ProviderKeys,
        string[] ActivityIds,
        int[] AttemptNumbers);

    private sealed class Lab : IAsyncDisposable
    {
        private Lab(
            PostgreSqlIntegrationTestDatabase database,
            Guid epoch,
            Guid storeId,
            DurableScopeId scopeId,
            DurableWorkRequest request,
            PostgreSqlDurableWorkClient client,
            PostgreSqlDurableWorkStore store)
        {
            Database = database;
            Epoch = epoch;
            StoreId = storeId;
            ScopeId = scopeId;
            Request = request;
            Client = client;
            Store = store;
        }

        internal PostgreSqlIntegrationTestDatabase Database { get; }

        internal Guid Epoch { get; }

        internal Guid StoreId { get; }

        internal DurableScopeId ScopeId { get; }

        internal DurableWorkRequest Request { get; }

        internal PostgreSqlDurableWorkClient Client { get; }

        internal PostgreSqlDurableWorkStore Store { get; }

        internal static async Task<Lab> CreateAsync(DurableProviderSafety safety)
        {
            var database = await PostgreSqlIntegrationTestDatabase.TryCreateAsync();
            try
            {
                var schema = new PostgreSqlDurableRuntimeSchemaManager(database.DataSource);
                await schema.ApplyAsync();
                await database.SetExecutionTimeAsync(Anchor);
                var epoch = Guid.NewGuid();
                await schema.InitializeRuntimeEpochAsync(epoch, "issue765-process-proof", "initial-activation");
                Guid storeId;
                await using (var setup = database.DataSource.CreateCommand("""
                    CREATE TABLE public.issue765_provider_invocation (
                        invocation_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                        provider_key text NOT NULL,
                        activity_id text NOT NULL,
                        attempt_number integer NOT NULL
                    );
                    CREATE TABLE public.issue765_provider_effect (
                        provider_key text PRIMARY KEY,
                        activity_id text NOT NULL,
                        applied boolean NOT NULL
                    );
                    SELECT store_id FROM appsurface_durable.store_metadata WHERE singleton;
                    """))
                {
                    storeId = Assert.IsType<Guid>(await setup.ExecuteScalarAsync());
                }

                var scopeId = new DurableScopeId($"issue765-process-{Guid.NewGuid():N}");
                var registration = ExecutionCheckpointHost.CreateRegistration(safety, database.DataSource);
                var registry = new DurableWorkRegistry([registration]);
                var retry = new DurableWorkRetryPolicy(
                    maximumAttempts: 3,
                    maximumElapsedTime: TimeSpan.FromDays(1),
                    initialRetryDelay: TimeSpan.FromSeconds(1),
                    maximumRetryDelay: TimeSpan.FromMinutes(1),
                    leaseDuration: TimeSpan.FromSeconds(5),
                    renewalCadence: TimeSpan.FromSeconds(1),
                    maximumLeaseLifetime: TimeSpan.FromMinutes(1),
                    backoffAlgorithm: "exponential-v1");
                var attemptPlan = new DurableAttemptPlan(
                    "attempt-plan-v1",
                    [TimeSpan.Zero, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)],
                    TimeSpan.FromHours(2));
                var executionPolicy = DurableWorkExecutionPolicy.ForAttemptPlan(retry, attemptPlan);
                var request = DurableWorkRequest.CreateWithExecutionPolicy(
                    scopeId,
                    new DurableCommandId($"command-{Guid.NewGuid():N}"),
                    $"key-{Guid.NewGuid():N}",
                    registration.WorkName,
                    registration.WorkVersion,
                    registration.WorkCodec.EncodeObject(new byte[] { 7, 6, 5 }),
                    safety,
                    executionPolicy,
                    new DurableExecutionDeadline(Deadline));
                var options = new PostgreSqlDurableWorkOptions(epoch, storeId);
                return new Lab(
                    database,
                    epoch,
                    storeId,
                    scopeId,
                    request,
                    new PostgreSqlDurableWorkClient(database.DataSource, registry, options),
                    new PostgreSqlDurableWorkStore(database.DataSource, epoch));
            }
            catch
            {
                await database.DisposeAsync();
                throw;
            }
        }

        public ValueTask DisposeAsync() => Database.DisposeAsync();
    }

    private sealed class EmptyServiceProvider : IServiceProvider
    {
        internal static EmptyServiceProvider Instance { get; } = new();

        public object? GetService(Type serviceType) => null;
    }
}
