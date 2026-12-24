using ForgeTrust.AppSurface.Durable.PostgreSql;
using ForgeTrust.AppSurface.PostgreSql.Testing;
using Npgsql;

namespace ForgeTrust.AppSurface.Cli.Tests;

/// <summary>
/// One private database cloned from a migrated Durable schema template, held until its fixture drops it.
/// </summary>
/// <remarks>
/// <para>
/// The Durable fixtures in this project used to apply every schema migration to a new database for each fixture.
/// This type applies them once per server and template name through
/// <see cref="PostgreSqlFixture.RunFromTemplateAsync"/> and gives each fixture a private physical clone. See the
/// <see href="../../PostgreSql/ForgeTrust.AppSurface.PostgreSql.Testing/README.md">PostgreSQL testing package</see>
/// for the clone, lock and cleanup rules.
/// </para>
/// <para>
/// <see cref="PostgreSqlFixture.RunFromTemplateAsync"/> owns a clone for the length of its callback. A fixture
/// outlives any one callback, so the callback hands the connection string out and then waits for
/// <see cref="DropAsync"/>. Always call <see cref="DropAsync"/>: a hold that is never dropped keeps its database
/// until the process exits.
/// </para>
/// <para>
/// Pitfalls: the template holds the schema only. Roles are cluster-wide, so each fixture still creates and drops
/// its own. Every clone carries the template's store ID, so two fixtures on one server report the same value.
/// Drop the clone before dropping roles that own objects in it.
/// </para>
/// </remarks>
internal sealed class DurableTemplateDatabase
{
    /// <summary>All CLI test hosts queue database DDL together, independently of the Durable test project's default key.</summary>
    internal const long CatalogLockKey = 5_300_219_492_281_005;

    private readonly TaskCompletionSource _release;
    private readonly Task _run;

    private DurableTemplateDatabase(string name, TaskCompletionSource release, Task run)
    {
        Name = name;
        _release = release;
        _run = run;
    }

    /// <summary>Gets the clone's generated database name.</summary>
    internal string Name { get; }

    /// <summary>
    /// Clones the migrated template on one server, preparing the template first if this process has not yet.
    /// </summary>
    /// <param name="templates">The process-wide template owner for the calling fixture type.</param>
    /// <param name="maintenanceConnectionString">A connection string for a role that may create databases.</param>
    /// <param name="databaseNamePrefix">The prefix of the clone's generated name.</param>
    /// <param name="templateNamePrefix">The prefix of the template's name; one template exists per prefix and server.</param>
    /// <returns>The held clone.</returns>
    internal static async Task<DurableTemplateDatabase> CloneAsync(
        PostgreSqlFixture templates,
        string maintenanceConnectionString,
        string databaseNamePrefix,
        string templateNamePrefix)
    {
        ArgumentNullException.ThrowIfNull(templates);
        var ready = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = templates.RunFromTemplateAsync(
            maintenanceConnectionString,
            databaseNamePrefix,
            templateNamePrefix,
            initializeTemplateAsync: async (templateConnectionString, cancellationToken) =>
            {
                await using var dataSource = NpgsqlDataSource.Create(templateConnectionString);
                await new PostgreSqlDurableRuntimeSchemaManager(dataSource).ApplyAsync(cancellationToken);
            },
            action: async (connectionString, _) =>
            {
                ready.TrySetResult(connectionString);
                await release.Task;
            });
        if (await Task.WhenAny(ready.Task, run) == run)
        {
            await run;
            throw new InvalidOperationException("The template run ended before it provided a database.");
        }

        var name = new NpgsqlConnectionStringBuilder(await ready.Task).Database;
        if (string.IsNullOrEmpty(name))
        {
            release.TrySetResult();
            await run;
            throw new InvalidOperationException("The cloned database has no name.");
        }

        return new DurableTemplateDatabase(name, release, run);
    }

    /// <summary>Ends the hold and waits for the clone to be dropped. Safe to call more than once.</summary>
    internal async Task DropAsync()
    {
        _release.TrySetResult();
        await _run;
    }
}
