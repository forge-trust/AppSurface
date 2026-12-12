using CliFx;
using CliFx.Infrastructure;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Validation;
using ForgeTrust.AppSurface.Evidence.Validation.Commands;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Aspire.Tests;

[Collection("Native evidence program")]
public sealed class EvidenceValidationCommandTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("appsurface-validation-commands-").FullName;

    [Fact]
    public async Task PlanRunAndVerify_CompleteADocsOnlyChangeThroughTheCommandLine()
    {
        var policy = TestPathUtils.PathUnder(TestPathUtils.FindRepoRoot(AppContext.BaseDirectory), ".github", "evidence.policy.json");
        var paths = TestPathUtils.PathUnder(_root, "paths.json");
        await File.WriteAllBytesAsync(paths, EvidenceCanonicalJson.Serialize(new[] { new NormalizedDiffPath("README.md") }));
        var planDirectory = TestPathUtils.PathUnder(_root, "plan");
        var plan = TestPathUtils.PathUnder(planDirectory, "evidence-plan.json");
        var proof = TestPathUtils.PathUnder(_root, "proof");

        await RunAsync("plan", "--policy", policy, "--changed-paths", paths, "--scope", "coverage", "--output", planDirectory);
        await RunAsync("run", "--policy", policy, "--changed-paths", paths, "--scope", "coverage", "--plan", plan, "--output", proof);
        await RunAsync("verify", "--policy", policy, "--changed-paths", paths, "--scope", "coverage", "--plan", plan,
            "--manifest", TestPathUtils.PathUnder(proof, "evidence-manifest.json"),
            "--artifact-root", TestPathUtils.PathUnder(proof, "artifacts"));
    }

    [Fact]
    public void Run_ForwardsEveryOptionToTheTypedRequest()
    {
        var command = new RunCommand(new EvidenceValidationInvocation(CancellationToken.None))
        {
            Policy = "policy",
            ChangedPaths = "paths",
            Scope = "coverage",
            Plan = "plan",
            Output = "output",
            Repository = "repository",
            Dotnet = "dotnet",
            Package = "package",
            PackageVersion = "version",
            SourceCommit = "commit",
            ScratchParent = "scratch",
            CoverageCli = "cli",
            DiffBase = "base",
            DiffFile = "patch",
            NativeCoverageDirectory = "native",
            NativeCoverageContractVersion = 3,
            CoverageCollection = "collection",
            EvidenceAttempt = 2,
            CoverageScheduleTimings = "timings",
        };

        Assert.Equal(new RepositoryEvidenceRequest(RepositoryEvidenceOperation.Run, "policy", "paths")
        {
            Scope = "coverage",
            Plan = "plan",
            Output = "output",
            Repository = "repository",
            Dotnet = "dotnet",
            Package = "package",
            PackageVersion = "version",
            SourceCommit = "commit",
            ScratchParent = "scratch",
            CoverageCli = "cli",
            DiffBase = "base",
            DiffFile = "patch",
            NativeCoverageDirectory = "native",
            NativeCoverageContractVersion = 3,
            CoverageCollection = "collection",
            EvidenceAttempt = 2,
            CoverageScheduleTimings = "timings",
        }, command.CreateRequest());
    }

    [Fact]
    public void Converters_AcceptDocumentedValuesAndRejectOthers()
    {
        Assert.Equal(1048576, new ByteLimitConverter().Convert("1048576"));
        Assert.Throws<CommandException>(() => new ByteLimitConverter().Convert("-1"));
        Assert.Equal(2, new NativeContractVersionConverter().Convert("2"));
        Assert.Equal(3, new NativeContractVersionConverter().Convert("3"));
        Assert.Throws<CommandException>(() => new NativeContractVersionConverter().Convert("03"));
        Assert.Equal(2, new EvidenceAttemptConverter().Convert("2"));
        Assert.Throws<CommandException>(() => new EvidenceAttemptConverter().Convert("0"));
        Assert.Throws<CommandException>(() => new EvidenceAttemptConverter().Convert("+1"));
        Assert.True(new NoRestoreConverter().Convert(null));
        Assert.True(new NoRestoreConverter().Convert("true"));
        Assert.False(new NoRestoreConverter().Convert("false"));
        Assert.Throws<CommandException>(() => new NoRestoreConverter().Convert("yes"));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static async Task RunAsync(params string[] args)
    {
        using var console = new FakeInMemoryConsole();
        var exitCode = await Program.RunAsync(args, console: console);
        Assert.True(exitCode == 0, args[0] + " failed: " + console.ReadErrorString());
    }
}
