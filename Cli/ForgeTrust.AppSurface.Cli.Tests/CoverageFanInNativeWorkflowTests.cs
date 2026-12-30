using System.Diagnostics;
using System.Text.Json;
using System.Xml.Linq;
using ForgeTrust.AppSurface.Coverage;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Cli.Tests;

[Collection("CoverageGate process state")]
[Trait("TestHost", "coverage-native")]
public sealed class CoverageFanInNativeWorkflowTests(CoverageFanInNativeWorkflowTests.ConsumerTemplate template)
    : IClassFixture<CoverageFanInNativeWorkflowTests.ConsumerTemplate>
{
    [Theory]
    [InlineData("--assume-unchanged")]
    [InlineData("--skip-worktree")]
    [InlineData("ignored-submodule")]
    [InlineData("hidden-edit-in-submodule")]
    [InlineData("hidden-edit-in-inactive-submodule")]
    [InlineData("replaced-submodule-tree")]
    public async Task CollectChecksSourceEvenWhenGitHidesChanges(string setting)
    {
        var submodule = setting is "ignored-submodule" or "hidden-edit-in-submodule"
            or "hidden-edit-in-inactive-submodule" or "replaced-submodule-tree";
        using var fixture = await Fixture.CreateAsync(template, restore: false, submoduleSetting: submodule ? setting : null);
        if (!submodule) await fixture.HideTrackedEditAsync(setting);
        var policy = await fixture.PolicyAsync();
        using var progress = new StringWriter();

        var result = await CoverageFanIn.CollectAndCaptureAsync(new CoverageCollectRequest(
            policy, fixture.Repository, fixture.PrimaryCapture, fixture.PrimaryCollection, "primary", 180,
            NoRestore: true), progress: progress);

        Assert.Equal(CoverageOperationOutcome.Rejected, result.Outcome);
        Assert.Equal("ASCOV302", Assert.Single(result.Diagnostics).Code);
        Assert.Null(result.Observation);
        Assert.Empty(progress.ToString());
        Assert.False(Directory.Exists(fixture.PrimaryCollection));
        Assert.False(Directory.Exists(fixture.PrimaryCapture));
    }

    [Theory]
    [InlineData("primary")]
    [InlineData("native")]
    public async Task CollectRejectsIgnoredProjectOutsidePinnedSource(string producerId)
    {
        using var fixture = await Fixture.CreateAsync(template, restore: false);
        var ignored = fixture.TestProjects[0];
        await fixture.IgnoreTestProjectAsync(ignored);
        var policy = await fixture.PolicyAsync();
        if (producerId == "native")
            policy = policy with { TestProjects = [fixture.TestProjects[1]] };
        using var progress = new StringWriter();

        var result = await CoverageFanIn.CollectAndCaptureAsync(new CoverageCollectRequest(
            policy, fixture.Repository, fixture.PrimaryCapture, fixture.PrimaryCollection, producerId, 180,
            NoRestore: true), progress: progress);

        Assert.Empty(progress.ToString());
        Assert.Equal(CoverageOperationOutcome.Rejected, result.Outcome);
        Assert.Equal("ASCOV302", Assert.Single(result.Diagnostics).Code);
        Assert.Null(result.Observation);
        Assert.False(result.Effects.GenerationCommitted);
        Assert.False(Directory.Exists(fixture.PrimaryCollection));
        Assert.False(Directory.Exists(fixture.PrimaryCapture));
        Assert.True(File.Exists(TestPathUtils.PathUnder(fixture.Repository, ignored)));
    }

    [Fact]
    public async Task CollectAcceptsProjectTrackedByAPinnedSubmodule()
    {
        // Restore only after the test project is present at its final submodule location.
        using var fixture = await Fixture.CreateAsync(template, restore: false);
        await fixture.PinFirstTestProjectAsSubmoduleAsync();
        var policy = await fixture.PolicyAsync();
        using var progress = new StringWriter();

        var result = await CoverageFanIn.CollectAndCaptureAsync(new CoverageCollectRequest(
            policy, fixture.Repository, fixture.NativeCapture, fixture.NativeCollection, "native", 180,
            NoRestore: true), progress: progress);

        Assert.True(result.Outcome == CoverageOperationOutcome.Succeeded,
            JsonSerializer.Serialize(result) + Environment.NewLine + progress);
        Assert.Equal(CoverageObservation.CollectedExecution, result.Observation);
        Assert.True(result.Effects.GenerationCommitted);
    }

    [Theory]
    [InlineData("Consumer.Alpha.Tests/IgnoredTests.cs")]
    [InlineData("Consumer.Alpha.Tests/nested/bin/IgnoredTests.cs")]
    public async Task CollectRejectsIgnoredInputsThatTheSdkWouldCompile(string path)
    {
        using var fixture = await Fixture.CreateAsync(template, restore: false);
        await fixture.AddIgnoredFailingTestAsync(path);
        var policy = await fixture.PolicyAsync();
        using var progress = new StringWriter();

        var result = await CoverageFanIn.CollectAndCaptureAsync(new CoverageCollectRequest(
            policy, fixture.Repository, fixture.NativeCapture, fixture.NativeCollection, "native", 180,
            NoRestore: true), progress: progress);

        Assert.Empty(progress.ToString());
        Assert.Equal(CoverageOperationOutcome.Rejected, result.Outcome);
        Assert.Equal("ASCOV302", Assert.Single(result.Diagnostics).Code);
        Assert.Null(result.Observation);
        Assert.False(result.Effects.GenerationCommitted);
        Assert.False(Directory.Exists(fixture.NativeCollection));
        Assert.False(Directory.Exists(fixture.NativeCapture));
        Assert.True(File.Exists(TestPathUtils.PathUnder(fixture.Repository, path)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CollectRejectsIgnoredDirectoriesThatCanMasqueradeAsBuildOutput(bool leadingSpace)
    {
        using var fixture = await Fixture.CreateAsync(template, restore: false);
        var path = await fixture.AddBuildOutputAliasAsync(leadingSpace);
        var policy = await fixture.PolicyAsync();
        if (leadingSpace)
            policy = policy with { TestProjects = ["Root.Tests.csproj", .. policy.TestProjects] };
        using var progress = new StringWriter();

        var result = await CoverageFanIn.CollectAndCaptureAsync(new CoverageCollectRequest(
            policy, fixture.Repository, fixture.NativeCapture, fixture.NativeCollection, "native", 180,
            NoRestore: true), progress: progress);

        Assert.Empty(progress.ToString());
        Assert.Equal(CoverageOperationOutcome.Rejected, result.Outcome);
        Assert.Equal("ASCOV302", Assert.Single(result.Diagnostics).Code);
        Assert.Null(result.Observation);
        Assert.False(Directory.Exists(fixture.NativeCollection));
        Assert.False(Directory.Exists(fixture.NativeCapture));
        Assert.True(File.Exists(TestPathUtils.PathUnder(fixture.Repository, path)));
    }

    [Fact]
    public async Task CollectAcceptsCleanInactiveSubmoduleAndRejectsStaleConsumerBinariesAfterEdit()
    {
        using var fixture = await Fixture.CreateAsync(template, submoduleSetting: "clean-inactive-submodule");
        var healthyPolicy = await fixture.PolicyAsync();
        using var primaryProgress = new StringWriter();
        var primary = await CoverageFanIn.CollectAndCaptureAsync(new CoverageCollectRequest(
            healthyPolicy, fixture.Repository, fixture.PrimaryCapture, fixture.PrimaryCollection, "primary", 180,
            NoRestore: true), progress: primaryProgress);
        Assert.True(primary.Outcome == CoverageOperationOutcome.Succeeded,
            JsonSerializer.Serialize(primary) + Environment.NewLine + primaryProgress);
        Assert.Equal(CoverageObservation.CollectedExecution, primary.Observation);
        Assert.True(primary.Effects.GenerationCommitted);

        // The primary just built and ran this assembly. Leave it in place across the source edit.
        var assembly = TestPathUtils.PathUnder(fixture.Repository, "Consumer.Alpha.Tests", "bin", "Release",
            "net10.0", "Consumer.Alpha.Tests.dll");
        var healthyBytes = await File.ReadAllBytesAsync(assembly);
        Assert.NotEmpty(healthyBytes);
        await fixture.AddFailingNativeTestAsync();
        var policy = await fixture.PolicyAsync(useAllNative: true);
        Assert.NotEqual(healthyPolicy.Source.Commit, policy.Source.Commit);
        var request = new CoverageCollectRequest(policy, fixture.Repository, fixture.NativeCapture,
            fixture.NativeCollection, "native", 180, SolutionPath: fixture.Solution, NoRestore: true, NoBuild: true);

        var skippedBuild = await CoverageFanIn.CollectAndCaptureAsync(request);

        Assert.Equal(CoverageOperationOutcome.Rejected, skippedBuild.Outcome);
        Assert.Equal("noBuild", Assert.Single(skippedBuild.Diagnostics).Field);
        Assert.Null(skippedBuild.Observation);
        Assert.False(Directory.Exists(fixture.NativeCollection));
        Assert.False(Directory.Exists(fixture.NativeCapture));
        Assert.Equal(healthyBytes, await File.ReadAllBytesAsync(assembly));

        // The forced rebuild is the failed-project collection. Check the failure and its
        // publication boundary on the same invocation that had stale binaries available.
        using var progress = new StringWriter();
        var rebuilt = await CoverageFanIn.CollectAndCaptureAsync(request with { NoBuild = false },
            progress: progress, diagnostics: progress);

        Assert.Equal(CoverageOperationOutcome.Incomplete, rebuilt.Outcome);
        Assert.Null(rebuilt.Observation);
        Assert.False(rebuilt.Accepted);
        Assert.False(rebuilt.Verified);
        Assert.False(rebuilt.Effects.GenerationCommitted);
        Assert.DoesNotContain(fixture.Repository, progress.ToString(), StringComparison.Ordinal);
        Assert.False(Directory.Exists(fixture.NativeCapture));
        Assert.True(Directory.Exists(fixture.NativeCollection));
        Assert.NotEqual(healthyBytes, await File.ReadAllBytesAsync(assembly));
        var path = TestPathUtils.PathUnder(fixture.NativeCollection, "timings.json");
        using var timings = JsonDocument.Parse(await File.ReadAllBytesAsync(path));
        Assert.Contains(timings.RootElement.GetProperty("projects").EnumerateArray(),
            project => project.GetProperty("exitCode").GetInt32() != 0);
    }

    [Theory]
    [InlineData("foreign-platform")]
    [InlineData("populated-collection")]
    public async Task NativeCollectionCannotPublishWhenExecutionOrDestinationIsInvalid(string scenario)
    {
        using var fixture = await Fixture.CreateAsync(template, restore: false);
        var policy = await fixture.PolicyAsync(useAllNative: true);
        if (scenario == "foreign-platform")
        {
            var native = policy.Supplements[0];
            policy = policy with
            {
                Supplements = [native with { Platform = OperatingSystem.IsWindows() ? "Linux" : "Windows" }]
            };
        }
        var sentinel = TestPathUtils.PathUnder(fixture.NativeCollection, "caller-owned.txt");
        if (scenario == "populated-collection")
        {
            Directory.CreateDirectory(fixture.NativeCollection);
            await File.WriteAllTextAsync(sentinel, "preserve this collection");
        }
        using var progress = new StringWriter();

        var result = await CoverageFanIn.CollectAndCaptureAsync(new CoverageCollectRequest(
            policy, fixture.Repository, fixture.NativeCapture, fixture.NativeCollection, "native", 180,
            SolutionPath: fixture.Solution, Parallelism: 1, NoRestore: true), progress: progress, diagnostics: progress);

        Assert.Equal(CoverageOperationOutcome.Rejected, result.Outcome);
        Assert.False(result.Accepted);
        Assert.False(result.Verified);
        Assert.False(result.Effects.GenerationCommitted);
        Assert.False(Directory.Exists(fixture.NativeCapture));
        Assert.DoesNotContain(fixture.Repository, progress.ToString(), StringComparison.Ordinal);
        if (scenario == "populated-collection")
        {
            Assert.Equal("preserve this collection", await File.ReadAllTextAsync(sentinel));
            Assert.Equal([sentinel], Directory.GetFiles(fixture.NativeCollection));
        }
        else
            Assert.False(Directory.Exists(fixture.NativeCollection));
    }

    [Fact]
    public async Task Public_collect_and_capture_runs_primary_normalization_and_exact_native_collector_projection()
    {
        using var fixture = await Fixture.CreateAsync(template);
        // The two collector inventories have the same primary source, projects and instrumentation.
        // Declare both up front so the primary capture is bound to the complete policy exactly once.
        var single = await fixture.PolicyAsync();
        var policy = single with { Supplements = [single.Supplements[0], fixture.AllNative("native-all")] };
        using var progress = new StringWriter();

        var primary = await CoverageFanIn.CollectAndCaptureAsync(new CoverageCollectRequest(
            policy, fixture.Repository, fixture.PrimaryCapture, fixture.PrimaryCollection, "primary", 180,
            SolutionPath: fixture.Solution, Parallelism: 1, NoRestore: true), progress: progress, diagnostics: progress);

        Assert.True(primary.Outcome == CoverageOperationOutcome.Succeeded,
            JsonSerializer.Serialize(primary) + Environment.NewLine + progress);
        Assert.Equal("collect", primary.Operation);
        Assert.Equal(CoverageObservation.CollectedExecution, primary.Observation);
        Assert.False(primary.Accepted);
        Assert.False(primary.Verified);
        Assert.True(primary.Effects.GenerationCommitted);
        Assert.Contains(primary.Artifacts, artifact => artifact.Role == "coverage.cobertura.xml");
        Assert.Contains(primary.Artifacts, artifact => artifact.Role == "timings.json");
        using (var timings = JsonDocument.Parse(File.ReadAllBytes(TestPathUtils.PathUnder(fixture.PrimaryCapture, "timings.json"))))
        {
            var projects = timings.RootElement.GetProperty("projects").EnumerateArray().ToArray();
            Assert.Equal(fixture.TestProjects.Length, projects.Length);
            Assert.All(projects, project =>
            {
                Assert.Equal(0, project.GetProperty("exitCode").GetInt32());
                Assert.Equal("completed", project.GetProperty("executionStatus").GetString());
                Assert.Equal("produced", project.GetProperty("coverageArtifactStatus").GetString());
            });
        }

        var captures = new List<string>();
        var imports = new List<string>();
        foreach (var producer in policy.Supplements)
        {
            var capture = TestPathUtils.PathUnder(fixture.Temp.Path, producer.Id + "-capture");
            var collection = TestPathUtils.PathUnder(fixture.Temp.Path, producer.Id + "-collection");
            var native = await CoverageFanIn.CollectAndCaptureAsync(new CoverageCollectRequest(
                policy, fixture.Repository, capture, collection, producer.Id, 180,
                SolutionPath: fixture.Solution, Parallelism: 1, NoRestore: true), progress: progress, diagnostics: progress);

            Assert.True(native.Outcome == CoverageOperationOutcome.Succeeded,
                JsonSerializer.Serialize(native) + Environment.NewLine + progress);
            Assert.Equal(CoverageObservation.CollectedExecution, native.Observation);
            Assert.False(native.Accepted);
            Assert.True(native.Effects.GenerationCommitted);
            Assert.Contains(native.Artifacts, artifact => artifact.Role == "collector-inventory.json");

            captures.Add(capture);
            imports.Add(await VerifyAndImportAsync(fixture, policy, producer, collection, capture));
        }

        var composition = await CoverageFanIn.ComposeAsync(new CoverageComposeRequest(
            policy, fixture.Repository, fixture.PrimaryCapture, captures, fixture.Composition));
        Assert.Equal(CoverageOperationOutcome.Succeeded, composition.Outcome);
        Assert.Equal(CoverageObservation.CollectedExecution, composition.Observation);
        Assert.False(composition.Accepted);
        Assert.False(composition.Verified);
        Assert.DoesNotContain("private-test-output-sentinel", progress.ToString());
        Assert.DoesNotContain(fixture.Repository, progress.ToString());

        var importedComposition = TestPathUtils.PathUnder(fixture.Temp.Path, "imported-composition");
        Assert.Equal(CoverageOperationOutcome.Succeeded, (await CoverageFanIn.ComposeAsync(new(
            policy, fixture.Repository, fixture.PrimaryCapture, imports, importedComposition))).Outcome);
        var acceptedPath = TestPathUtils.PathUnder(fixture.Temp.Path, "accepted");
        var accepted = await CoverageFanIn.AcceptAsync(new(
            policy, fixture.Repository, fixture.PrimaryCapture, imports, importedComposition, acceptedPath));
        Assert.True(accepted.Outcome == CoverageOperationOutcome.Succeeded, JsonSerializer.Serialize(accepted));
        Assert.True(accepted.Accepted);
        Assert.True(accepted.Verified);
        Assert.True(accepted.Effects.Imported);
        Assert.False(accepted.PrimaryImported);
        Assert.Equal(CoverageObservation.CollectedExecution, accepted.Observation);
        var verified = await CoverageFanIn.VerifyAsync(new(
            policy, fixture.Repository, fixture.PrimaryCapture, imports, importedComposition, acceptedPath));
        Assert.Equal(CoverageOperationOutcome.Succeeded, verified.Outcome);
        Assert.True(verified.Verified);
        Assert.True(verified.Effects.Imported);
        Assert.False(verified.PrimaryImported);
    }

    private static async Task<string> VerifyAndImportAsync(Fixture fixture, CoverageFanInPolicy policy,
        CoverageSupplement producer, string collection, string capture)
    {
        var attachments = Directory.EnumerateFiles(collection, "coverage.cobertura.xml", SearchOption.AllDirectories)
            .Where(path => path.Contains("collector-results", StringComparison.OrdinalIgnoreCase)).ToArray();
        string[] expectedProjects = producer.Id switch
        {
            "native" => [fixture.TestProjects[0]],
            "native-all" => fixture.TestProjects,
            _ => throw new InvalidOperationException(producer.Id),
        };
        Assert.Equal(expectedProjects, producer.TestProjects);
        Assert.Equal(expectedProjects.Length, attachments.Length);
        using var inventory = JsonDocument.Parse(File.ReadAllBytes(TestPathUtils.PathUnder(capture, "collector-inventory.json")));
        Assert.Equal(1, inventory.RootElement.GetProperty("schemaVersion").GetInt32());
        var entries = inventory.RootElement.GetProperty("reports").EnumerateArray().ToArray();
        Assert.Equal(expectedProjects, entries.Select(entry => entry.GetProperty("project").GetString()).ToArray());
        using var timings = JsonDocument.Parse(File.ReadAllBytes(TestPathUtils.PathUnder(capture, "timings.json")));
        var executions = timings.RootElement.GetProperty("projects").EnumerateArray()
            .ToDictionary(entry => entry.GetProperty("project").GetString()!, StringComparer.Ordinal);
        for (var index = 0; index < entries.Length; index++)
        {
            var name = "collector-" + index.ToString("D4", System.Globalization.CultureInfo.InvariantCulture) + ".cobertura.xml";
            Assert.Equal(name, entries[index].GetProperty("file").GetString());
            var invocation = executions[expectedProjects[index]].GetProperty("invocationDirectory").GetString()!;
            var attachment = Assert.Single(Directory.EnumerateFiles(
                TestPathUtils.PathUnder(collection, invocation), "coverage.cobertura.xml", SearchOption.AllDirectories));
            Assert.Equal(File.ReadAllBytes(attachment), File.ReadAllBytes(TestPathUtils.PathUnder(capture, name)));
        }
        using var manifest = JsonDocument.Parse(File.ReadAllBytes(TestPathUtils.PathUnder(capture, "manifest.json")));
        var sourceRoot = manifest.RootElement.GetProperty("sourceRoot").GetString()!;
        var originals = entries.Select(entry => (XDocument.Load(TestPathUtils.PathUnder(capture,
            entry.GetProperty("file").GetString()!)), sourceRoot)).ToArray();
        var projection = XDocument.Load(TestPathUtils.PathUnder(capture, "coverage.cobertura.xml"));
        ForgeTrust.AppSurface.Evidence.Coverage.CoverageFanInIndependentVerifier.VerifyNativeCollection(originals, projection);
        Assert.False(File.Exists(TestPathUtils.PathUnder(capture, "collector.cobertura.xml")));
        var importedPath = TestPathUtils.PathUnder(fixture.Temp.Path, producer.Id + "-imported");
        var imported = await CoverageFanIn.CaptureAsync(new CoverageCaptureRequest(
            policy, fixture.Repository, importedPath, producer.Id, ImportDirectory: capture,
            OriginalSourceRoot: manifest.RootElement.GetProperty("sourceRoot").GetString()));
        Assert.Equal(CoverageOperationOutcome.Succeeded, imported.Outcome);
        Assert.True(imported.Effects.Imported);
        Assert.Equal(CoverageObservation.CollectedExecution, imported.Observation);
        return importedPath;
    }

    /// <summary>Read-only Git remote shared by submodule cases. Each case clones its own checkout and index.</summary>
    public sealed class DependencyTemplate() : CoverageFanInTestRepository(
        [("dependency.txt", "pinned source")], ("dependency.txt", "replacement source"));

    /// <summary>Owns the immutable two-commit consumer and a second history with a pinned gitlink.</summary>
    public sealed class ConsumerTemplate : IAsyncLifetime
    {
        private readonly TestDirectory _root = TestDirectory.Create();
        private Task<string>? _pinned;

        /// <summary>Clean consumer history. Only use as the source of a private copy.</summary>
        internal string Repository => TestPathUtils.PathUnder(_root.Path, "consumer");

        /// <summary>Local remote with the pinned commit and a different tip for replacement tests.</summary>
        internal DependencyTemplate Dependency { get; } = new();

        /// <summary>Commits the same submodule declaration once for the serial cases that need it.</summary>
        /// <remarks>Leave the submodule uninitialized. Git must clone it in each case's final location.</remarks>
        internal Task<string> PinnedRepositoryAsync() => _pinned ??= PinDependencyAsync();

        private async Task<string> PinDependencyAsync()
        {
            await Dependency.IdentityAsync();
            var pinned = Assert.IsType<string>(Dependency.BaseCommit);
            var repository = TestPathUtils.PathUnder(_root.Path, "pinned");
            TestGitCommandRunner.CopyFixtureRepository(Repository, repository);
            await EvidenceGitTestRunner.RunAsync(repository, "config", "-f", ".gitmodules", "submodule.dependency.path", "dependency");
            await EvidenceGitTestRunner.RunAsync(repository, "config", "-f", ".gitmodules", "submodule.dependency.url", Dependency.Repository);
            await EvidenceGitTestRunner.RunAsync(repository, "config", "-f", ".gitmodules", "submodule.dependency.ignore", "all");
            await EvidenceGitTestRunner.RunAsync(repository, "add", ".gitmodules");
            await EvidenceGitTestRunner.RunAsync(repository, "update-index", "--add", "--cacheinfo", $"160000,{pinned},dependency");
            await EvidenceGitTestRunner.RunIdentityFixtureAsync(repository, "commit", "-m", "pin dependency and ignore submodule changes");
            return repository;
        }

        /// <inheritdoc />
        public Task InitializeAsync() => Fixture.CreateTemplateAsync(Repository);

        /// <inheritdoc />
        public Task DisposeAsync()
        {
            Dependency.Dispose();
            return _root.DisposeAsync().AsTask();
        }
    }

    private sealed class Fixture : CoverageFanInFixture
    {
        private const string CurrentDecision = "value >= 0 ? \"non-negative\" : \"negative\"";
        private const string BaselineDecision = "value < 0 ? \"negative\" : \"non-negative\"";

        internal string Solution => TestPathUtils.PathUnder(Repository, "Consumer.slnx");
        internal string[] TestProjects =>
        [
            "Consumer.Alpha.Tests/Consumer.Alpha.Tests.csproj",
            "Consumer.Beta.Tests/Consumer.Beta.Tests.csproj",
        ];
        internal string PrimaryCapture => TestPathUtils.PathUnder(Temp.Path, "primary-capture");
        internal string PrimaryCollection => TestPathUtils.PathUnder(Temp.Path, "primary-collection");
        internal string NativeCapture => TestPathUtils.PathUnder(Temp.Path, "native-capture");
        internal string NativeCollection => TestPathUtils.PathUnder(Temp.Path, "native-collection");
        internal string Composition => TestPathUtils.PathUnder(Temp.Path, "composition");

        /// <summary>Creates a private two-commit repository with optional SDK restore.</summary>
        /// <param name="template">The clean checkout, including Git objects and the index.</param>
        /// <param name="restore">Disable for pre-collection refusals or when the case performs its own restore.</param>
        /// <summary>Copies an unrestored history and optionally initializes its dependency before restore.</summary>
        /// <param name="template">Immutable consumer histories shared by this class.</param>
        /// <param name="restore">Restore the solution in place only for cases that execute it.</param>
        /// <param name="submoduleSetting">Private submodule state to exercise, or null for the plain history.</param>
        internal static Task<Fixture> CreateAsync(ConsumerTemplate template, bool restore = true, string? submoduleSetting = null) =>
            PrepareAsync(new Fixture(), async fixture =>
            {
                var repository = submoduleSetting is null ? template.Repository : await template.PinnedRepositoryAsync();
                TestGitCommandRunner.CopyFixtureRepository(repository, fixture.Repository);
                if (submoduleSetting is not null)
                    await fixture.PrepareSubmoduleAsync(template.Dependency, submoduleSetting);
                if (restore)
                    await Command(fixture.Repository, "dotnet", "restore", "Consumer.slnx", "--ignore-failed-sources");
                Assert.Equal(string.Empty, await Command(fixture.Repository, "git", "status", "--porcelain", "--untracked-files=all"));
            });

        /// <summary>Commits the baseline and measurable change once, without any absolute SDK restore paths.</summary>
        internal static async Task CreateTemplateAsync(string repository)
        {
            var consumer = FindRepositoryRoot();
            var source = TestPathUtils.PathUnder(consumer, "tools", "ForgeTrust.AppSurface.Evidence.Validation", "fixtures", "consumer");
            CopyDirectory(source, repository);
            Assert.False(File.Exists(TestPathUtils.PathUnder(repository, "global.json")));
            await File.WriteAllTextAsync(TestPathUtils.PathUnder(repository, ".gitignore"),
                "**/bin/\n**/obj/\n**/TestResults/\n");

            await Command(repository, "git", "init");
            var testSource = TestPathUtils.PathUnder(repository, "Consumer.Alpha.Tests", "AlphaDecisionTests.cs");
            var testText = await File.ReadAllTextAsync(testSource);
            await File.WriteAllTextAsync(testSource, testText.Replace("=> Assert.Equal(",
                "{ System.Console.WriteLine(\"private-test-output-sentinel\"); Assert.Equal(", StringComparison.Ordinal)
                .Replace("AlphaDecision.Describe(2));", "AlphaDecision.Describe(2)); }", StringComparison.Ordinal)
                .Replace("AlphaDecision.Describe(-2));", "AlphaDecision.Describe(-2)); }", StringComparison.Ordinal));
            var sourceFile = TestPathUtils.PathUnder(repository, "Consumer.Alpha", "AlphaDecision.cs");
            var current = await File.ReadAllTextAsync(sourceFile);
            Assert.Contains(CurrentDecision, current, StringComparison.Ordinal);
            await File.WriteAllTextAsync(sourceFile, current.Replace(CurrentDecision, BaselineDecision, StringComparison.Ordinal));
            await Command(repository, "git", "add", ".");
            await EvidenceGitTestRunner.RunIdentityFixtureAsync(repository, "commit", "-m", "coverage fixture base");
            await File.WriteAllTextAsync(sourceFile, current);
            await EvidenceGitTestRunner.RunIdentityFixtureAsync(repository, "commit", "-am", "coverage fixture current source");
            Assert.Equal(string.Empty, await Command(repository, "git", "status", "--porcelain"));
        }

        internal async Task<CoverageFanInPolicy> PolicyAsync(bool useAllNative = false)
        {
            var identity = await CoverageFanInFixtureSource.ReadAsync(Repository);
            return new(
                identity,
                new CoverageRunIdentity("local", "issue-897-native-workflow", "fixture-run", 1),
                TestProjects,
                [useAllNative ? AllNative("native") : new CoverageSupplement("native", CurrentPlatform,
                    "FullyQualifiedName~Consumer.Alpha.Tests.AlphaDecisionTests", [TestProjects[0]])],
                new CoverageGatePolicy(CoverageGateMode.AggregateOnly));
        }

        /// <summary>Declares a separate native producer covering both consumer projects.</summary>
        internal CoverageSupplement AllNative(string id) =>
            new(id, CurrentPlatform, "FullyQualifiedName~Consumer.", TestProjects);

        internal async Task HideTrackedEditAsync(string flag)
        {
            const string source = "Consumer.Alpha/AlphaDecision.cs";
            await Command(Repository, "git", "update-index", flag, "--", source);
            await File.AppendAllTextAsync(TestPathUtils.PathUnder(Repository, source), "\n// hidden edit\n");
            Assert.Equal(string.Empty, await Command(Repository, "git", "status", "--porcelain", "--untracked-files=all"));
        }

        internal async Task IgnoreTestProjectAsync(string project)
        {
            await File.AppendAllTextAsync(TestPathUtils.PathUnder(Repository, ".gitignore"), $"/{project}\n");
            await Command(Repository, "git", "rm", "--cached", "--", project);
            await Command(Repository, "git", "add", ".gitignore");
            await CommitAsync("leave local project outside pinned tree");
            Assert.Equal(project, await Command(Repository, "git", "check-ignore", "--", project));
            Assert.Equal(string.Empty, await Command(Repository, "git", "status", "--porcelain", "--untracked-files=all"));
        }

        internal async Task AddIgnoredFailingTestAsync(string path)
        {
            var localTest = TestPathUtils.PathUnder(Repository, path);
            Directory.CreateDirectory(Path.GetDirectoryName(localTest)!);
            await File.WriteAllTextAsync(localTest, """
                using Xunit;
                namespace Consumer.Alpha.Tests;
                public class AlphaDecisionTestsIgnored {
                    [Fact] public void MustNotRun() => Assert.Fail("ignored input was compiled");
                }
                """);
            await File.AppendAllTextAsync(TestPathUtils.PathUnder(Repository, ".gitignore"), $"/{path}\n");
            await Command(Repository, "git", "add", ".gitignore");
            await CommitAsync("ignore an SDK default compile item");
            await Command(Repository, "git", "check-ignore", "--quiet", "--", path);
            Assert.Equal(string.Empty, await Command(Repository, "git", "status", "--porcelain", "--untracked-files=all"));
        }

        internal async Task<string> AddBuildOutputAliasAsync(bool leadingSpace)
        {
            var project = leadingSpace ? "Root.Tests.csproj" : "Consumer.Alpha.Tests/nested/Marker.csproj";
            var projectPath = TestPathUtils.PathUnder(Repository, project);
            Directory.CreateDirectory(Path.GetDirectoryName(projectPath)!);
            await File.WriteAllTextAsync(projectPath, """<Project Sdk="Microsoft.NET.Sdk" />""");
            await Command(Repository, "git", "add", "--", project);
            var path = leadingSpace ? " bin/IgnoredTests.cs" : "Consumer.Alpha.Tests/nested/bin/IgnoredTests.cs";
            await AddIgnoredFailingTestAsync(path);
            return path;
        }

        internal async Task PinFirstTestProjectAsSubmoduleAsync()
        {
            const string projectDirectory = "Consumer.Alpha.Tests";
            var source = TestPathUtils.PathUnder(Repository, projectDirectory);
            var remote = TestPathUtils.PathUnder(Temp.Path, "test-project-submodule");
            CopyDirectory(source, remote);
            await File.WriteAllTextAsync(TestPathUtils.PathUnder(remote, ".gitignore"), "bin/\nobj/\nTestResults/\n");
            await Command(remote, "git", "init");
            await Command(remote, "git", "add", ".");
            await EvidenceGitTestRunner.RunIdentityFixtureAsync(remote, "commit", "-m", "track first coverage test project");
            await Command(Repository, "git", "rm", "-r", "--", projectDirectory);
            Assert.False(Directory.Exists(source));
            await Command(Repository, "git", "-c", "protocol.file.allow=always", "submodule", "add", "--", remote, projectDirectory);
            await CommitAsync("pin first coverage test project");
            await Command(Repository, "dotnet", "restore", TestProjects[0], "--ignore-failed-sources");
            Assert.Equal(string.Empty, await Command(Repository, "git", "status", "--porcelain", "--untracked-files=all"));
        }

        private async Task PrepareSubmoduleAsync(DependencyTemplate dependency, string setting)
        {
            var different = (await dependency.IdentityAsync()).Commit;
            var pinned = dependency.BaseCommit;
            Assert.NotNull(pinned);
            await Command(Repository, "git", "-c", "protocol.file.allow=always", "submodule", "update", "--init", "--checkout", "--", "dependency");
            var submodule = TestPathUtils.PathUnder(Repository, "dependency");
            Assert.Equal(pinned, await Command(submodule, "git", "rev-parse", "HEAD"));
            if (setting is "hidden-edit-in-inactive-submodule" or "clean-inactive-submodule")
                await Command(Repository, "git", "config", "submodule.dependency.active", "false");
            if (setting is "hidden-edit-in-submodule" or "hidden-edit-in-inactive-submodule")
            {
                await Command(submodule, "git", "update-index", "--assume-unchanged", "--", "dependency.txt");
                await File.WriteAllTextAsync(TestPathUtils.PathUnder(submodule, "dependency.txt"), "changed source");
                Assert.Equal(string.Empty, await Command(Repository, "git", "status", "--porcelain", "--ignore-submodules=none"));
            }
            else if (setting == "replaced-submodule-tree")
            {
                await Command(submodule, "git", "replace", pinned, different);
                await Command(submodule, "git", "read-tree", "--reset", "-u", "HEAD");
                Assert.Equal(pinned, await Command(submodule, "git", "rev-parse", "HEAD"));
                Assert.Equal(string.Empty, await Command(submodule, "git", "status", "--porcelain"));
                Assert.NotEmpty(await Command(submodule, "git", "--no-replace-objects", "status", "--porcelain"));
            }
            else if (setting == "ignored-submodule")
            {
                await Command(submodule, "git", "checkout", "--detach", different);
                Assert.Contains("dependency", await Command(Repository, "git", "status", "--porcelain", "--ignore-submodules=none"),
                    StringComparison.Ordinal);
            }
            // The caller checks the final superproject status after any restore.
        }

        internal async Task AddFailingNativeTestAsync()
        {
            await File.WriteAllTextAsync(TestPathUtils.PathUnder(Repository, "Consumer.Alpha.Tests", "RequiredFailureTests.cs"),
                "namespace Consumer.Alpha.Tests; public sealed class RequiredFailureTests { [Xunit.Fact] public void RequiredExecutionFails() => Xunit.Assert.Equal(1, 2); }");
            await Command(Repository, "git", "add", "--", "Consumer.Alpha.Tests/RequiredFailureTests.cs");
            await CommitAsync("add required failing producer test");
        }

        private static string FindRepositoryRoot()
        {
            foreach (var start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
            {
                for (var directory = new DirectoryInfo(start); directory is not null; directory = directory.Parent)
                {
                    if (File.Exists(Path.Join(directory.FullName, "tools", "ForgeTrust.AppSurface.Evidence.Validation",
                            "fixtures", "consumer", "Consumer.slnx")))
                        return directory.FullName;
                }
            }
            throw new DirectoryNotFoundException("Could not locate the repository-owned consumer fixture.");
        }

        private static void CopyDirectory(string source, string destination)
        {
            Directory.CreateDirectory(destination);
            foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(source, directory);
                if (relative.Split(Path.DirectorySeparatorChar).Any(name => name is "bin" or "obj" or ".git"))
                    continue;
                Directory.CreateDirectory(TestPathUtils.PathUnder(destination, relative));
            }
            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(source, file);
                if (relative.Split(Path.DirectorySeparatorChar).Any(name => name is "bin" or "obj" or ".git"))
                    continue;
                var target = TestPathUtils.PathUnder(destination, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target);
            }
        }

        private static async Task<string> Command(string directory, string executable, params string[] arguments)
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo(executable)
                {
                    WorkingDirectory = directory,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                },
            };
            foreach (var argument in arguments)
                process.StartInfo.ArgumentList.Add(argument);
            // A reusable build server can outlive its launcher while retaining redirected
            // pipe handles. Keep fixture setup self-contained and bound the complete drain,
            // including the period after the immediate process has exited.
            process.StartInfo.Environment["DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER"] = "1";
            process.StartInfo.Environment["MSBUILDDISABLENODEREUSE"] = "1";
            process.StartInfo.Environment["UseSharedCompilation"] = "false";
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            process.Start();
            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            string output;
            string error;
            try
            {
                await process.WaitForExitAsync(timeout.Token);
                output = await stdout;
                error = await stderr;
            }
            catch (OperationCanceledException)
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                throw new TimeoutException($"{executable} exceeded the fixture setup deadline.");
            }
            Assert.True(process.ExitCode == 0, $"{executable} {string.Join(' ', arguments)} failed: {error}\n{output}");
            return output.Trim();
        }
    }
}
