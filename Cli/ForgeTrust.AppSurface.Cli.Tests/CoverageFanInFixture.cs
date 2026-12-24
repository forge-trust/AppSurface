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

    /// <summary>Reads independent payload bytes without copying locks or the generation marker.</summary>
    /// <param name="directory">Completed, trusted fixture stage with a flat file inventory.</param>
    internal static Dictionary<string, byte[]> ReadPayload(string directory) =>
        Directory.EnumerateFiles(directory).Where(path => !Path.GetFileName(path).StartsWith('.')
            && Path.GetFileName(path) != CoverageFanInIO.CompletionName)
            .ToDictionary(path => Path.GetFileName(path), File.ReadAllBytes, StringComparer.Ordinal);

    /// <summary>Publishes prepared inputs with fresh ownership in this case's active artifact store.</summary>
    /// <remarks>Use for downstream faults only. Capture and import tests must run the public operation.</remarks>
    /// <param name="policy">Original policy, including the run identity and contract version.</param>
    /// <param name="directory">Case-private destination beneath an existing parent.</param>
    /// <param name="stage">The stage that originally produced the payload.</param>
    /// <param name="files">Payload bytes, excluding the original generation marker and locks.</param>
    /// <param name="replace">True only to replace a generation already owned by this case.</param>
    /// <param name="imported">True for a capture originally imported from a portable supplement.</param>
    internal async Task PublishPayloadAsync(CoverageFanInPolicy policy, string directory, string stage,
        IReadOnlyDictionary<string, byte[]> files, bool replace = false, bool imported = false)
    {
        var limits = CoveragePolicyEncoding.Freeze(policy).Limits!;
        var bounds = new CoverageFanInBounds(limits.XmlBytes, limits.JsonBytes, limits.TotalBytes, limits.Depth,
            limits.LineRecordsPerReport, limits.XmlElementsPerReport, limits.AttributesPerElement,
            limits.TokenCharacters, limits.BranchRecordsPerReport, limits.TotalRecords);
        await CoverageFanInPublication.PublishAsync(directory, Repository, stage,
            Guid.NewGuid().ToString("N"), CoveragePolicyEncoding.Digest(policy), files, replace, bounds,
            CancellationToken.None, imported: imported, contractVersion: policy.ContractVersion);
    }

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
