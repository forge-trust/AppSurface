namespace ForgeTrust.AppSurface.PackageIndex.Tests;

/// <summary>Owns one read-only source clone per Tailwind test class. A filtered run needs no clone until the first checkout.</summary>
/// <remarks>
/// Only the source may be shared between sequential cases. Keep each producer bundle, report and working
/// directory private. Cases that write to the checkout must create a separate repository.
/// </remarks>
public sealed class TailwindRepositorySeed : IDisposable
{
    private readonly string _repository = TestPathUtils.PathUnder(
        TailwindTestPaths.TemporaryRoot, "tailwind-source", Guid.NewGuid().ToString("N"));
    private readonly Lazy<Task<(string Repository, string Commit)>> _checkout;

    /// <summary>Defers cloning until a case needs a producer source tree.</summary>
    public TailwindRepositorySeed()
    {
        _checkout = new(CloneAsync);
    }

    /// <summary>Gets the class-private checkout and the commit captured before cloning.</summary>
    internal Task<(string Repository, string Commit)> CheckoutAsync() => _checkout.Value;

    private async Task<(string Repository, string Commit)> CloneAsync()
    {
        var source = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
        var commit = await GitAsync(source, "rev-parse", "HEAD");
        Directory.CreateDirectory(Path.GetDirectoryName(_repository)!);
        await GitAsync(source, "clone", "--local", "--no-hardlinks", "--quiet", source, _repository);
        await VerifyAsync(commit);
        return (_repository, commit);
    }

    /// <summary>Checks the commit, index and working tree before another case can use this source.</summary>
    internal async Task AssertCleanAsync()
    {
        var (_, commit) = await CheckoutAsync();
        await VerifyAsync(commit);
    }

    private async Task VerifyAsync(string commit)
    {
        var status = await GitAsync(_repository, "status", "--porcelain=v2", "--branch", "--untracked-files=all");
        var lines = status.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        const string branchOidPrefix = "# branch.oid ";
        var branchOid = Assert.Single(lines, line => line.StartsWith(branchOidPrefix, StringComparison.Ordinal));
        Assert.Equal(commit, branchOid[branchOidPrefix.Length..]);
        Assert.DoesNotContain(lines, line => !line.StartsWith("# ", StringComparison.Ordinal));
    }

    private static async Task<string> GitAsync(string directory, params string[] arguments)
    {
        var result = await TestGitCommandRunner.RunAsync(directory, arguments, TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(5));
        Assert.True(result.ExitCode == 0, result.StandardError);
        return result.StandardOutput.Trim();
    }

    /// <summary>Removes only this fixture's clone, including a partially completed checkout.</summary>
    public void Dispose()
    {
        if (Directory.Exists(_repository)) Directory.Delete(_repository, recursive: true);
    }
}
