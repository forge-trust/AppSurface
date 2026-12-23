using System.Runtime.CompilerServices;
using ForgeTrust.AppSurface.Testing;

// Leave capacity for child processes, PostgreSQL and other test hosts in a single-host collection.
[assembly: CollectionBehavior(MaxParallelThreads = 2)]

namespace ForgeTrust.AppSurface.Cli.Tests;

/// <summary>Gives synthetic coverage runs their own history for the lifetime of the CLI test process.</summary>
internal static class CliTestAssemblyEnvironment
{
    /// <summary>
    /// Selects a fresh store before parallel tests start. Individual storage tests can still override it
    /// in an exclusive collection. Never register disposable fixture reports in the developer's store.
    /// </summary>
    [ModuleInitializer]
    internal static void Initialize()
    {
        var scratch = Directory.CreateTempSubdirectory("appsurface-cli-tests-");
        var history = TestPathUtils.PathUnder(scratch.FullName, "history");
        Environment.SetEnvironmentVariable("APPSURFACE_ARTIFACT_HOME", history);
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { scratch.Delete(recursive: true); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                System.Console.Error.WriteLine($"Could not remove CLI test history at {scratch.FullName}.");
            }
        };
    }
}
