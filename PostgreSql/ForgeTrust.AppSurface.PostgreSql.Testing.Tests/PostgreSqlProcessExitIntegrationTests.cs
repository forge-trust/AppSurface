using System.Diagnostics;
using Npgsql;

namespace ForgeTrust.AppSurface.PostgreSql.Testing.Tests;

// Catalog DDL shares a PostgreSQL advisory lock, and process-exit cleanup has a two-second best-effort budget.
[CollectionDefinition("PostgreSQL process exit", DisableParallelization = true)]
public sealed class PostgreSqlProcessExitCollection
{
    public const string Name = "PostgreSQL process exit";
}

[Collection(PostgreSqlProcessExitCollection.Name)]
public sealed class PostgreSqlProcessExitIntegrationTests
{
    [SkippableFact]
    public async Task ProcessExit_PreservesFailedFreshDropForTheNextCleanupAttempt()
    {
        var connection = await PostgreSqlTestServer.GetRequiredConnectionStringAsync();
        var fixture = new PostgreSqlFixture();
        string? protectedDatabase = null;
        try
        {
            var failure = await Assert.ThrowsAsync<PostgreSqlDatabaseCleanupException>(() =>
                fixture.RunFreshAsync(connection, "exit_retry", async (database, _) =>
                {
                    protectedDatabase = new NpgsqlConnectionStringBuilder(database).Database!;
                    await PostgreSqlTestServer.SetDatabaseTemplateFlagAsync(connection, protectedDatabase, true);
                }));
            Assert.Equal(protectedDatabase, failure.Database.Name);
            // ProcessExit blocks synchronously. Keep xUnit's synchronization context free for cleanup.
            await Task.Run(() => fixture.OnProcessExit(null, EventArgs.Empty));
            Assert.True(await PostgreSqlTestServer.DatabaseExistsAsync(connection, failure.Database.Name));

            await PostgreSqlTestServer.SetDatabaseTemplateFlagAsync(connection, failure.Database.Name, false);
            await Task.Run(() => fixture.OnProcessExit(null, EventArgs.Empty));
            Assert.False(await PostgreSqlTestServer.DatabaseExistsAsync(connection, failure.Database.Name));
            Assert.Empty((await fixture.CleanupAllAsync()).FreshDatabaseOutcomes);
        }
        finally
        {
            if (protectedDatabase is not null && await PostgreSqlTestServer.DatabaseExistsAsync(connection, protectedDatabase))
            {
                await PostgreSqlTestServer.SetDatabaseTemplateFlagAsync(connection, protectedDatabase, false);
            }

            await fixture.CleanupAllAsync();
        }
    }

    [SkippableFact]
    public async Task ProcessExit_RemovesTemplateOwnedByNormallyExitingChildProcess()
    {
        var connectionString = await PostgreSqlTestServer.GetRequiredConnectionStringAsync();
        var templatePrefix = PostgreSqlTestServer.NewPrefix("process_exit_template");
        var processName = "ForgeTrust.AppSurface.PostgreSql.Testing.Tests"
            + (OperatingSystem.IsWindows() ? ".exe" : string.Empty);
        var startInfo = new ProcessStartInfo(Path.Join(AppContext.BaseDirectory, processName))
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        startInfo.ArgumentList.Add("--process-exit-fallback-child");
        startInfo.Environment[PostgreSqlTestServer.ConnectionEnvironmentVariable] = connectionString;
        startInfo.Environment[PostgreSqlFixtureTestProcess.TemplatePrefixEnvironmentVariable] = templatePrefix;

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("The PostgreSQL fixture child process did not start.");
        var standardOutput = process.StandardOutput.ReadToEndAsync();
        var standardError = process.StandardError.ReadToEndAsync();

        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        }
        catch (TimeoutException)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            throw new TimeoutException("The PostgreSQL fixture child process did not exit within 30 seconds.");
        }

        var output = await standardOutput;
        var error = await standardError;
        Assert.True(process.ExitCode == 0, $"Child process exited {process.ExitCode}. stdout: {output} stderr: {error}");

        var templateDatabaseName = output.Trim();
        Assert.StartsWith(templatePrefix[..Math.Min(templatePrefix.Length, 46)], templateDatabaseName, StringComparison.Ordinal);
        Assert.False(await PostgreSqlTestServer.DatabaseExistsAsync(connectionString, templateDatabaseName));
    }
}
