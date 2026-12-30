using System.Xml.Linq;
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
    public void CandidateFeed_PacksDependenciesOnlyAfterTheirSourceBuild()
    {
        var request = new PackedCandidateFeed.Request(_root, TestDotnetHost.ResolveExisting(),
            TestPathUtils.PathUnder(_root, "feed"), "1.0.0", new string('a', 40), PackedCandidateFeed.Mode.Reuse);
        PackedCandidatePackages.Package[] projects =
            [PackedCandidatePackages.Tool, .. PackedCandidatePackages.NeutralLibraries, .. PackedCandidatePackages.ReuseLibraries];
        var steps = request.PackSteps(projects).ToArray();

        Assert.Equal(projects.OrderBy(p => p.Id), steps.Select(step => step.Project).OrderBy(p => p.Id));
        Assert.Equal([PackedCandidatePackages.ToolId, PackedCandidatePackages.AspireId],
            steps.Where(step => !step.NoBuild).Select(step => step.Project.Id));
        Assert.Equal(PackedCandidatePackages.Tool, steps[0].Project);
        Assert.Equal(PackedCandidatePackages.AspireId, steps[^2].Project.Id);
        Assert.Equal(PackedCandidatePackages.ReadinessId, steps[^1].Project.Id);
        Assert.Equal(steps, (request with { NoRestore = true }).PackSteps(projects));

        // Moving Aspire and Readiness ahead of the CLI must not split the dependency batch or change its order.
        var bundled = projects.Where(project => project.Id is not (PackedCandidatePackages.ToolId
            or PackedCandidatePackages.AspireId or PackedCandidatePackages.ReadinessId)).ToArray();
        Assert.Equal(steps, request.PackSteps([steps[^1].Project, steps[^2].Project, .. bundled, PackedCandidatePackages.Tool]));
        Assert.DoesNotContain(request.PackSteps([.. bundled, steps[^1].Project]), step => step.NoBuild);
        Assert.DoesNotContain((request with { ToolArchive = "cli.nupkg", NoRestore = true }).PackSteps(projects[1..]), step => step.NoBuild);
        Assert.DoesNotContain((request with { Selection = PackedCandidateFeed.Mode.ExtendNeutral }).PackSteps(PackedCandidatePackages.ReuseLibraries),
            step => step.NoBuild);
        Assert.DoesNotContain((request with { Selection = PackedCandidateFeed.Mode.Neutral }).PackSteps(PackedCandidatePackages.NeutralLibraries),
            step => step.NoBuild);

        // The successful Aspire pack must still build the exact Readiness project used by the last step.
        var repository = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
        var aspire = TestPathUtils.PathUnder(repository, steps[^2].Project.ProjectPath);
        var readiness = TestPathUtils.PathUnder(repository, steps[^1].Project.ProjectPath);
        var reference = Path.GetRelativePath(Path.GetDirectoryName(aspire)!, readiness).Replace('\\', '/');
        Assert.Contains(XDocument.Load(aspire).Descendants("ProjectReference"), element =>
            (string?)element.Attribute("Include") == reference && !element.Elements().Any()
            && element.AncestorsAndSelf().All(ancestor => ancestor.Attribute("Condition") is null));
    }

    [Fact]
    public async Task CandidateFeed_OnlyReusesOutputsOfTheSelectedReleaseCommit()
    {
        var feed = TestPathUtils.PathUnder(_root, "release-feed");
        var commit = new string('a', 40);
        var request = new PackedCandidateFeed.Request(_root, TestDotnetHost.ResolveExisting(), feed, "1.0.0",
            commit, PackedCandidateFeed.Mode.Reuse, NoRestore: true)
        {
            BuiltReleaseCommit = commit,
        };
        PackedCandidatePackages.Package[] projects =
            [PackedCandidatePackages.Tool, .. PackedCandidatePackages.NeutralLibraries, .. PackedCandidatePackages.ReuseLibraries];
        var verified = Assert.Single(request.PackGroups(projects));
        Assert.Equal(projects, verified.Select(step => step.Project));
        Assert.All(verified, step => Assert.True(step.NoBuild));
        var source = request with { BuiltReleaseCommit = null };
        Assert.Equal((PackedCandidatePackages.Tool, false), Assert.Single(source.PackGroups(projects).First()));
        Assert.Throws<ValidationUsageException>((request with { BuiltReleaseCommit = new string('b', 40) }).Validate);
        Assert.Throws<ValidationUsageException>((request with { NoRestore = false }).Validate);
        Assert.Throws<ValidationUsageException>((request with { ToolArchive = "cli.nupkg" }).Validate);
        Assert.Throws<ValidationUsageException>((request with { Selection = PackedCandidateFeed.Mode.Neutral }).Validate);
        var neutral = request with { Selection = PackedCandidateFeed.Mode.Neutral, ToolArchive = "cli.nupkg" };
        var extend = request with { Selection = PackedCandidateFeed.Mode.ExtendNeutral };
        foreach (var (phase, libraries) in new[]
                 {
                     (neutral, PackedCandidatePackages.NeutralLibraries),
                     (extend, PackedCandidatePackages.ReuseLibraries),
                 })
        {
            phase.Validate();
            var group = Assert.Single(phase.PackGroups(libraries));
            Assert.Equal(libraries, group.Select(step => step.Project));
            Assert.All(group, step => Assert.True(step.NoBuild));
            Assert.DoesNotContain((phase with { BuiltReleaseCommit = null }).PackSteps(libraries), step => step.NoBuild);
        }

        await Assert.ThrowsAsync<PackedCandidateFeed.PreparationException>(() =>
            PackedCandidateFeed.PrepareAsync(request, CancellationToken.None));
        var project = TestPathUtils.PathUnder(_root, PackedCandidatePackages.Tool.ProjectPath);
        var toolDirectory = Path.GetDirectoryName(project)!;
        Directory.CreateDirectory(toolDirectory);
        await File.WriteAllTextAsync(TestPathUtils.PathUnder(toolDirectory, "MSBuild.rsp"), "-p:ToolOnly=true");
        Assert.Collection(request.PackGroups(projects),
            tool => Assert.Equal((PackedCandidatePackages.Tool, true), Assert.Single(tool)),
            libraries => Assert.Equal(projects[1..], libraries.Select(step => step.Project)));
        var output = TestPathUtils.PathUnder(toolDirectory, "bin", "Release", "net10.0");
        Directory.CreateDirectory(output);
        File.Copy(typeof(EvidenceValidationCommandTests).Assembly.Location,
            TestPathUtils.PathUnder(output, PackedCandidatePackages.ToolId + ".dll"));
        var failure = await Assert.ThrowsAsync<PackedCandidateFeed.PreparationException>(() =>
            PackedCandidateFeed.PrepareAsync(request, CancellationToken.None));
        Assert.Contains(PackedCandidatePackages.ToolId, failure.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(feed));
    }

    [Fact]
    public async Task CandidateFeed_RunsFourSequentialPacksAndChecksEveryArchive()
    {
        // Real SDK dispatch with tiny Pack targets. The full consumer journey checks package contents.
        TestSdkSelection.CopyTo(_root);
        var feed = TestPathUtils.PathUnder(_root, "feed");
        var request = new PackedCandidateFeed.Request(_root, TestDotnetHost.ResolveExisting(),
            feed, "1.0.0", new string('a', 40), PackedCandidateFeed.Mode.Reuse, NoRestore: true);
        var packages = PackedCandidatePackages.RequiredArchives.Concat(PackedCandidatePackages.OptionalArchives).ToArray();
        foreach (var package in packages)
        {
            var path = TestPathUtils.PathUnder(_root, package.ProjectPath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var build = package.Id is PackedCandidatePackages.ToolId or PackedCandidatePackages.AspireId;
            await File.WriteAllTextAsync(path, $$"""
                <Project>
                  <Target Name="Pack">
                    <Error Condition="'$(Configuration)' != 'Release' Or '$(RepositoryCommit)' != '{{request.SourceCommit}}'" Text="Wrong candidate identity" />
                    <Error Condition="'$(NoBuild)' {{(build ? "==" : "!=")}} 'true'" Text="Unexpected build mode" />
                    <WriteLinesToFile File="$(PackageOutputPath)/{{package.Id}}.$(PackageVersion).nupkg" Lines="{{package.Id}}" />
                  </Target>
                </Project>
                """);
        }

        await PackedCandidateFeed.PrepareAsync(request, CancellationToken.None);

        var logs = TestPathUtils.PathUnder(feed, "pack-logs");
        Assert.Equal(4, Directory.GetFiles(logs, "pack-*.log").Length);
        Assert.Single(Directory.GetFiles(logs, "pack-*-batch.log"));
        foreach (var package in packages)
        {
            var archive = TestPathUtils.PathUnder(feed, package.ArchiveName(request.Version));
            Assert.Equal([package.Id], await File.ReadAllLinesAsync(archive));
        }

        // A successful batch exit cannot hide an absent archive in the middle of the group.
        var missing = packages.Single(package => package.Id == PackedCandidatePackages.ContractsId);
        await File.WriteAllTextAsync(TestPathUtils.PathUnder(_root, missing.ProjectPath),
            """<Project><Target Name="Pack" /></Project>""");
        var second = request with { Output = TestPathUtils.PathUnder(_root, "missing") };
        var failure = await Assert.ThrowsAsync<PackedCandidateFeed.PreparationException>(() =>
            PackedCandidateFeed.PrepareAsync(second, CancellationToken.None));
        Assert.Contains(missing.Id, failure.Message, StringComparison.Ordinal);
        Assert.EndsWith("-batch.log", failure.LogPath, StringComparison.Ordinal);
        Assert.False(File.Exists(TestPathUtils.PathUnder(second.Output, PackedCandidatePackages.AspireId + ".1.0.0.nupkg")));
    }

    [Fact]
    public async Task DirectCandidateFeedRequests_ApplyTheSameRulesAsTheCommandBeforeCreatingOutput()
    {
        var output = TestPathUtils.PathUnder(_root, "feed-output");
        var valid = new PackedCandidateFeed.Request(_root, TestDotnetHost.Resolve(), output, "1.0.0", new string('a', 40),
            PackedCandidateFeed.Mode.Neutral);
        (PackedCandidateFeed.Request Request, string Option)[] invalid =
        [
            (valid with { Version = "bad/version" }, "--version"),
            (valid with { SourceCommit = "source" }, "--source-commit"),
            (valid with { Dotnet = "dotnet" }, "--dotnet"),
            (valid with { Output = _root }, "--output"),
            (valid with { Selection = PackedCandidateFeed.Mode.ExtendNeutral, ToolArchive = "cli.nupkg" }, "--package"),
        ];

        foreach (var (request, option) in invalid)
        {
            var exception = await Assert.ThrowsAsync<ValidationUsageException>(() =>
                PackedCandidateFeed.PrepareAsync(request, CancellationToken.None));
            Assert.StartsWith(option, exception.Message, StringComparison.Ordinal);
        }

        // A valid request gets past validation and only then fails on the missing supplied archive.
        await Assert.ThrowsAsync<PackedCandidateFeed.PreparationException>(() => PackedCandidateFeed.PrepareAsync(
            valid with { ToolArchive = TestPathUtils.PathUnder(_root, "missing.nupkg") }, CancellationToken.None));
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
