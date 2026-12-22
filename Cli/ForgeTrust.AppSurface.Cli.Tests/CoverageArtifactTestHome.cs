using System.Runtime.CompilerServices;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Cli.Tests;

/// <summary>Gives each test process its own coverage artifact store.</summary>
/// <remarks>
/// Every coverage workflow registers its run in the store named by <c>APPSURFACE_ARTIFACT_HOME</c>, which defaults to
/// one store per user. That store is rewritten under a lock for each run and keeps runs whose output was deleted, so
/// tests that shared it slowed each other down, slowed every other checkout on the machine, and filled the developer's
/// own history. A test that needs a specific store can still set the variable for its own scope, from a collection that
/// disables parallel execution.
/// </remarks>
internal static class CoverageArtifactTestHome
{
    /// <summary>The environment variable that selects the coverage artifact store.</summary>
    internal const string VariableName = "APPSURFACE_ARTIFACT_HOME";

    private static readonly string OwnedRoot = TestPathUtils.PathUnder(
        Path.GetTempPath(),
        "appsurface-cli-tests-artifacts-" + Guid.NewGuid().ToString("N"));

    /// <summary>Gets the store this test process uses unless a test selects another one.</summary>
    internal static string StorePath { get; } = TestPathUtils.PathUnder(OwnedRoot, "store");

    /// <summary>Selects the private store before any test runs, replacing an inherited value.</summary>
    [ModuleInitializer]
    internal static void Initialize()
    {
        Directory.CreateDirectory(OwnedRoot);
        Environment.SetEnvironmentVariable(VariableName, StorePath);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => DeleteOwnedRoot();
    }

    private static void DeleteOwnedRoot()
    {
        try
        {
            Directory.Delete(OwnedRoot, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Another process may still hold a file. Leftover temporary files must not fail a finished test run.
        }
    }
}
