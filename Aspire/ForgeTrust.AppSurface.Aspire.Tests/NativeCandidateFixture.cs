using System.IO.Compression;
using System.Xml.Linq;
using ForgeTrust.AppSurface.Evidence.Aspire;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Aspire.Tests;

/// <summary>Shares immutable inputs for the serialized native validation and tampering journeys.</summary>
/// <remarks>Only prepares requested inputs. Explicit tamper overrides never supply a positive journey.
/// Every case installs independently and mutates its own consumer, tool files and evidence.</remarks>
public sealed class NativeCandidateFixture : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("native-candidate-").FullName;
    private readonly Lazy<Task<Candidate>> _checkout;
    private readonly Lazy<Task<Candidate>> _tamper;
    private readonly Lazy<Task<Consumer>> _consumer;
    private readonly Lazy<Task<Consumer>> _tamperConsumer;
    private readonly string? _external = Environment.GetEnvironmentVariable("APPSURFACE_TAMPER_TEST_REPOSITORY");

    /// <summary>Defers checkout lookup so a supplied tamper archive also works in a Git-free export.</summary>
    public NativeCandidateFixture()
    {
        var supplied = Environment.GetEnvironmentVariable("APPSURFACE_TAMPER_TEST_PACKAGE");
        _checkout = new(() => PackAsync(Checkout, TestPathUtils.PathUnder(_root, "checkout")));
        _tamper = !string.IsNullOrWhiteSpace(supplied)
            ? new(() => Task.FromResult(ReadCandidate(supplied)))
            : _external is null ? _checkout : new(() => PackAsync(_external, TestPathUtils.PathUnder(_root, "export")));
        _consumer = new(() => CommitConsumerAsync(Checkout, TestPathUtils.PathUnder(_root, "consumer")));
        _tamperConsumer = _external is null ? _consumer
            : new(() => CommitConsumerAsync(_external, TestPathUtils.PathUnder(_root, "export-consumer")));
    }

    private static string Checkout => TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);

    /// <summary>Gets the explicit tamper fixture root, falling back to the checkout.</summary>
    internal string TamperRepository => _external ?? Checkout;

    /// <summary>Returns the CLI packed from the checkout's current test configuration.</summary>
    internal Task<Candidate> CheckoutCandidateAsync() => _checkout.Value;

    /// <summary>Uses a supplied archive for isolated tamper runs or the matching source pack otherwise.</summary>
    internal Task<Candidate> TamperCandidateAsync() => _tamper.Value;

    /// <summary>Copies the checkout's committed consumer to a fresh case path and returns its base commit.</summary>
    internal Task<string> CopyCheckoutConsumerAsync(string destination) => CopyAsync(_consumer, destination);

    /// <summary>Returns the committed tamper source, optionally copied for a source mutation.</summary>
    /// <param name="writableCopy">A fresh destination for tests that edit the original. Omit for read-only use.</param>
    /// <returns>The selected source path and the baseline commit the producer must check out.</returns>
    internal async Task<(string Path, string Commit)> TamperConsumerAsync(string? writableCopy = null)
    {
        if (writableCopy is not null)
            return (writableCopy, await CopyAsync(_tamperConsumer, writableCopy));

        var consumer = await _tamperConsumer.Value;
        return (consumer.Path, consumer.Commit);
    }

    private static async Task<string> CopyAsync(Lazy<Task<Consumer>> template, string destination)
    {
        var consumer = await template.Value;
        TestGitCommandRunner.CopyFixtureRepository(consumer.Path, destination);
        return consumer.Commit;
    }

    private static Candidate ReadCandidate(string supplied)
    {
        using var archive = ZipFile.OpenRead(supplied);
        using var input = archive.Entries.Single(entry => entry.FullName.EndsWith(".nuspec", StringComparison.Ordinal)).Open();
        var metadata = XDocument.Load(input).Descendants().Single(element => element.Name.LocalName == "metadata");
        var version = metadata.Elements().Single(element => element.Name.LocalName == "version").Value;
        var commit = (string?)metadata.Elements().Single(element => element.Name.LocalName == "repository").Attribute("commit");
        Assert.False(string.IsNullOrWhiteSpace(commit));
        return new Candidate(supplied, version, commit!);
    }

    private static async Task<Candidate> PackAsync(string repository, string feed)
    {
        var dotnet = TestDotnetHost.ResolveExisting();
        var identity = await GitAsync(repository, "rev-parse", "HEAD");
        const string ownVersion = "0.0.0-native-evidence-tests";
        Directory.CreateDirectory(feed);
        var configuration = AppContext.BaseDirectory.Contains("Release", StringComparison.Ordinal) ? "Release" : "Debug";
        var pack = await new EvidenceCommandRunner().RunAsync(new EvidenceCommandRequest(dotnet,
            ["pack", TestPathUtils.PathUnder(repository, "Cli", "ForgeTrust.AppSurface.Cli", "ForgeTrust.AppSurface.Cli.csproj"),
                "--no-build", "--no-restore", "--configuration", configuration, "--output", feed,
                "/p:PackageVersion=" + ownVersion, "/p:RepositoryCommit=" + identity], repository, TimeSpan.FromMinutes(5))
        {
            MaximumOutputBytes = 8 * 1024 * 1024,
            // This bounded fixture command must not leave reusable build processes holding its output pipes.
            Environment = new Dictionary<string, string>
            {
                ["MSBUILDDISABLENODEREUSE"] = "1",
                ["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0",
                ["UseSharedCompilation"] = "false",
            },
        });
        Assert.True(pack.ExitCode == 0 && !pack.OutputTruncated, pack.StandardOutput + pack.StandardError);
        return new Candidate(TestPathUtils.PathUnder(feed, "ForgeTrust.AppSurface.Cli." + ownVersion + ".nupkg"), ownVersion, identity);
    }

    private static async Task<Consumer> CommitConsumerAsync(string repository, string destination)
    {
        var source = TestPathUtils.PathUnder(repository, "tools", "ForgeTrust.AppSurface.Evidence.Validation", "fixtures", "consumer");
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            if (relative.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj" or ".git")) continue;
            var target = TestPathUtils.PathUnder(destination, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
        await GitAsync(destination, "init", "--quiet");
        await GitAsync(destination, "add", ".");
        return new Consumer(destination, await CommitFixtureAsync(destination, "Consumer fixture"));
    }

    /// <summary>Commits tracked changes in a disposable consumer and returns the full commit ID.</summary>
    /// <remarks>Supply the fixture author only to Git's commit process so a copied history needs no config writes.</remarks>
    internal static async Task<string> CommitFixtureAsync(string directory, string message)
    {
        await GitAsync(directory, "-c", "user.name=Native evidence fixture", "-c", "user.email=native-evidence@example.invalid",
            "commit", "--quiet", "-am", message);
        return await GitAsync(directory, "rev-parse", "HEAD");
    }

    /// <summary>Runs a bounded Git command in a fixture repository and returns trimmed output.</summary>
    private static async Task<string> GitAsync(string directory, params string[] arguments)
    {
        var result = await new EvidenceCommandRunner().RunAsync(new EvidenceCommandRequest(
            "git", arguments, directory, TimeSpan.FromSeconds(30)));
        Assert.True(result.ExitCode == 0 && !result.OutputTruncated, result.StandardError);
        return result.StandardOutput.Trim();
    }

    /// <summary>One tool archive with its exact version and source revision.</summary>
    internal sealed record Candidate(string Path, string Version, string Commit);

    private sealed record Consumer(string Path, string Commit);

    /// <summary>Deletes only collection-owned scratch after all consumers have finished.</summary>
    public void Dispose() => NativeEvidenceTestDirectory.Delete(_root);
}
