using Npgsql;

namespace ForgeTrust.AppSurface.PostgreSql.Testing.Tests;

// Share the xUnit class with the initialization test. A queued writer blocks the next reader.
public sealed partial class PostgreSqlFixtureIntegrationTests
{
    [SkippableFact]
    public async Task CatalogKey_PartitionsProjectsAndFollowsTemplatesAndCleanup()
    {
        var connection = await PostgreSqlTestServer.GetRequiredConnectionStringAsync();
        const long key = 5_300_219_492_281_003;
        var fixture = new PostgreSqlFixture(key);
        var independent = new PostgreSqlFixture(key + 1);
        var prefix = PostgreSqlTestServer.NewPrefix("project_template");
        var first = true;
        Task RunCloneAsync(CancellationToken token) => fixture.RunFromTemplateAsync(connection, "project_case", prefix,
            (_, _) =>
            {
                Assert.True(first);
                first = false;
                return Task.CompletedTask;
            }, (_, _) => Task.CompletedTask, token);

        try
        {
            await AssertBlockedAsync(connection, key, token => fixture.RunFreshAsync(connection, "shared_key",
                (_, _) => Task.CompletedTask, token), token =>
                independent.RunFreshAsync(connection, "other_project", (_, _) => Task.CompletedTask, token));
            await AssertBlockedAsync(connection, key, RunCloneAsync);
            await AssertBlockedAsync(connection, key, RunCloneAsync);
            await AssertBlockedAsync(connection, key, token => fixture.CleanupAllAsync(token).AsTask());
            Assert.False(first);
        }
        finally
        {
            await PostgreSqlTestServer.CleanupAsync(fixture);
            await PostgreSqlTestServer.CleanupAsync(independent);
        }
    }

    [SkippableFact]
    public async Task ExplicitLease_PropagatesKeyToDescendantsAndOutlivesFixtureCleanup()
    {
        var connection = await PostgreSqlTestServer.GetRequiredConnectionStringAsync();
        const long key = long.MinValue;
        var fixture = new PostgreSqlFixture(key);
        await using var parent = await fixture.CreateLeaseAsync(connection, "key_parent");
        await using var child = await parent.CloneAsync("key_child");
        await PostgreSqlTestServer.CleanupAsync(fixture);
        Assert.True(parent.HasRegisteredClones);
        await AssertBlockedAsync(connection, key, token => child.DropAsync(token).AsTask());
        Assert.False(parent.HasRegisteredClones);
        Assert.False(await PostgreSqlTestServer.DatabaseExistsAsync(connection, child.Name));
    }

    [SkippableFact]
    public async Task ClusterReaders_CoexistAndExcludeWritersUntilReleasedEvenOnError()
    {
        var connection = await PostgreSqlTestServer.GetRequiredConnectionStringAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        var marker = new InvalidOperationException("reader failed");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PostgreSqlFixture.WithClusterReadLockAsync(connection, async readerToken =>
            {
                Assert.Equal(token, readerToken);
                var settings = PostgreSqlTestServer.NonPooledSettings(connection, "postgres");
                Assert.True(await PostgreSqlTestServer.ReadScalarAsync<bool>(settings.ConnectionString,
                    $"SELECT pg_catalog.pg_try_advisory_lock_shared({PostgreSqlCatalog.ClusterInitializationLockKey})"));
                Assert.False(await PostgreSqlTestServer.ReadScalarAsync<bool>(settings.ConnectionString,
                    $"SELECT pg_catalog.pg_try_advisory_lock({PostgreSqlCatalog.ClusterInitializationLockKey})"));
                throw marker;
            }, token));
        Assert.Same(marker, error);
        await PostgreSqlFixture.WithClusterInitializationLockAsync(connection, _ => Task.CompletedTask).WaitAsync(token);
    }

    [SkippableFact]
    public async Task ClusterReader_CancelsWhileWaitingForWriter()
    {
        var connection = await PostgreSqlTestServer.GetRequiredConnectionStringAsync();
        using var cancel = new CancellationTokenSource();
        await AssertBlockedAsync(connection, PostgreSqlCatalog.ClusterInitializationLockKey,
            _ => Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                PostgreSqlFixture.WithClusterReadLockAsync(connection,
                    _ => throw new InvalidOperationException("Entered during initialization."), cancel.Token)),
            cancelWait: cancel);
    }

    // Ask PostgreSQL which backend is waiting, so a slow connection cannot masquerade as lock contention.
    private static async Task AssertBlockedAsync(string connection, long key, Func<CancellationToken, Task> operation,
        Func<CancellationToken, Task>? whileBlocked = null, CancellationTokenSource? cancelWait = null)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        var settings = PostgreSqlTestServer.NonPooledSettings(connection, "postgres");
        await using var blocker = new NpgsqlConnection(settings.ConnectionString);
        await blocker.OpenAsync(token);
        await using var transaction = await blocker.BeginTransactionAsync(token);
        await using var acquire = new NpgsqlCommand("SELECT pg_catalog.pg_advisory_xact_lock(@key)", blocker, transaction);
        acquire.Parameters.AddWithValue("key", key);
        await acquire.ExecuteNonQueryAsync(token);
        var work = operation(token);
        try
        {
            await using var waiting = new NpgsqlCommand("""
                SELECT EXISTS (
                    SELECT FROM pg_catalog.pg_locks
                    WHERE locktype = 'advisory' AND NOT granted
                      AND pg_catalog.pg_backend_pid() = ANY(pg_catalog.pg_blocking_pids(pid)))
                """, blocker, transaction);
            while (await waiting.ExecuteScalarAsync(token) is false)
            {
                Assert.False(work.IsCompleted, "The operation bypassed its project's catalog lock.");
                await Task.Delay(20, token);
            }

            if (whileBlocked != null)
            {
                await whileBlocked(token);
                Assert.False(work.IsCompleted);
            }

            if (cancelWait != null)
            {
                await cancelWait.CancelAsync();
                await work.WaitAsync(token);
            }
        }
        finally
        {
            await transaction.RollbackAsync();
            await work.WaitAsync(TimeSpan.FromSeconds(20));
        }
    }
}
