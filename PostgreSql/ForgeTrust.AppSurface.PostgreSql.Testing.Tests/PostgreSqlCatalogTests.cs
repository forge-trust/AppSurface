using Npgsql;

namespace ForgeTrust.AppSurface.PostgreSql.Testing.Tests;

public sealed class PostgreSqlCatalogTests
{
    [Theory]
    [InlineData("PostgreSQL 17.10 on x86_64-pc-linux-gnu, compiled by gcc", "WAL_LOG")]
    [InlineData("PostgreSQL 16.16 on aarch64-unknown-linux-musl, compiled by gcc", "WAL_LOG")]
    [InlineData("PostgreSQL 17.12 on aarch64-apple-darwin, compiled by clang", "FILE_COPY")]
    [InlineData("PostgreSQL 15.2, compiled by Visual C++", "FILE_COPY")]
    [InlineData("PostgreSQL 17.10", "FILE_COPY")]
    public void CloneStrategy_UsesServerBuildAndFallsBackForUnknownTargets(string version, string expected) =>
        Assert.Equal(expected, PostgreSqlCatalog.CloneStrategyFor(version));

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("[2001:db8::1]")]
    public void ServerEndpoint_MatchesInlineAndSeparatePortSyntax(string host)
    {
        var inlinePort = PostgreSqlCatalog.ServerEndpoint($"Host={host}:55432;Database=postgres");
        var separatePort = PostgreSqlCatalog.ServerEndpoint($"Host={host};Port=55432;Database=postgres");
        var differentPort = PostgreSqlCatalog.ServerEndpoint($"Host={host};Port=55433;Database=postgres");

        Assert.True(inlinePort.Matches(separatePort));
        Assert.False(inlinePort.Matches(differentPort));
    }

    [Fact]
    public void MaintenanceConnectionString_DisablesMultiplexingAndPreservesPooling()
    {
        var input = new NpgsqlConnectionStringBuilder
        {
            Host = "localhost",
            Database = "application",
            Pooling = true,
            Multiplexing = true,
        }.ConnectionString;

        var maintenance = new NpgsqlConnectionStringBuilder(PostgreSqlCatalog.MaintenanceConnectionString(input));

        Assert.Equal("postgres", maintenance.Database);
        Assert.True(maintenance.Pooling);
        Assert.False(maintenance.Multiplexing);

        var target = new NpgsqlConnectionStringBuilder(PostgreSqlCatalog.Target(input, "fixture", disablePooling: true));
        Assert.Equal("fixture", target.Database);
        Assert.False(target.Pooling);
        Assert.False(target.Multiplexing);

        var ordinaryTarget = new NpgsqlConnectionStringBuilder(PostgreSqlCatalog.Target(input, "fixture"));
        Assert.True(ordinaryTarget.Pooling);
        Assert.True(ordinaryTarget.Multiplexing);
    }

    [Fact]
    public void MaintenanceConnectionString_PreservesConfiguredUnixSocketPath()
    {
        const string socketPath = "/var/run/postgresql";
        var input = new NpgsqlConnectionStringBuilder
        {
            Host = socketPath,
            Port = 55432,
            Database = "application",
            Pooling = true,
            Multiplexing = true,
        }.ConnectionString;

        var maintenance = new NpgsqlConnectionStringBuilder(PostgreSqlCatalog.MaintenanceConnectionString(input));
        var target = new NpgsqlConnectionStringBuilder(PostgreSqlCatalog.Target(input, "fixture", disablePooling: true));

        Assert.Equal(socketPath, maintenance.Host);
        Assert.Equal(55432, maintenance.Port);
        Assert.Equal(socketPath, target.Host);
        Assert.Equal(55432, target.Port);
        Assert.True(PostgreSqlCatalog.ServerEndpoint(input).Matches(
            PostgreSqlCatalog.ServerEndpoint(PostgreSqlCatalog.MaintenanceConnectionString(input))));
        Assert.True(PostgreSqlCatalog.ServerEndpoint(input).Matches(
            PostgreSqlCatalog.ServerEndpoint(PostgreSqlCatalog.Target(input, "fixture", disablePooling: true))));
    }

    [Theory]
    [InlineData(null, "app")]
    [InlineData("postgres", "postgres")]
    public void NonPooledSettings_DisablesMultiplexingAndPreservesSessionOptions(string? database, string expectedDatabase)
    {
        const string input = "Host=localhost;Database=app;Application Name=probe;Timeout=7;Pooling=true;Multiplexing=true";

        var settings = PostgreSqlTestServer.NonPooledSettings(input, database);
        using var connection = new NpgsqlConnection(settings.ConnectionString);

        Assert.False(settings.Pooling);
        Assert.False(settings.Multiplexing);
        Assert.Equal(expectedDatabase, connection.Database);
        Assert.Equal("probe", settings.ApplicationName);
        Assert.Equal(7, settings.Timeout);
    }

    [SkippableFact]
    public async Task CatalogLock_PreservesSqlErrorWhenAbortedTransactionRejectsUnlock()
    {
        var settings = new NpgsqlConnectionStringBuilder(PostgreSqlCatalog.MaintenanceConnectionString(
            await PostgreSqlTestServer.GetRequiredConnectionStringAsync()))
        {
            Pooling = true,
            ApplicationName = PostgreSqlTestServer.NewPrefix("aborted_unlock"),
        };
        await using var admin = new NpgsqlConnection(settings.ConnectionString);
        await admin.OpenAsync();
        await using var transaction = await admin.BeginTransactionAsync();

        var error = await Assert.ThrowsAsync<PostgresException>(() => PostgreSqlCatalog.WithDatabaseCatalogLockAsync(
            admin,
            async () =>
            {
                await using var command = new NpgsqlCommand("SELECT 1 / 0;", admin, transaction);
                await command.ExecuteScalarAsync();
            },
            CancellationToken.None));

        Assert.Equal(PostgresErrorCodes.DivisionByZero, error.SqlState);
        await transaction.RollbackAsync();
        await admin.CloseAsync();

        // No connection rents the original pool again before this independent backend takes the lock.
        await using var probe = new NpgsqlConnection(PostgreSqlTestServer.NonPooledSettings(settings.ConnectionString).ConnectionString);
        await probe.OpenAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await PostgreSqlCatalog.WithDatabaseCatalogLockAsync(probe, () => Task.CompletedTask, deadline.Token);
        }
        finally
        {
            NpgsqlConnection.ClearPool(admin);
        }
    }

    [SkippableFact]
    public async Task WithDatabaseCatalogLockAsync_PreservesOperationFailureWhenUnlockReturnsFalse()
    {
        var connectionString = PostgreSqlCatalog.MaintenanceConnectionString(
            await PostgreSqlTestServer.GetRequiredConnectionStringAsync());
        await using var admin = new NpgsqlConnection(connectionString);
        await admin.OpenAsync();
        var operationFailure = new PostgreSqlDatabaseOwnershipException(
            "Database fixture_target has uncertain identity after CREATE. Preserve the target and reconcile it on the disposable server.");

        var observedFailure = await Assert.ThrowsAsync<PostgreSqlDatabaseOwnershipException>(() =>
            PostgreSqlCatalog.WithDatabaseCatalogLockAsync(admin, async () =>
            {
                await using var releaseAll = new NpgsqlCommand("SELECT pg_catalog.pg_advisory_unlock_all();", admin);
                await releaseAll.ExecuteNonQueryAsync();
                throw operationFailure;
            }, CancellationToken.None));

        Assert.Same(operationFailure, observedFailure);
    }

    [SkippableFact]
    public async Task Lease_DropsDatabaseUsingConfiguredConnectionStringAndInlinePortWhenTcp()
    {
        var connectionString = await PostgreSqlTestServer.GetRequiredConnectionStringAsync();
        var leaseConnectionString = connectionString;
        // A multiplexed logical connection may have no assigned backend between commands.
        var endpoint = PostgreSqlTestServer.NonPooledSettings(connectionString);
        await using (var endpointConnection = new NpgsqlConnection(endpoint.ConnectionString))
        {
            await endpointConnection.OpenAsync();
            if (endpointConnection.DataSource.StartsWith("tcp://", StringComparison.Ordinal))
            {
                var host = endpointConnection.Host!;
                if (host.Contains(':', StringComparison.Ordinal) && !host.StartsWith("[", StringComparison.Ordinal))
                {
                    host = $"[{host}]";
                }

                leaseConnectionString = new NpgsqlConnectionStringBuilder(connectionString)
                {
                    Host = $"{host}:{endpointConnection.Port}",
                    Port = NpgsqlConnection.DefaultPort,
                }.ConnectionString;
            }
        }

        await using var lease = await PostgreSqlDatabaseLease.CreateAsync(
            leaseConnectionString,
            PostgreSqlTestServer.NewPrefix("inline_port_lease"));
        await lease.DropAsync();

        Assert.False(await PostgreSqlTestServer.DatabaseExistsAsync(leaseConnectionString, lease.Name));
    }
}
