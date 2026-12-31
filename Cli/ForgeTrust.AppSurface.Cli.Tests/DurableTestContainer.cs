using DotNet.Testcontainers.Builders;
using ForgeTrust.AppSurface.Testing;
using Testcontainers.PostgreSql;

namespace ForgeTrust.AppSurface.Cli.Tests;

/// <summary>
/// Builds and starts the pinned PostgreSQL container the Durable tests in this project run against.
/// </summary>
/// <remarks>
/// <para>
/// Every Durable fixture here needs the same server: the pinned image, the <c>appsurface</c> administrator, a
/// loopback-only port and the canonical role recipe mounted at <c>/tmp/configure-postgresql-roles.sql</c>. Building
/// it in one place means an image bump or a startup fix reaches every fixture.
/// </para>
/// <para>
/// Callers own the container they get and decide how long it lives: <see cref="DurableDoctorFixture"/> shares one
/// across fixtures that run in parallel, and the preflight fixture keeps a second one to itself because its tests
/// rename cluster-wide roles. Do not merge the two; see the preflight fixture's remarks.
/// </para>
/// <para>
/// Pitfall: <see cref="StartAsync"/> does not dispose the container when the start fails or times out. The caller
/// already has the reference and its own failure handling, so it disposes.
/// </para>
/// </remarks>
internal static class DurableTestContainer
{
    /// <summary>The PostgreSQL image, pinned by digest so every run uses the same server build.</summary>
    internal const string Image = "postgres:16.16@sha256:8c56a5f8982cf54400049fdfa1887ac6c3894f9a3c2e1c96646a69a7b9751084";

    /// <summary>How long a container may take to start before the start is cancelled.</summary>
    internal static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(60);

    /// <summary>Builds an unstarted container whose initial database is <paramref name="database"/>.</summary>
    /// <param name="database">The database the server creates at first start.</param>
    /// <returns>The container; start it with <see cref="StartAsync"/>.</returns>
    internal static PostgreSqlContainer Build(string database)
    {
        var repositoryRoot = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
        var recipePath = TestPathUtils.PathUnder(repositoryRoot, "Durable", "configure-postgresql-roles.sql");
        return new PostgreSqlBuilder(Image)
            .WithDatabase(database)
            .WithUsername("appsurface")
            .WithPassword("appsurface-test-password")
            .WithCreateParameterModifier(PostgreSqlTestPortBindings.BindLocalDaemonToLoopback)
            .WithResourceMapping(FilePath.Of(recipePath), DirectoryPath.Of("/tmp"))
            .WithCleanUp(true)
            .Build();
    }

    /// <summary>Starts <paramref name="container"/>, giving up after <see cref="StartupTimeout"/>.</summary>
    /// <param name="container">A container from <see cref="Build"/>.</param>
    /// <exception cref="OperationCanceledException">The container did not start in time.</exception>
    internal static async Task StartAsync(PostgreSqlContainer container)
    {
        using var startup = new CancellationTokenSource(StartupTimeout);
        await container.StartAsync(startup.Token);
    }
}
