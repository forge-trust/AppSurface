using ForgeTrust.AppSurface.Coverage;
using ForgeTrust.AppSurface.Evidence.Aspire;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Cli.Tests;

/// <summary>Builds expected Release identities for synthetic fan-in repositories under the system temp root.</summary>
/// <remarks>
/// These fixtures have no global.json and use the same SDK search path. Only their expected version
/// is shared. Each policy reads its own current Git objects, and the engine probes the actual SDK on
/// every verification. Fixtures with their own SDK policy must query from their checkout instead.
/// </remarks>
internal static class CoverageFanInFixtureSource
{
    private static readonly Lazy<Task<string>> SdkVersion = new(ReadSdkVersionAsync);

    /// <summary>Returns a new expected identity for the current commit of an unpinned fixture.</summary>
    internal static async Task<CoverageSourceIdentity> ReadAsync(string repository)
    {
        Assert.False(File.Exists(TestPathUtils.PathUnder(repository, "global.json")));
        var revision = await EvidenceGitTestRunner.RunAsync(repository, "rev-parse", "HEAD", "HEAD^{tree}");
        var fields = revision.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, fields.Length);
        return new(fields[0], fields[1], await SdkVersion.Value, "Release");
    }

    private static async Task<string> ReadSdkVersionAsync()
    {
        using var temp = TestDirectory.Create();
        var result = await new EvidenceCommandRunner().RunAsync(
            new("dotnet", ["--version"], temp.Path, TimeSpan.FromSeconds(30)), CancellationToken.None);
        Assert.True(result.ExitCode == 0, result.StandardError);
        Assert.False(result.OutputTruncated);
        return result.StandardOutput.Trim();
    }
}

/// <summary>Builds one read-only Git history on first use by an xUnit class fixture.</summary>
/// <remarks>Use only for cases that never edit the checkout or its Git configuration. Each test must
/// still own its producer files and store. Capture and verification continue to probe live source state.</remarks>
public abstract class CoverageFanInTestRepository : IDisposable
{
    private readonly TestDirectory _root = TestDirectory.Create();
    private readonly Lazy<Task<CoverageSourceIdentity>> _identity;

    /// <summary>Describes the files in the initial commit and an optional second commit for patch tests.</summary>
    /// <param name="files">Repository-relative paths and contents, written only on first use.</param>
    /// <param name="edit">Optional tracked file replacement. Its parent is the expected diff base.</param>
    /// <param name="objectFormat">Explicit Git object format for format-sensitive cases. Omit to use Git's default.</param>
    protected CoverageFanInTestRepository(
        (string Path, string Content)[] files,
        (string Path, string Content)? edit = null,
        string? objectFormat = null)
    {
        _identity = new(async () =>
        {
            foreach (var (path, content) in files) _root.WriteFile(path, content);
            await EvidenceGitTestRunner.RunAsync(Repository,
                objectFormat is null ? ["init"] : ["init", $"--object-format={objectFormat}"]);
            await EvidenceGitTestRunner.RunAsync(Repository, "add", ".");
            await EvidenceGitTestRunner.RunIdentityFixtureAsync(Repository, "commit", "-m", "coverage baseline");
            if (edit is { } change)
            {
                BaseCommit = (await EvidenceGitTestRunner.RunAsync(Repository, "rev-parse", "HEAD")).Trim();
                _root.WriteFile(change.Path, change.Content);
                await EvidenceGitTestRunner.RunIdentityFixtureAsync(Repository, "commit", "-am", "coverage change");
            }

            return await CoverageFanInFixtureSource.ReadAsync(Repository);
        });
    }

    /// <summary>Checkout shared by this class, outside every case's mutable output tree.</summary>
    internal string Repository => _root.Path;

    /// <summary>Parent of the prepared patch after <see cref="IdentityAsync"/>, or null for single-commit tests.</summary>
    internal string? BaseCommit { get; private set; }

    /// <summary>Initializes the checkout exactly once and returns its expected source identity.</summary>
    internal Task<CoverageSourceIdentity> IdentityAsync() => _identity.Value;

    /// <summary>Deletes the read-only checkout after the last case finishes.</summary>
    public virtual void Dispose() => _root.Dispose();
}
