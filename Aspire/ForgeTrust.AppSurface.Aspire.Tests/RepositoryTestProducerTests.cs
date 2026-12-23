using System.Collections.Concurrent;
using System.Xml.Linq;
using CliFx.Infrastructure;
using ForgeTrust.AppSurface.Evidence.Aspire;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Planner;
using ForgeTrust.AppSurface.Evidence.Validation;
using ForgeTrust.AppSurface.Evidence.Validation.Commands;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Aspire.Tests;

[Collection("Native evidence program")]
public sealed class RepositoryTestProducerTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("native-lifecycle-").FullName;
    private readonly ConcurrentQueue<EvidenceCommandRequest> _requests = new();

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData(RepositoryTestProducer.ConfigId, "ForgeTrust.AppSurface.Config.Testing.Tests.csproj", "")]
    [InlineData(RepositoryTestProducer.KeycloakId, "ForgeTrust.AppSurface.Auth.Aspire.Keycloak.Tests.csproj", "")]
    [InlineData(RepositoryTestProducer.TransportId, "ForgeTrust.AppSurface.PackageIndex.Tests.csproj", "FullyQualifiedName~DurableTemplateWorkflowTransportTests")]
    public async Task FocusedChecks_VerifyTheNamedProjectAndItsFilter(string id, string project, string filter)
    {
        var output = TestPathUtils.PathUnder(_root, "fresh");
        async Task<EvidenceCommandResult> RunCommand(EvidenceCommandRequest request, CancellationToken token)
        {
            _requests.Enqueue(request);
            if (request.Arguments[0] == "test")
            {
                var path = request.Arguments.Single(a => a.StartsWith("--logger:", StringComparison.Ordinal)).Split('=', 2)[1];
                await File.WriteAllTextAsync(path,
                    """<testsuite tests="1" skipped="0" failures="0" errors="0"><testcase name="test"/></testsuite>""", token);
            }
            return new EvidenceCommandResult(0, "", "", 10);
        }
        var invocation = new EvidenceValidationInvocation(CancellationToken.None);
        using var console = new FakeInMemoryConsole();
        var command = new ValidateTestsCommand(invocation) { Suite = id, Output = output, RunCommand = RunCommand };
        await command.ExecuteAsync(console);
        Assert.Equal(0, invocation.ExitCode);
        Assert.Contains("Verified " + id, console.ReadOutputString());
        Assert.Equal(["restore", "build", "test"], _requests.Select(request => request.Arguments[0]));
        Assert.All(_requests, request => Assert.Equal(project, Path.GetFileName(request.Arguments[1])));
        var test = _requests.Last().Arguments;
        if (filter.Length == 0) Assert.DoesNotContain("--filter", test);
        else Assert.Contains(filter, test);
        var plan = EvidenceCanonicalJson.Deserialize<EvidencePlan>(
            await File.ReadAllBytesAsync(TestPathUtils.PathUnder(output, "evidence-plan.json")));
        Assert.Equal(id, plan.RequestedProfileId);
        Assert.All(_requests, request => Assert.DoesNotContain("APPSURFACE_TAMPER_TEST_PACKAGE", request.Environment.Keys));
        var manifest = EvidenceCanonicalJson.Deserialize<EvidenceManifest>(
            await File.ReadAllBytesAsync(TestPathUtils.PathUnder(output, "evidence-manifest.json")));
        Assert.True(EvidenceManifestBuilder.Verify(plan, manifest));
    }

    [Theory]
    [InlineData("unknown.csproj")]
    [InlineData(RepositoryTestProducer.AllId)]
    [InlineData(RepositoryTestProducer.RemainingId)]
    public async Task FocusedChecks_RejectNonStandaloneSelectionsBeforeStartingTheHost(string selection)
    {
        var output = TestPathUtils.PathUnder(_root, "invalid");
        await Assert.ThrowsAsync<ValidationUsageException>(() =>
            RepositoryEvidenceWorkflow.RunStandaloneAsync(new(selection, output),
                (_, _) => throw new InvalidOperationException(), CancellationToken.None));
        Assert.False(Directory.Exists(output));
    }

    [Fact]
    public async Task StandaloneFailure_RetainsTheManifestBeforeVerificationRejectsIt()
    {
        var output = TestPathUtils.PathUnder(_root, "failed");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RepositoryEvidenceWorkflow.RunStandaloneAsync(new(RepositoryTestProducer.ConfigId, output),
                (_, _) => Task.FromResult(new EvidenceCommandResult(1, "", "", 10)), CancellationToken.None));

        var manifest = EvidenceCanonicalJson.Deserialize<EvidenceManifest>(await File.ReadAllBytesAsync(
            TestPathUtils.PathUnder(output, RepositoryEvidenceOutputLayout.ManifestFileName)));
        Assert.Equal(EvidenceProducerOutcome.Failed, Assert.Single(manifest.ProducerResults).Outcome);
        Assert.True(manifest.Metrics.CleanupCompleted);
    }

    [Fact]
    public void RemainingSelection_SubtractsNativeCasesIncludingPartialSelectorOverlap()
    {
        var all = RepositoryTestProducer.Suites(RepositoryTestProducer.AllId);
        Assert.Equal(2, all.Length);
        var remaining = Assert.Single(RepositoryTestProducer.Suites(RepositoryTestProducer.RemainingId));
        Assert.Equal(all[0].Project, remaining.Project);
        Assert.Contains("FullyQualifiedName~EvidenceCommand", remaining.Filter);
        Assert.Contains("FullyQualifiedName~NativeConsumerTamperTests", remaining.Filter);
        Assert.Contains("&FullyQualifiedName!~ForgeTrust.AppSurface.Aspire.Tests.EvidenceCommandRunnerTests", remaining.Filter);
        Assert.DoesNotContain("FullyQualifiedName~EvidenceReusePackageProofTests", all[1].Filter);
        var native = NativeCoverageTestInventory.ReadFilter().Split('|');
        Assert.All(native, term => Assert.Contains("&" + term.Replace("~", "!~", StringComparison.Ordinal), remaining.Filter));
        Assert.All(all[1].Filter.Split('|'), term =>
            Assert.Contains(native, candidate => term.Contains(candidate.Split('~')[1], StringComparison.OrdinalIgnoreCase)));
        Assert.Throws<ArgumentException>(() => RepositoryTestProducer.Suites("unknown"));
        Assert.Throws<ArgumentException>(() => NativeCoverageTestInventory.ReadFilter("unknown"));
    }

    [Theory]
    [InlineData("native")]
    [InlineData("other\tFullyQualifiedName~Test")]
    [InlineData("native\tName~Test")]
    [InlineData("native\tFullyQualifiedName~")]
    [InlineData("native\tFullyQualifiedName~Test|Other")]
    public void Selectors_RejectMalformedRowsEvenOutsideTheSelectedLane(string row)
    {
        using var reader = new StringReader("lifecycle-aspire\tFullyQualifiedName~Valid\n" + row);
        Assert.Throws<InvalidDataException>(() => NativeCoverageTestInventory.ReadSelectors(reader, "lifecycle-aspire"));
    }

    [Fact]
    public void Selectors_PreserveSharedCliOrderAndRejectAnEmptyAspireSelection()
    {
        const string rows = "native\tFullyQualifiedName~Tests.My_Test1\nshared-cli\tFullyQualifiedName~Shared";
        using var native = new StringReader(rows);
        Assert.Equal(["Tests.My_Test1", "Shared"], NativeCoverageTestInventory.ReadSelectors(native, "native"));
        using var aspire = new StringReader(rows);
        Assert.Throws<InvalidDataException>(() => NativeCoverageTestInventory.ReadSelectors(aspire, "lifecycle-aspire"));
    }

    [Theory]
    [InlineData("coverage", "all")]
    [InlineData("all", "remaining")]
    [InlineData("native", "skip")]
    public void NativeLifecycle_RejectsUnsupportedModesAndOtherLanes(string scope, string mode)
    {
        var request = new RepositoryEvidenceRequest(RepositoryEvidenceOperation.Plan, "policy", "paths")
        {
            Scope = scope,
            Lifecycle = mode,
        };
        Assert.Throws<ValidationUsageException>(request.Validate);
    }

    [Fact]
    public async Task Plan_UsesTheSelectedNativeJourneysAndBindsTheMode()
    {
        var policy = TestPathUtils.PathUnder(TestPathUtils.FindRepoRoot(AppContext.BaseDirectory), ".github", "evidence.policy.json");
        var paths = TestPathUtils.PathUnder(_root, "paths.json");
        async Task<EvidencePlan> PlanAsync(string mode, string path)
        {
            await File.WriteAllBytesAsync(paths, EvidenceCanonicalJson.Serialize(new[] { new NormalizedDiffPath(path) }));
            var output = TestPathUtils.PathUnder(_root, Guid.NewGuid().ToString("N"));
            var request = new RepositoryEvidenceRequest(RepositoryEvidenceOperation.Plan, policy, paths)
            { Scope = "native", Output = output, Lifecycle = mode };
            await RepositoryEvidenceWorkflow.RunAsync(request, CancellationToken.None);
            return EvidenceCanonicalJson.Deserialize<EvidencePlan>(
                await File.ReadAllBytesAsync(TestPathUtils.PathUnder(output, "evidence-plan.json")));
        }

        const string storage = "tools/ForgeTrust.AppSurface.Evidence.Validation/PackedStorageProducer.cs";
        var all = await PlanAsync("all", storage);
        Assert.Equal(["packed-storage", RepositoryTestProducer.AllId], all.Profile.Producers.Select(p => p.Id));
        var matching = OperatingSystem.IsLinux() ? "solution" : "remaining";
        var paired = await PlanAsync(matching, storage);
        Assert.NotEqual(all.PlanDigest, paired.PlanDigest);
        if (OperatingSystem.IsLinux()) Assert.Equal("packed-storage", Assert.Single(paired.Profile.Producers).Id);
        else Assert.Contains(paired.Profile.Producers, p => p.Id == RepositoryTestProducer.RemainingId);
        await Assert.ThrowsAsync<ValidationUsageException>(() => PlanAsync(OperatingSystem.IsLinux() ? "remaining" : "solution", storage));
        await Assert.ThrowsAsync<ValidationUsageException>(() => PlanAsync("remaining", ".config/dotnet-tools.json"));
        Assert.Empty((await PlanAsync("all", "docs/README.md")).Profile.Producers);
        Assert.Equal(3, (await PlanAsync("all", ".github/evidence.policy.json")).Profile.Producers.Count);
    }

    [Theory]
    [InlineData(RepositoryTestProducer.AllId, 2)]
    [InlineData(RepositoryTestProducer.RemainingId, 1)]
    public async Task Host_PrebuildsThenJoinsEverySelectedSuiteAndVerifiesTheReceipt(string id, int count)
    {
        var (plan, manifest, artifacts) = await RunAsync(id, null);
        Assert.Equal(EvidenceExecutionVerdict.Passed, manifest.ExecutionVerdict);
        Assert.Equal(Enumerable.Repeat(new[] { "restore", "build" }, count).SelectMany(pair => pair)
            .Concat(Enumerable.Repeat("test", count)), _requests.Select(request => request.Arguments[0]));
        var producer = Assert.Single(plan.Profile.Producers);
        Assert.Equal(2400, producer.TimeoutSeconds);
        Assert.All(_requests, request =>
        {
            Assert.Equal("candidate.nupkg", request.Environment["APPSURFACE_TAMPER_TEST_PACKAGE"]);
            Assert.Equal(TimeSpan.FromSeconds(producer.TimeoutSeconds), request.Timeout);
        });
        foreach (var suite in RepositoryTestProducer.Suites(id))
        {
            var commands = _requests.Where(request => request.Arguments[1] == suite.Project).ToArray();
            Assert.Contains("--locked-mode", commands[0].Arguments);
            Assert.Contains("--no-restore", commands[1].Arguments);
            Assert.Contains("--no-build", commands[2].Arguments);
            Assert.Contains(suite.Filter, commands[2].Arguments);
        }

        await RepositoryEvidenceWorkflow.VerifyAsync(plan, manifest, artifacts, CancellationToken.None);
        var receipt = TestPathUtils.PathUnder(artifacts, id, "proof", "result.json");
        Assert.Contains("ReportSha256", await File.ReadAllTextAsync(receipt));
        await File.AppendAllTextAsync(receipt, "x");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RepositoryEvidenceWorkflow.VerifyAsync(plan, manifest, artifacts, CancellationToken.None));
    }

    [Theory]
    [InlineData("EvidenceProducerIdentityTests", "BuildAsync_ShouldReadRepositoryPathsContainingEmbeddedNewlines", true)]
    [InlineData("CoverageFanInSolutionCoverageProducerTests", "CollectAsync_RejectsLinkedCanonicalRawReport", true)]
    [InlineData("CoverageFanInSolutionCoverageProducerTests", "CollectAsync_RejectsCanonicalReportThroughLinkedProjectDirectory", true)]
    [InlineData("EvidenceProducerIdentityTests", "GitFixtureCleanup_RetriesAWindowsSharingViolation", false)]
    [InlineData("EvidenceReceiptSettlementProcessTests", "WaitForJsonAsync_WaitsForExclusiveWindowsHandleToRelease", false)]
    public void PlatformSkips_RequireTheExactTestAndOppositePlatform(string type, string name, bool skipOnWindows)
    {
        var className = "ForgeTrust.AppSurface.Cli.Tests." + type;
        Assert.True(RepositoryTestProducer.IsExpectedPlatformSkip(className, name, skipOnWindows));
        Assert.False(RepositoryTestProducer.IsExpectedPlatformSkip(className, name, !skipOnWindows));
        Assert.False(RepositoryTestProducer.IsExpectedPlatformSkip(className + "Other", name, skipOnWindows));
        Assert.False(RepositoryTestProducer.IsExpectedPlatformSkip(className, name + "Other", skipOnWindows));
    }

    [Theory]
    [InlineData("windows", false)]
    [InlineData("unix", true)]
    public async Task Lifecycle_AcceptsOnlyTheKnownSkipsForTheCurrentPlatform(string facts, bool skipOnWindows)
    {
        var (_, manifest, _) = await RunAsync(RepositoryTestProducer.AllId, facts);
        Assert.Equal(OperatingSystem.IsWindows() == skipOnWindows, manifest.ExecutionVerdict == EvidenceExecutionVerdict.Passed);
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("restore")]
    [InlineData("build")]
    [InlineData("Aspire")]
    [InlineData("Cli")]
    [InlineData("empty")]
    [InlineData("missing")]
    [InlineData("failure")]
    [InlineData("error")]
    [InlineData("skip")]
    [InlineData("wrong-skip-project")]
    [InlineData("unexpected-skip")]
    [InlineData("wrong-skip-class")]
    [InlineData("bad-count")]
    public async Task Host_DoesNotAcceptFailedOrIncompleteRuns(string fault)
    {
        var (_, manifest, _) = await RunAsync(RepositoryTestProducer.AllId, fault);
        Assert.NotEqual(EvidenceExecutionVerdict.Passed, manifest.ExecutionVerdict);
        var result = Assert.Single(manifest.ProducerResults);
        Assert.Empty(result.SatisfiedAssertionIds);
        if (fault == "cancel") Assert.Equal(EvidenceProducerOutcome.Cancelled, result.Outcome);
        Assert.Equal(fault is "cancel" or "restore" or "build" ? 0 : 2, _requests.Count(r => r.Arguments[0] == "test"));
        Assert.Empty(result.Artifacts ?? []);
    }

    private async Task<(EvidencePlan Plan, EvidenceManifest Manifest, string Artifacts)> RunAsync(string id, string? fault)
    {
        var profile = RepositoryTestProducer.AddTo(new("native", EvidenceProfileScope.Targeted, [], [], []), id);
        var policy = new EvidencePolicy("test", "1", profile.Id, [profile], [new("all", "**", profile.Id)]);
        var plan = new EvidencePlanner().Resolve(policy, [new NormalizedDiffPath("test.cs")]);
        var artifacts = TestPathUtils.PathUnder(_root, "artifacts");
        var settings = new ValidationSettings(_root, "candidate.nupkg", "1.0.0", new string('a', 40), "dotnet", _root, _root);
        using var cancellation = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<EvidenceCommandResult> RunCommand(EvidenceCommandRequest request, CancellationToken token)
        {
            _requests.Enqueue(request);
            if (fault == "cancel")
            {
                cancellation.Cancel();
                token.ThrowIfCancellationRequested();
            }
            var args = request.Arguments;
            if (args[0] != "test") return new(fault == args[0] ? 1 : 0, "", "", 1);
            if (_requests.Count(r => r.Arguments[0] == "test") == RepositoryTestProducer.Suites(id).Length)
                started.TrySetResult();
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            var project = args[1].Split('/')[0];
            if (fault == project) return new(1, "", "", 1);
            if (fault != "missing")
            {
                var path = args.Single(a => a.StartsWith("--logger:", StringComparison.Ordinal)).Split('=', 2)[1];
                var suite = new XElement("testsuite",
                    new XAttribute("tests", fault switch { "empty" => 0, "bad-count" => 3, _ => 1 }),
                    new XAttribute("skipped", fault == "skip" ? 1 : 0), new XAttribute("failures", fault == "failure" ? 1 : 0),
                    new XAttribute("errors", fault == "error" ? 1 : 0));
                if (fault != "empty")
                    suite.Add(new XElement("testcase", new XAttribute("name", "test"),
                        fault switch { "skip" => new XElement("skipped"), "error" or "failure" => new XElement(fault), _ => null }));
                if (project == "Cli" && fault is "windows" or "unexpected-skip" or "wrong-skip-class")
                {
                    suite.SetAttributeValue("tests", 3);
                    suite.SetAttributeValue("skipped", 2);
                    suite.Add(Skip(fault == "wrong-skip-class" ? "AnotherClass" : "EvidenceProducerIdentityTests",
                            "GitFixtureCleanup_RetriesAWindowsSharingViolation"),
                        Skip("EvidenceReceiptSettlementProcessTests", fault == "unexpected-skip" ?
                            "UnexpectedSkip" : "WaitForJsonAsync_WaitsForExclusiveWindowsHandleToRelease"));
                }
                if (project == "Cli" && fault == "unix")
                {
                    suite.SetAttributeValue("tests", 4);
                    suite.SetAttributeValue("skipped", 3);
                    suite.Add(Skip("EvidenceProducerIdentityTests", "BuildAsync_ShouldReadRepositoryPathsContainingEmbeddedNewlines"),
                        Skip("CoverageFanInSolutionCoverageProducerTests", "CollectAsync_RejectsLinkedCanonicalRawReport"),
                        Skip("CoverageFanInSolutionCoverageProducerTests", "CollectAsync_RejectsCanonicalReportThroughLinkedProjectDirectory"));
                }
                if (project == "Aspire" && fault == "wrong-skip-project")
                {
                    suite.SetAttributeValue("tests", 2);
                    suite.SetAttributeValue("skipped", 1);
                    suite.Add(Skip("EvidenceProducerIdentityTests", OperatingSystem.IsWindows()
                        ? "BuildAsync_ShouldReadRepositoryPathsContainingEmbeddedNewlines"
                        : "GitFixtureCleanup_RetriesAWindowsSharingViolation"));
                }
                await File.WriteAllTextAsync(path, suite.ToString(), token);

                static XElement Skip(string type, string name) => new("testcase",
                    new XAttribute("classname", "ForgeTrust.AppSurface.Cli.Tests." + type),
                    new XAttribute("name", name), new XElement("skipped"));
            }
            return new(0, "", "", 1);
        }

        await using var host = RepositoryEvidenceWorkflow.CreateHost(plan, artifacts,
            new RepositoryCheckSettings(_root, "dotnet", _root), settings, RunCommand);
        return (plan, await host.RunAsync(cancellationToken: cancellation.Token), artifacts);
    }
}
