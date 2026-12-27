using ForgeTrust.AppSurface.Coverage;
using ForgeTrust.AppSurface.Evidence.Coverage;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Cli.Tests;

/// <summary>Owns the temporary tree and active artifact store for one synthetic fan-in case.</summary>
/// <remarks>
/// Use only in the nonparallel CoverageGate process state collection. Initialize through
/// <see cref="PrepareAsync{T}"/> so a failed setup restores the caller's environment.
/// A fault case may borrow a read-only repository, but always publishes to its own store.
/// </remarks>
internal abstract class CoverageFanInFixture : IDisposable
{
    private EnvironmentVariableScope? _artifactHome;

    /// <param name="sharedRepository">An existing read-only checkout, or null to use a private one.</param>
    protected CoverageFanInFixture(string? sharedRepository = null)
    {
        Repository = sharedRepository ?? TestPathUtils.PathUnder(Temp.Path, "repo");
        _artifactHome = new EnvironmentVariableScope("APPSURFACE_ARTIFACT_HOME", StoreHome);
    }

    /// <summary>Contains all mutable files owned by this case.</summary>
    internal TestDirectory Temp { get; } = TestDirectory.Create();

    /// <summary>Gets the checkout against which this case builds its source identity.</summary>
    internal string Repository { get; }

    /// <summary>Gets the case-private artifact home, even after the setting has been restored.</summary>
    internal string StoreHome => TestPathUtils.PathUnder(Temp.Path, "store");

    /// <summary>Platform name expected by the native coverage policy on this host.</summary>
    internal static string CurrentPlatform => OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsMacOS() ? "Darwin" : "Linux";

    /// <summary>Reads mutable copies of a generation's payloads, excluding its marker and private store files.</summary>
    internal static Dictionary<string, byte[]> ReadPayloads(string directory) =>
        Directory.EnumerateFiles(directory)
            .Where(path => !Path.GetFileName(path).StartsWith('.') && Path.GetFileName(path) != CoverageFanInIO.CompletionName)
            .ToDictionary(path => Path.GetFileName(path), File.ReadAllBytes, StringComparer.Ordinal);

    /// <summary>Publishes synthetic evidence with the same contract, digest and limits as the fixture's policy.</summary>
    /// <remarks>Use a fresh directory for a copied baseline. Replace only an owned generation when
    /// testing whether independent verification detects changed facts under a valid marker.
    /// Set imported only for a capture from a portable supplement.</remarks>
    internal Task PublishGenerationAsync(CoverageFanInPolicy policy, string directory, string stage,
        IReadOnlyDictionary<string, byte[]> files, bool replace, bool imported = false)
    {
        var expected = CoveragePolicyEncoding.CreateExpected(policy);
        return CoverageFanInPublication.PublishAsync(directory, Repository, stage,
            Guid.NewGuid().ToString("N"), expected.Digest, files, replace, expected.Bounds,
            CancellationToken.None, imported: imported, contractVersion: expected.ContractVersion);
    }

    /// <summary>Transfers the prepared fixture to the caller only when setup succeeds.</summary>
    internal static async Task<T> PrepareAsync<T>(T fixture, Func<T, Task> initialize) where T : CoverageFanInFixture
    {
        try
        {
            await initialize(fixture);
            return fixture;
        }
        catch
        {
            fixture.Dispose();
            throw;
        }
    }

    /// <summary>Runs a checkout-local Git operation with a 30-second deadline and returns trimmed output.</summary>
    /// <remarks>Keep repository configuration visible for tests that exercise Git hooks and status.</remarks>
    protected async Task<string> GitAsync(params string[] arguments)
    {
        var result = await TestGitCommandRunner.RunAsync(Repository, arguments, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(5));
        Assert.True(result.ExitCode == 0, result.StandardError);
        return result.StandardOutput.Trim();
    }

    /// <summary>Commits staged changes with the fixture author, signing and hooks policy.</summary>
    protected Task CommitAsync(string message) =>
        EvidenceGitTestRunner.RunIdentityFixtureAsync(Repository, "commit", "-m", message);

    /// <summary>Restores the caller's home once. A retained baseline must leave later stores alone at disposal.</summary>
    internal void ReleaseArtifactHome()
    {
        _artifactHome?.Dispose();
        _artifactHome = null;
    }

    /// <summary>Releases the active store before deleting only the tree this case owns.</summary>
    public void Dispose()
    {
        ReleaseArtifactHome();
        Temp.Dispose();
    }
}
