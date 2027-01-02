using System.Security.Cryptography;
using System.Text;
using CliWrap;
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

    /// <summary>Computes the expected patch hash with an independent Git invocation.</summary>
    /// <param name="repository">Fixture checkout with a pinned, linear history.</param>
    /// <param name="baseCommit">Full ID of the known merge base, which must be an ancestor of head or head itself.</param>
    /// <param name="head">Full commit ID supplying the patch endpoint and committed attributes.</param>
    /// <returns>The lowercase SHA-256 of the unmodified Git patch bytes.</returns>
    /// <remarks>Only for fixture expectations. Acceptance and verification resolve their own merge
    /// base, validate metadata and read both raw and patch views with the production limits.</remarks>
    internal static async Task<string> ReadPatchHashAsync(string repository, string baseCommit, string head)
    {
        var nullDevice = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
        var args = new List<string>
        {
            "--no-pager", "--no-replace-objects", "-c", "core.fsmonitor=false", "-c", "core.quotePath=true",
            "-c", "core.attributesFile=" + nullDevice, "-c", "diff.renames=true", "-c", "diff.renameLimit=1000",
            "-c", "diff.orderFile=" + nullDevice, "-c", "diff.mnemonicPrefix=false", "-c", "diff.noprefix=false",
            "-c", "diff.suppressBlankEmpty=false", "diff", "--no-color", "--no-ext-diff", "--no-textconv",
            "--no-relative", "--no-renames", "--find-renames=50%", "--no-rename-empty", "-l1000",
            "--diff-algorithm=myers", "--no-indent-heuristic", "--ignore-submodules=none", "--submodule=short",
            "--patch", "--unified=0", "--inter-hunk-context=0", "--full-index", "--src-prefix=a/",
            "--dst-prefix=b/", "--output-indicator-new=+", "--output-indicator-old=-",
            "--output-indicator-context= ", baseCommit, head, "--"
        };
        // The expected patch is an independent Git invocation against the committed attributes.
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var environment = Environment.GetEnvironmentVariables().Keys.Cast<string>()
            .Where(name => name.StartsWith("GIT_", comparison))
            .ToDictionary(name => name, _ => (string?)null, StringComparer.Ordinal);

        environment["GIT_CONFIG_NOSYSTEM"] = "1";
        environment["GIT_CONFIG_GLOBAL"] = nullDevice;
        environment["GIT_CONFIG_SYSTEM"] = nullDevice;
        environment["GIT_ATTR_NOSYSTEM"] = "1";
        environment["GIT_ATTR_SOURCE"] = head;
        environment["GIT_TERMINAL_PROMPT"] = "0";
        environment["GIT_OPTIONAL_LOCKS"] = "0";
        environment["GIT_NO_LAZY_FETCH"] = "1";
        environment["LC_ALL"] = "C";
        environment["LANG"] = "C";
        using var output = new MemoryStream();
        using var error = new MemoryStream();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var result = await CliWrap.Cli.Wrap("git")
            .WithWorkingDirectory(repository)
            .WithArguments(args)
            .WithEnvironmentVariables(environment)
            .WithStandardOutputPipe(PipeTarget.ToStream(output))
            .WithStandardErrorPipe(PipeTarget.ToStream(error))
            .WithValidation(CommandResultValidation.None)
            .ExecuteAsync(timeout.Token);
        Assert.True(result.ExitCode == 0, Encoding.UTF8.GetString(error.ToArray()));
        return Convert.ToHexStringLower(SHA256.HashData(output.ToArray()));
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
