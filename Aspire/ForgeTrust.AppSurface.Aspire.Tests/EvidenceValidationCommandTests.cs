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
            FullCoverage = true,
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
            NativeCoverageDirectory = "native",
            NativeCoverageContractVersion = 3,
            CoverageCollection = "collection",
            EvidenceAttempt = 2,
            CoverageScheduleTimings = "timings",
        };

        Assert.Equal(new RepositoryEvidenceRequest(RepositoryEvidenceOperation.Run, "policy", "paths")
        {
            Scope = "coverage",
            FullCoverage = true,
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
            NativeCoverageDirectory = "native",
            NativeCoverageContractVersion = 3,
            CoverageCollection = "collection",
            EvidenceAttempt = 2,
            CoverageScheduleTimings = "timings",
        }, command.CreateRequest());
    }

    [Fact]
    public void PlanAndVerify_ForwardFullCoverage()
    {
        // Only pushes to main pass true, so no pull request run would notice a dropped value.
        var invocation = new EvidenceValidationInvocation(CancellationToken.None);
        var plan = new PlanCommand(invocation) { Policy = "policy", ChangedPaths = "paths", Scope = "coverage", FullCoverage = true, Output = "output" };
        var verify = new VerifyCommand(invocation)
        {
            Policy = "policy",
            ChangedPaths = "paths",
            Scope = "coverage",
            FullCoverage = true,
            Plan = "plan",
            Manifest = "manifest",
            ArtifactRoot = "artifacts",
        };

        Assert.True(plan.CreateRequest().FullCoverage);
        Assert.True(verify.CreateRequest().FullCoverage);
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
        Assert.True(new FullCoverageConverter().Convert(null));
        Assert.True(new FullCoverageConverter().Convert("true"));
        Assert.False(new FullCoverageConverter().Convert("false"));
    }

    [Theory]
    [InlineData("collect --repository {root} --event-file {file} --output {new} --event-name pussh", "--event-name must be")]
    [InlineData("collect-coverage --repository {root} --output {new} --dotnet {missing}", "--dotnet must name")]
    [InlineData("collect-coverage --repository {root} --output {new} --dotnet dotnet", "--dotnet must name")]
    [InlineData("collect-coverage --repository {root} --output {root} --dotnet {file}", "--output must be fresh")]
    [InlineData("capture-native --repository {root} --report {file} --raw-report {file} --output {new} --dotnet {missing}", "--dotnet must name")]
    [InlineData("capture-native --repository {root} --report {file} --raw-report {file} --output {root} --dotnet {file}", "--output must be fresh")]
    [InlineData("reuse-package-proof --feed {root} --version 1.0.0 --source-commit {commit} --output {new} --dotnet {missing}", "--dotnet must name")]
    [InlineData("reuse-package-proof --feed {root} --version 1.0.0 --source-commit {commit} --output {root} --dotnet {file}", "--output must be fresh")]
    [InlineData("reuse-package-proof --feed {root} --version bad/version --source-commit {commit} --output {new} --dotnet {file}", "--version must be")]
    [InlineData("reuse-package-proof --feed {root} --version 1.0.0 --source-commit abc --output {new} --dotnet {file}", "--source-commit must be")]
    [InlineData("pack-candidate-feed --repository {root} --output {new} --version 1.0.0 --source-commit {commit} --dotnet {file} --mode extend-neutral --package {file}", "--package cannot")]
    [InlineData("run --policy {file} --changed-paths {file} --plan {file} --output {new} --native-coverage-directory {root}", "--native-coverage-directory requires --diff-base")]
    [InlineData("run --policy {file} --changed-paths {file} --plan {file} --output {new} --native-coverage-contract-version 2", "--native-coverage-contract-version requires")]
    [InlineData("run --policy {file} --changed-paths {file} --plan {file} --output {new} --native-coverage-directory {root} --native-coverage-contract-version 3 --diff-base main", "--diff-base must be a full lowercase")]
    [InlineData("run --policy {file} --changed-paths {file} --plan {file} --output {new} --dotnet dotnet", "--dotnet must name")]
    [InlineData("run --policy {file} --changed-paths {file} --plan {file} --output {root}", "--output must be fresh")]
    [InlineData("run --policy {file} --changed-paths {file} --plan {file} --output {new} --version bad/version", "--version must be")]
    [InlineData("run --policy {file} --changed-paths {file} --plan {file} --output {new} --source-commit abc", "--source-commit must be")]
    [InlineData("package-recipe --package {file} --version 1.0.0 --source-commit {commit} --output {new} --dotnet dotnet", "--dotnet must name")]
    [InlineData("pack-candidate-feed --repository {root} --output {new} --version 1.0.0 --source-commit {commit} --dotnet dotnet --mode neutral", "--dotnet must name")]
    [InlineData("reuse-package-proof --feed {root} --version 1.0.0 --source-commit {commit} --output {new} --dotnet dotnet", "--dotnet must name")]
    [InlineData("local-plan --repository {root} --dotnet dotnet", "--dotnet must name")]
    [InlineData("local-plan --repository {root} --output {root}", "--output must be fresh")]
    [InlineData("plan --policy {file} --changed-paths {file} --output {new} --full-coverage true", "--full-coverage requires --scope coverage")]
    [InlineData("local --repository {root} --scope packages --full-coverage", "--full-coverage requires --scope coverage")]
    [InlineData("local --repository {root} --scope typo", "--scope must be")]
    [InlineData("local-plan --repository {root} --scope typo", "--scope must be")]
    public async Task InvalidOptionValues_AreUsageErrorsThatNameTheOption(string commandLine, string diagnostic)
    {
        var file = TestPathUtils.PathUnder(_root, "file.json");
        await File.WriteAllTextAsync(file, "{}");
        var output = TestPathUtils.PathUnder(_root, "new-output");
        var args = commandLine.Split(' ').Select(argument => argument switch
        {
            "{root}" => _root,
            "{file}" => file,
            "{new}" => output,
            "{missing}" => TestPathUtils.PathUnder(_root, "missing-dotnet"),
            "{commit}" => new string('a', 40),
            _ => argument,
        }).ToArray();
        using var console = new FakeInMemoryConsole();

        Assert.Equal(2, await Program.RunAsync(args, console: console));

        Assert.Contains("Invalid option: " + diagnostic, console.ReadErrorString(), StringComparison.Ordinal);
        Assert.False(Directory.Exists(output));
    }

    [Fact]
    public async Task DirectWorkflowRequests_ApplyTheSameRulesAsTheCommandsBeforeReadingInputs()
    {
        var missing = TestPathUtils.PathUnder(_root, "missing.json");
        var run = new RepositoryEvidenceRequest(RepositoryEvidenceOperation.Run, missing, missing);
        RepositoryEvidenceRequest[] requests =
        [
            run with { Scope = "typo" },
            run with { FullCoverage = true },
            run with { Output = _root },
            run with { Dotnet = "dotnet" },
            run with { PackageVersion = "bad/version" },
            run with { SourceCommit = "abc" },
            run with { CoverageCli = "appsurface" },
            run with { DiffBase = "-x" },
            run with { NativeCoverageDirectory = _root },
            run with { NativeCoverageContractVersion = 2 },
            run with { NativeCoverageContractVersion = 4, NativeCoverageDirectory = _root, DiffBase = "main" },
            run with { NativeCoverageContractVersion = 3, NativeCoverageDirectory = _root, DiffBase = "main" },
        ];

        foreach (var request in requests)
            await Assert.ThrowsAsync<ValidationUsageException>(() => RepositoryEvidenceWorkflow.RunAsync(request, CancellationToken.None));
        // A valid request gets past validation and only then fails on the missing policy.
        await Assert.ThrowsAsync<InvalidDataException>(() => RepositoryEvidenceWorkflow.RunAsync(run, CancellationToken.None));
        // The parser never binds a dash-prefixed value, so only a direct caller can supply one.
        await Assert.ThrowsAsync<ValidationUsageException>(() => new LocalEvidenceWorkflow().RunAsync(
            new LocalEvidenceRequest(PlanOnly: true) { Repository = _root, Base = "-x" }, CancellationToken.None));
    }

    [Fact]
    public async Task DirectPackageRecipeRequests_ApplyTheSameRulesAsTheCommandBeforeReadingInputs()
    {
        var output = TestPathUtils.PathUnder(_root, "recipe-output");
        var valid = new PackageRecipeWorkflow.Request(TestPathUtils.PathUnder(_root, "missing.nupkg"), "1.0.0",
            new string('a', 40), TestDotnetHost.Resolve(), output);
        (PackageRecipeWorkflow.Request Request, string Option)[] invalid =
        [
            (valid with { Version = "bad/version" }, "--version"),
            (valid with { SourceCommit = "source" }, "--source-commit"),
            (valid with { DotnetPath = "dotnet" }, "--dotnet"),
            (valid with { OutputDirectory = _root }, "--output"),
            (valid with { Mode = "typo" }, "--mode"),
            (valid with { MaximumScratchBytes = 0 }, "--maximum-scratch-bytes"),
            (valid with { MinimumFreeBytes = -1 }, "--minimum-free-bytes"),
        ];

        foreach (var (request, option) in invalid)
        {
            var exception = await Assert.ThrowsAsync<ValidationUsageException>(() =>
                PackageRecipeWorkflow.RunAsync(request, TextWriter.Null, CancellationToken.None));
            Assert.StartsWith(option, exception.Message, StringComparison.Ordinal);
        }

        // A valid request gets past validation and only then fails on the missing package.
        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            PackageRecipeWorkflow.RunAsync(valid, TextWriter.Null, CancellationToken.None));
        Assert.False(Directory.Exists(output));
    }

    [Fact]
    public void ProducerCatalog_DeclaresEveryRepositoryProducerAndRejectsTheRecipeOnlyJourney()
    {
        Assert.All(EvidenceProducerCatalog.RepositoryIds, id => Assert.Equal(id, EvidenceProducerCatalog.Declaration(id).Id));
        Assert.Equal(EvidenceProducerCatalog.NativeFanInId, EvidenceProducerCatalog.NativeFanInDeclaration().Id);
        Assert.Throws<ArgumentException>(() => EvidenceProducerCatalog.Declaration(EvidenceProducerCatalog.NativeFanInId));
    }

    [Fact]
    public async Task ReuseProofRejection_ReportsTheReasonToTheSuppliedConsole()
    {
        using var console = new FakeInMemoryConsole();

        var exitCode = await Program.RunAsync(["reuse-package-proof", "--feed", TestPathUtils.PathUnder(_root, "missing-feed"),
            "--version", "1.0.0", "--source-commit", new string('a', 40), "--dotnet", TestDotnetHost.Resolve(),
            "--output", TestPathUtils.PathUnder(_root, "proof")], console: console);

        Assert.Equal(1, exitCode);
        Assert.Contains("ASEVD917 Packed reuse proof failed at admission", console.ReadErrorString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task OverlappingCommands_KeepSeparateConsoles()
    {
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var firstConsole = new FakeInMemoryConsole();
        using var secondConsole = new FakeInMemoryConsole();

        var first = Program.RunAsync(CoverageArguments("first"), console: firstConsole, collectCoverage: async (_, _) =>
        {
            firstStarted.SetResult();
            await releaseFirst.Task;
            ValidationConsole.Out.WriteLine("first collector");
        });
        await firstStarted.Task;
        Assert.Equal(0, await Program.RunAsync(CoverageArguments("second"), console: secondConsole, collectCoverage: (_, _) =>
        {
            ValidationConsole.Error.WriteLine("second collector");
            return Task.CompletedTask;
        }));
        releaseFirst.SetResult();

        Assert.Equal(0, await first);
        Assert.Contains("first collector", firstConsole.ReadOutputString(), StringComparison.Ordinal);
        Assert.Contains("second collector", secondConsole.ReadErrorString(), StringComparison.Ordinal);
        Assert.DoesNotContain("first collector", secondConsole.ReadOutputString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task NestedCommandWithoutAConsole_DoesNotWriteToItsCallersConsole()
    {
        using var outer = new FakeInMemoryConsole();

        Assert.Equal(0, await Program.RunAsync(CoverageArguments("outer"), console: outer, collectCoverage: async (_, _) =>
        {
            Assert.Equal(0, await Program.RunAsync(CoverageArguments("inner"), collectCoverage: (_, _) =>
            {
                Assert.Same(System.Console.Out, ValidationConsole.Out);
                return Task.CompletedTask;
            }));
            ValidationConsole.Out.WriteLine("outer again");
        }));

        Assert.Contains("outer again", outer.ReadOutputString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SuppliedConsoleCancellation_ReturnsTheCancelledExitCode()
    {
        using var console = new FakeInMemoryConsole();

        var exitCode = await Program.RunAsync(CoverageArguments("cancelled"), console: console, collectCoverage: (_, token) =>
        {
            console.RequestCancellation();
            return Task.Delay(Timeout.InfiniteTimeSpan, token);
        });

        Assert.Equal(130, exitCode);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string[] CoverageArguments(string output) => ["collect-coverage", "--repository", _root,
        "--dotnet", TestDotnetHost.Resolve(), "--output", TestPathUtils.PathUnder(_root, output)];

    private static async Task RunAsync(params string[] args)
    {
        using var console = new FakeInMemoryConsole();
        var exitCode = await Program.RunAsync(args, console: console);
        Assert.True(exitCode == 0, args[0] + " failed: " + console.ReadErrorString());
    }
}
