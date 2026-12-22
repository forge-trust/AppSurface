using System.Text.Json;
using CliFx;
using CliFx.Infrastructure;
using ForgeTrust.AppSurface.Evidence.Cli;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Planner;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Cli.Tests;

public sealed class EvidenceRunTestProducerTests
{
    private const string ProducerId = "tooling-tests";
    private const string ProjectPath = "tests/A/A.csproj";
    private const string HiddenTestName = "Zeta.Hidden.CaseName";
    private const int PlanSizeMarginBytes = 4096;

    [Theory]
    [InlineData(null, false, "Release")]
    [InlineData("Release", true, "Release")]
    [InlineData("Debug", true, "Debug")]
    public async Task Run_ShouldApplyTheSelectedTestBuildOptions(string? configuration, bool lockedMode, string expectedConfiguration)
    {
        using var fixture = Fixture.Create();
        fixture.Source.Inventory = ["A.One"];
        fixture.Source.Results = [new("A.One", TestCaseOutcome.Passed)];

        await fixture.RunAsync(configuration, lockedMode);

        var options = Assert.IsType<TestEvidenceProducerOptions>(fixture.TestProducerOptions);
        Assert.Equal(expectedConfiguration, options.Configuration);
        Assert.Equal(lockedMode, options.LockedMode);
    }

    [Theory]
    [InlineData("test", "Profile=Other", false, "--configuration must be Release or Debug.")]
    [InlineData("coverage", null, true, "require a selected built-in test producer")]
    [InlineData("coverage", "Release", false, "require a selected built-in test producer")]
    public async Task Run_ShouldRejectInvalidTestBuildOptionsBeforeWritingEvidence(string kind, string? configuration, bool lockedMode, string expectedError)
    {
        using var fixture = Fixture.Create(kind: kind);

        var exception = await Assert.ThrowsAsync<CommandException>(() => fixture.RunAsync(configuration, lockedMode));

        Assert.Contains(expectedError, exception.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(fixture.Output));
        Assert.Empty(fixture.Source.Calls);
    }

    [Fact]
    public async Task Run_ShouldCloseTheAssertionPrintTheCountsTableAndVerify()
    {
        using var fixture = Fixture.Create();
        fixture.Source.Inventory = ["A.One", HiddenTestName];
        fixture.Source.Results = [new("A.One", TestCaseOutcome.Passed), new(HiddenTestName, TestCaseOutcome.Passed)];
        var stepSummary = Path.Join(fixture.Root, "step-summary.md");
        fixture.StepSummaryPath = stepSummary;
        await fixture.RunAsync();

        var output = fixture.Console.ReadOutputString();
        Assert.Contains(TestEvidenceRunSupport.PreviewLine, output, StringComparison.Ordinal);
        Assert.Contains("Evidence result: TargetedComplete", output, StringComparison.Ordinal);
        Assert.Contains("| Project | Discovered | Executed | Passed | Failed | Skipped | Reason |", output, StringComparison.Ordinal);
        Assert.Contains("| tests/A/A.csproj | 2 | 2 | 2 | 0 | 0 | Complete |", output, StringComparison.Ordinal);
        Assert.Contains("No coverage claim was made.", output, StringComparison.Ordinal);
        Assert.Contains("declares no minimumTests", output, StringComparison.Ordinal);
        Assert.Contains("[1/1] running 2 tests", fixture.Console.ReadErrorString(), StringComparison.Ordinal);
        var summary = File.ReadAllText(stepSummary);
        Assert.Contains("| tests/A/A.csproj | 2 | 2 | 2 | 0 | 0 | Complete |", summary, StringComparison.Ordinal);
        Assert.Contains("No coverage claim was made.", summary, StringComparison.Ordinal);
        var verified = await fixture.VerifyAsync();
        Assert.Equal(EvidenceClaimKind.TargetedComplete, verified.ClaimKind);
        Assert.Equal(["tests-complete"], verified.ClosedObligationIds);
        fixture.AssertNoHiddenName(output + fixture.Console.ReadErrorString() + summary);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Run_ShouldWriteOnlyPlansThatVerifyWithinTheJsonLimit(bool oversizedPlan)
    {
        using var fixture = Fixture.Create();
        var margin = oversizedPlan ? PlanSizeMarginBytes : -PlanSizeMarginBytes;
        await fixture.WritePolicyNearPlanSizeLimitAsync(margin);

        if (oversizedPlan)
        {
            var exception = await Assert.ThrowsAsync<CommandException>(() => fixture.RunAsync());

            Assert.StartsWith("ASEVD217: The generated Evidence plan", exception.Message, StringComparison.Ordinal);
            Assert.False(Directory.Exists(fixture.Output));
            Assert.Empty(fixture.Source.Calls);
        }
        else
        {
            fixture.Source.Inventory = ["A.One"];
            fixture.Source.Results = [new("A.One", TestCaseOutcome.Passed)];

            await fixture.RunAsync();

            var planFile = new FileInfo(TestPathUtils.PathUnder(fixture.Output, "evidence-plan.json"));
            Assert.InRange(planFile.Length, EvidenceCanonicalJson.MaximumInputBytes - 2L * PlanSizeMarginBytes, EvidenceCanonicalJson.MaximumInputBytes);
            Assert.Equal(EvidenceClaimKind.TargetedComplete, (await fixture.VerifyAsync()).ClaimKind);
        }
    }

    [Fact]
    public async Task Run_ShouldPreservePreviousEvidenceWhenPlanIsOversized()
    {
        using var fixture = Fixture.Create();
        fixture.Source.Inventory = ["A.One"];
        fixture.Source.Results = [new("A.One", TestCaseOutcome.Passed)];
        await fixture.RunAsync();

        var priorFiles = Directory.GetFiles(fixture.Output, "*", SearchOption.AllDirectories);
        var priorBytes = priorFiles.ToDictionary(static path => path, File.ReadAllBytes);
        fixture.Source.Calls.Clear();
        await fixture.WritePolicyNearPlanSizeLimitAsync(PlanSizeMarginBytes);

        var exception = await Assert.ThrowsAsync<CommandException>(() => fixture.RunAsync());

        Assert.StartsWith("ASEVD217: The generated Evidence plan", exception.Message, StringComparison.Ordinal);
        Assert.Empty(fixture.Source.Calls);
        var retainedFiles = Directory.GetFiles(fixture.Output, "*", SearchOption.AllDirectories);
        Assert.Equal(priorFiles.Order(StringComparer.Ordinal), retainedFiles.Order(StringComparer.Ordinal));
        foreach (var path in retainedFiles)
        {
            Assert.Equal(priorBytes[path], await File.ReadAllBytesAsync(path));
        }

        Assert.Equal(EvidenceClaimKind.TargetedComplete, (await fixture.VerifyAsync()).ClaimKind);
    }

    [Fact]
    public async Task WriteManifest_ShouldRejectOutputLargerThanTheVerificationLimit()
    {
        using var directory = TestDirectory.Create();
        var output = TestPathUtils.PathUnder(directory.Path, "evidence");
        var plan = Fixture.Plan(Fixture.Policy());
        var result = new EvidenceProducerResult(
            ProducerId, EvidenceProducerOutcome.Failed, [], new string('a', EvidenceCanonicalJson.MaximumInputBytes));
        var manifest = EvidenceManifestBuilder.Build(plan, [result]);
        var workflow = new EvidenceCliWorkflow(new EvidencePlanner());

        var exception = await Assert.ThrowsAsync<EvidenceCliException>(() =>
            workflow.WriteManifestAsync(manifest, output, CancellationToken.None));

        Assert.Equal("ASEVD217", exception.Code);
        Assert.Contains("generated Evidence manifest", exception.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(output));
    }

    [Fact]
    public async Task IncompleteRun_ShouldFailWithReasonsNextActionsAndRerunHint()
    {
        using var fixture = Fixture.Create(filter: "Name=a b|Name=c\\&d");
        fixture.Source.Inventory = ["A.One", HiddenTestName];
        fixture.Source.Results = [new("A.One", TestCaseOutcome.Passed), new(HiddenTestName, TestCaseOutcome.Failed)];

        var exception = await Assert.ThrowsAsync<CommandException>(() => fixture.RunAsync());

        Assert.StartsWith("ASEVD211", exception.Message, StringComparison.Ordinal);
        Assert.Contains("test producer output is not kept", exception.Message, StringComparison.Ordinal);
        var error = fixture.Console.ReadErrorString();
        Assert.Contains("evidence run: test producer 'tooling-tests' is incomplete for tests/A/A.csproj (1 of 1 project(s) incomplete, 1 with failing tests).", error, StringComparison.Ordinal);
        Assert.Contains("- producer=tooling-tests project=tests/A/A.csproj phase=reconcile reason=TestsFailed", error, StringComparison.Ordinal);
        Assert.Contains("  next: Run the printed command and fix the failing tests.", error, StringComparison.Ordinal);
        Assert.Contains("  docs: Evidence/ForgeTrust.AppSurface.Evidence.Cli/README.md#reason-testsfailed", error, StringComparison.Ordinal);
        Assert.Contains("    Name=a b|Name=c\\&d", error, StringComparison.Ordinal);
        Assert.Contains("'Name=a b|Name=c\\&d'", error, StringComparison.Ordinal);
        Assert.Contains("| tests/A/A.csproj | 2 | 2 | 1 | 1 | 0 | TestsFailed |", fixture.Console.ReadOutputString(), StringComparison.Ordinal);
        var verified = await fixture.VerifyAsync();
        Assert.Equal(EvidenceClaimKind.None, verified.ClaimKind);
        fixture.AssertNoHiddenName(error + fixture.Console.ReadOutputString() + exception.Message);
    }

    [Fact]
    public async Task IncompleteEvaluation_ShouldRecordTheCaptureFailureInTheReceiptAndGitHubSummary()
    {
        using var fixture = Fixture.Create();
        var summaryPath = TestPathUtils.PathUnder(fixture.Root, "step-summary.md");
        fixture.StepSummaryPath = summaryPath;
        var result = new ChildProcessResult(true, 0,
            """{ "Properties": { "TargetFramework": "net10.0" } }""", HiddenTestName, OutputDrainTimedOut: true);
        var source = new DotnetCliTestRunSource(new EvaluationRunner(result), "dotnet", "Release");

        var exception = await Assert.ThrowsAsync<CommandException>(() => fixture.RunAsync(source: source));

        Assert.StartsWith("ASEVD211", exception.Message, StringComparison.Ordinal);
        var receiptPath = TestPathUtils.PathUnder(fixture.Output, "artifacts", ProducerId, TestEvidenceProducer.ReceiptRelativePath);
        using var receipt = JsonDocument.Parse(await File.ReadAllBytesAsync(receiptPath));
        Assert.Equal(1, receipt.RootElement.GetProperty("schemaVersion").GetInt32());
        var project = Assert.Single(receipt.RootElement.GetProperty("projects").EnumerateArray());
        Assert.Equal("BuildFailed", project.GetProperty("reason").GetString());
        Assert.Equal("OutputDrainTimedOut", project.GetProperty("subReason").GetString());
        var summary = await File.ReadAllTextAsync(summaryPath);
        Assert.Contains("| tests/A/A.csproj | 0 | 0 | 0 | 0 | 0 | BuildFailed/OutputDrainTimedOut |", summary, StringComparison.Ordinal);
        var error = fixture.Console.ReadErrorString();
        Assert.Contains("The post-exit output drain timed out.", error, StringComparison.Ordinal);
        fixture.AssertNoHiddenName(summary + error + fixture.Console.ReadOutputString());
    }

    [Theory]
    [InlineData("RunSettingsFilePath")]
    [InlineData("VSTestSetting")]
    [InlineData("VSTestCLIRunSettings")]
    public async Task Settings_ShouldRefuseBeforeRestoreWithoutDisclosingItsValue(string property)
    {
        using var fixture = Fixture.Create();
        var evaluation = JsonSerializer.Serialize(new
        {
            Properties = new Dictionary<string, string>
            {
                ["TargetFramework"] = "net10.0",
                [property] = HiddenTestName,
            },
        });
        var runner = new EvaluationRunner(new ChildProcessResult(true, 0, evaluation, ""));
        var source = new DotnetCliTestRunSource(runner, "dotnet", "Release");

        var exception = await Assert.ThrowsAsync<CommandException>(() => fixture.RunAsync(source: source));

        Assert.StartsWith("ASEVD211", exception.Message, StringComparison.Ordinal);
        Assert.Equal("msbuild", Assert.Single(runner.Requests).Arguments[0]);
        var receipt = TestPathUtils.PathUnder(fixture.Output, "artifacts", ProducerId, TestEvidenceProducer.ReceiptRelativePath);
        Assert.True(TestEvidenceRunSupport.TryReadReceipt(receipt, out var rows));
        Assert.Equal("RunSettingsUnsupported", Assert.Single(rows).Reason);
        Assert.Contains($"detail: {property} is set", fixture.Console.ReadErrorString(), StringComparison.Ordinal);
        Assert.Equal(EvidenceClaimKind.None, (await fixture.VerifyAsync()).ClaimKind);
        fixture.AssertNoHiddenName(exception.Message + fixture.Console.ReadErrorString() + fixture.Console.ReadOutputString() + await File.ReadAllTextAsync(receipt));
    }

    [Fact]
    public async Task UnknownKind_ShouldStayUnavailableWithTheExistingMessage()
    {
        using var fixture = Fixture.Create(kind: "browser-e2e");

        var exception = await Assert.ThrowsAsync<CommandException>(() => fixture.RunAsync());

        Assert.Contains("Inspect evidence-summary.json and the producer output", exception.Message, StringComparison.Ordinal);
        var result = Assert.Single((await fixture.VerifyAsync()).ProducerResults);
        Assert.Equal(EvidenceProducerOutcome.Unavailable, result.Outcome);
        Assert.Equal("Producer kind 'browser-e2e' requires an explicit consumer EvidenceHost registration.", result.Diagnostic);
        Assert.DoesNotContain("Preview:", fixture.Console.ReadOutputString(), StringComparison.Ordinal);
        Assert.Empty(fixture.Source.Calls);
    }

    [Fact]
    public async Task ResourceBackedProfile_ShouldBeRejectedBeforeAnythingIsWritten()
    {
        using var fixture = Fixture.Create(withResource: true);

        var exception = await Assert.ThrowsAsync<CommandException>(() => fixture.RunAsync());

        Assert.StartsWith("ASEVD214", exception.Message, StringComparison.Ordinal);
        Assert.Contains("not available through a resource-backed profile", exception.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(fixture.Output));
    }

    [Fact]
    public async Task CancelledRerun_ShouldLeaveNoEarlierManifestToVerify()
    {
        using var fixture = Fixture.Create();
        fixture.Source.Inventory = ["A.One"];
        fixture.Source.Results = [new("A.One", TestCaseOutcome.Passed)];
        await fixture.RunAsync();
        Assert.Equal(EvidenceClaimKind.TargetedComplete, (await fixture.VerifyAsync()).ClaimKind);

        fixture.Source.CancelAt = "restore";
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.RunAsync());

        var exception = await Assert.ThrowsAsync<EvidenceCliException>(() => fixture.VerifyAsync());
        Assert.Equal("ASEVD208", exception.Code);
        Assert.False(File.Exists(Path.Join(fixture.Output, "artifacts", ProducerId, "test", "test-receipt.json")));
        Assert.True(File.Exists(Path.Join(fixture.Output, "evidence-plan.json")));
    }

    [Fact]
    public async Task InternalError_ShouldPrintTheTracePathAndTheUnreadableReceiptNote()
    {
        using var fixture = Fixture.Create();
        fixture.Source.ThrowAt = "build";

        await Assert.ThrowsAsync<CommandException>(() => fixture.RunAsync());

        Assert.Contains(Path.Join(fixture.Output, "diagnostics", "test-producer-trace-tooling-tests.txt"), fixture.Console.ReadErrorString(), StringComparison.Ordinal);
        Assert.Contains("The receipt could not be read back", fixture.Console.ReadOutputString(), StringComparison.Ordinal);
        Assert.Equal(EvidenceExecutionVerdict.Invalid, (await fixture.VerifyAsync()).ExecutionVerdict);
    }

    [Fact]
    public async Task Explain_ShouldListProjectsFiltersAndMinimumsWithThePreviewLine()
    {
        using var fixture = Fixture.Create(filter: "FullyQualifiedName~A", minimumTests: 7);
        await fixture.ExplainAsync();

        var output = fixture.Console.ReadOutputString();
        Assert.Contains("Test producer 'tooling-tests' (timeout 900s):", output, StringComparison.Ordinal);
        Assert.Contains("  tests/A/A.csproj | filter: FullyQualifiedName~A | minimumTests: 7", output, StringComparison.Ordinal);
        Assert.Contains(TestEvidenceRunSupport.PreviewLine, output, StringComparison.Ordinal);
        using var summary = JsonDocument.Parse(File.ReadAllBytes(Path.Join(fixture.Output, "evidence-summary.json")));
        Assert.Equal(new[] { "kind", "profile", "scope", "matchedRules", "obligations", "testProducers", "next" },
            summary.RootElement.EnumerateObject().Select(static property => property.Name));
        var producer = summary.RootElement.GetProperty("testProducers")[0];
        Assert.Equal(ProducerId, producer.GetProperty("id").GetString());
        Assert.True(producer.GetProperty("preview").GetBoolean());
        Assert.Equal(ProjectPath, producer.GetProperty("projects")[0].GetProperty("path").GetString());
        Assert.Equal("FullyQualifiedName~A", producer.GetProperty("projects")[0].GetProperty("filter").GetString());
        Assert.Equal(7, producer.GetProperty("projects")[0].GetProperty("minimumTests").GetInt32());
        Assert.Empty(fixture.Source.Calls);
    }

    [Fact]
    public async Task Explain_ShouldShowAGroupWithTheFilterItRunsAs()
    {
        using var fixture = Fixture.Create(group: "lifecycle-cli", minimumTests: 7);
        await fixture.ExplainAsync();

        Assert.Contains(
            "  tests/A/A.csproj | group: lifecycle-cli (filter: TestGroup=lifecycle-cli) | minimumTests: 7",
            fixture.Console.ReadOutputString(),
            StringComparison.Ordinal);
        using var summary = JsonDocument.Parse(File.ReadAllBytes(TestPathUtils.PathUnder(fixture.Output, "evidence-summary.json")));
        var project = summary.RootElement.GetProperty("testProducers")[0].GetProperty("projects")[0];
        Assert.Equal("lifecycle-cli", project.GetProperty("group").GetString());
        Assert.Equal("TestGroup=lifecycle-cli", project.GetProperty("filter").GetString());
        Assert.Empty(fixture.Source.Calls);
    }

    [Fact]
    public async Task Explain_ShouldReportANullGroupForAFilteredEntry()
    {
        using var fixture = Fixture.Create(filter: "FullyQualifiedName~A");
        await fixture.ExplainAsync();

        using var summary = JsonDocument.Parse(File.ReadAllBytes(TestPathUtils.PathUnder(fixture.Output, "evidence-summary.json")));
        var project = summary.RootElement.GetProperty("testProducers")[0].GetProperty("projects")[0];
        Assert.Equal(JsonValueKind.Null, project.GetProperty("group").ValueKind);
        Assert.Equal("FullyQualifiedName~A", project.GetProperty("filter").GetString());
    }

    [Fact]
    public async Task GroupRun_ShouldCloseAsContractOnePointTwoAndVerify()
    {
        using var fixture = Fixture.Create(group: "lifecycle-cli");
        fixture.Source.Inventory = ["A.One"];
        fixture.Source.Results = [new TestCaseResult("A.One", TestCaseOutcome.Passed)];

        await fixture.RunAsync();

        var manifest = await fixture.VerifyAsync();
        Assert.Equal("1.2", manifest.ContractVersion);
        Assert.Equal(EvidenceClaimKind.TargetedComplete, manifest.ClaimKind);
        using var receipt = JsonDocument.Parse(File.ReadAllBytes(TestPathUtils.PathUnder(fixture.Output, "artifacts", ProducerId, "test", "test-receipt.json")));
        Assert.Equal("lifecycle-cli", receipt.RootElement.GetProperty("projects")[0].GetProperty("group").GetString());
    }

    [Fact]
    public async Task Verify_ShouldRejectARunMadeWithADifferentGroup()
    {
        using var fixture = Fixture.Create(group: "lifecycle-cli");
        fixture.Source.Inventory = ["A.One"];
        fixture.Source.Results = [new TestCaseResult("A.One", TestCaseOutcome.Passed)];
        await fixture.RunAsync();
        var expectedPlan = Fixture.Plan(Fixture.Policy(group: "other-group"));
        await File.WriteAllBytesAsync(TestPathUtils.PathUnder(fixture.Output, "evidence-plan.json"), EvidenceCanonicalJson.Serialize(expectedPlan));

        await Assert.ThrowsAsync<EvidenceCliException>(fixture.VerifyAsync);
    }

    [Fact]
    public void FormatPlanAndSummary_ShouldOmitTestDetailsWithoutATestProducer()
    {
        var plan = Fixture.Plan(Fixture.Policy(kind: "coverage"));

        Assert.Empty(TestEvidenceRunSupport.FormatPlan(plan));
        Assert.Empty(TestEvidenceRunSupport.DescribePlan(plan));
        Assert.DoesNotContain("Preview", EvidenceSummaryFormatter.FormatSummary(plan), StringComparison.Ordinal);
        Assert.Contains("filter: (none, every test) | minimumTests: 1", EvidenceSummaryFormatter.FormatSummary(Fixture.Plan(Fixture.Policy())), StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateSelection_ShouldRejectCaseCollidingArtifactWriters()
    {
        var slot = new EvidenceArtifactSlot("report", "r", "text/plain", false, 10);
        var profile = new EvidenceProfile(
            "p",
            EvidenceProfileScope.Targeted,
            [],
            [
                new EvidenceProducerDeclaration("Writer", "custom", "1", [], ["a@1"], [slot], 60),
                new EvidenceProducerDeclaration("writer", "custom", "1", [], ["a@1"], [slot], 60),
                new EvidenceProducerDeclaration("WRITER", "custom", "1", [], ["a@1"], [], 60),
            ],
            [new EvidenceObligation("o", "r", "why", ["Writer"], "a@1")]);
        var plan = new EvidencePlanner().Resolve(new EvidencePolicy("s", "1", "p", [profile], []), [new NormalizedDiffPath("x")]);

        var exception = Assert.Throws<EvidenceCliException>(() => TestEvidenceRunSupport.ValidateSelection(plan));

        Assert.Equal("ASEVD215", exception.Code);
        Assert.Contains("'Writer' and 'writer'", exception.Message, StringComparison.Ordinal);
        var distinct = plan with { Profile = profile with { Producers = [profile.Producers[0], profile.Producers[2]] } };
        TestEvidenceRunSupport.ValidateSelection(distinct);
        Assert.Throws<ArgumentNullException>(() => TestEvidenceRunSupport.ValidateSelection(null!));
    }

    [Fact]
    public void ValidateReuseContext_ShouldRequireFreshExecutionForThePreviewProducer()
    {
        var plan = Fixture.Plan(Fixture.Policy());

        var exception = Assert.Throws<CommandException>(() =>
            EvidenceReuseCommandOptions.ValidateContext(true, plan, _ => null));

        Assert.Contains("reuse.test_preview_requires_fresh", exception.Message, StringComparison.Ordinal);
        EvidenceReuseCommandOptions.ValidateContext(false, plan, _ => null);
    }

    [Fact]
    public void RetireOutputs_ShouldDeleteOnlyTheManifestSummaryAndSelectedArtifactDirectories()
    {
        using var directory = TestDirectory.Create();
        var plan = Fixture.Plan(Fixture.Policy());
        var output = TestPathUtils.PathUnder(directory.Path, "evidence");
        Directory.CreateDirectory(TestPathUtils.PathUnder(output, "artifacts", ProducerId, "test"));
        Directory.CreateDirectory(TestPathUtils.PathUnder(output, "artifacts", "other-producer"));
        Directory.CreateDirectory(TestPathUtils.PathUnder(output, "coverage"));
        foreach (var name in new[] { "evidence-manifest.json", "evidence-summary.json", "evidence-plan.json" })
        {
            File.WriteAllText(TestPathUtils.PathUnder(output, name), "{}");
        }

        EvidenceRunOutput.RetirePrevious(TestPathUtils.PathUnder(directory.Path, "never-created"), plan);
        EvidenceRunOutput.RetirePrevious(output, plan);
        EvidenceRunOutput.RetirePrevious(output, plan);

        Assert.False(File.Exists(TestPathUtils.PathUnder(output, "evidence-manifest.json")));
        Assert.False(File.Exists(TestPathUtils.PathUnder(output, "evidence-summary.json")));
        Assert.True(File.Exists(TestPathUtils.PathUnder(output, "evidence-plan.json")));
        Assert.False(Directory.Exists(TestPathUtils.PathUnder(output, "artifacts", ProducerId)));
        Assert.True(Directory.Exists(TestPathUtils.PathUnder(output, "artifacts", "other-producer")));
        Assert.True(Directory.Exists(TestPathUtils.PathUnder(output, "coverage")));
    }

    /// <summary>
    /// Regression: a producer of another kind may have an id such as <c>../../victim</c>; retiring outputs must never
    /// join such an id into a path it deletes.
    /// </summary>
    [Fact]
    public void RetireOutputs_ShouldNeverDeleteThroughAnUnvalidatedProducerId()
    {
        using var directory = TestDirectory.Create();
        var output = TestPathUtils.PathUnder(directory.Path, "nested", "evidence");
        Directory.CreateDirectory(TestPathUtils.PathUnder(output, "artifacts"));
        var victim = TestPathUtils.PathUnder(directory.Path, "victim");
        Directory.CreateDirectory(victim);
        File.WriteAllText(TestPathUtils.PathUnder(victim, "keep.txt"), "keep");
        var slot = new EvidenceArtifactSlot("report", "r", "text/plain", false, 10);
        var profile = new EvidenceProfile(
            "p",
            EvidenceProfileScope.Targeted,
            [],
            [new EvidenceProducerDeclaration("../../../victim", "custom", "1", [], ["a@1"], [slot], 60)],
            [new EvidenceObligation("o", "r", "why", ["../../../victim"], "a@1")]);
        var plan = new EvidencePlanner().Resolve(new EvidencePolicy("s", "1", "p", [profile], []), [new NormalizedDiffPath("x")]);

        EvidenceRunOutput.RetirePrevious(output, plan);

        Assert.True(File.Exists(TestPathUtils.PathUnder(victim, "keep.txt")));
    }

    [Theory]
    [InlineData("artifacts")]
    [InlineData("producer")]
    public void RetireOutputs_ShouldRefuseToDeleteThroughALinkedDirectory(string linked)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var directory = TestDirectory.Create();
        var plan = Fixture.Plan(Fixture.Policy());
        var output = TestPathUtils.PathUnder(directory.Path, "evidence");
        var saved = TestPathUtils.PathUnder(directory.Path, "saved");
        Directory.CreateDirectory(TestPathUtils.PathUnder(saved, ProducerId));
        File.WriteAllText(TestPathUtils.PathUnder(saved, ProducerId, "keep.txt"), "keep");
        Directory.CreateDirectory(output);
        if (linked == "artifacts")
        {
            Directory.CreateSymbolicLink(TestPathUtils.PathUnder(output, "artifacts"), saved);
        }
        else
        {
            Directory.CreateDirectory(TestPathUtils.PathUnder(output, "artifacts"));
            Directory.CreateSymbolicLink(TestPathUtils.PathUnder(output, "artifacts", ProducerId), TestPathUtils.PathUnder(saved, ProducerId));
        }

        var exception = Assert.Throws<EvidenceCliException>(() => EvidenceRunOutput.RetirePrevious(output, plan));

        Assert.Equal("ASEVD216", exception.Code);
        Assert.True(File.Exists(TestPathUtils.PathUnder(saved, ProducerId, "keep.txt")));
    }

    /// <summary>
    /// Regression: link checks ran one producer at a time, so an earlier producer's directory, the manifest and the
    /// summary were already deleted when a later linked directory stopped the run.
    /// </summary>
    [Fact]
    public void RetireOutputs_ShouldDeleteNothingWhenALaterProducerDirectoryIsLinked()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var directory = TestDirectory.Create();
        var plan = Fixture.Plan(Fixture.Policy());
        var first = plan.Profile.Producers[0];
        plan = plan with { Profile = plan.Profile with { Producers = [first, first with { Id = "second-tests" }] } };
        var output = TestPathUtils.PathUnder(directory.Path, "evidence");
        var saved = TestPathUtils.PathUnder(directory.Path, "saved");
        Directory.CreateDirectory(saved);
        Directory.CreateDirectory(TestPathUtils.PathUnder(output, "artifacts", ProducerId));
        File.WriteAllText(TestPathUtils.PathUnder(output, "artifacts", ProducerId, "receipt.json"), "{}");
        File.WriteAllText(TestPathUtils.PathUnder(output, "evidence-manifest.json"), "{}");
        File.WriteAllText(TestPathUtils.PathUnder(output, "evidence-summary.json"), "{}");
        Directory.CreateSymbolicLink(TestPathUtils.PathUnder(output, "artifacts", "second-tests"), saved);

        var exception = Assert.Throws<EvidenceCliException>(() => EvidenceRunOutput.RetirePrevious(output, plan));

        Assert.Equal("ASEVD216", exception.Code);
        Assert.True(File.Exists(TestPathUtils.PathUnder(output, "artifacts", ProducerId, "receipt.json")));
        Assert.True(File.Exists(TestPathUtils.PathUnder(output, "evidence-manifest.json")));
        Assert.True(File.Exists(TestPathUtils.PathUnder(output, "evidence-summary.json")));
    }

    [Fact]
    public async Task EnforceArtifacts_ShouldDowngradeAProducerWhoseReceiptIsGone_SoTheObligationStaysOpen()
    {
        using var directory = TestDirectory.Create();
        var plan = Fixture.Plan(Fixture.Policy());
        var declaration = plan.Profile.Producers[0];
        var root = Path.Join(directory.Path, "artifacts");
        var writer = new EvidenceArtifactWriter(declaration, Path.Join(root, ProducerId));
        var artifact = await writer.WriteAsync(EvidenceTestProducerContract.ReceiptSlotLogicalName, TestEvidenceProducer.ReceiptRelativePath, "{}"u8.ToArray());
        var passed = new EvidenceProducerResult(ProducerId, EvidenceProducerOutcome.Passed, [EvidenceTestProducerContract.AssertionId], Artifacts: [artifact]);

        Assert.Same(passed, await TestEvidenceRunSupport.EnforceArtifactsAsync(root, passed, CancellationToken.None));
        Assert.Empty(Directory.EnumerateFiles(Path.Join(root, ProducerId, "test"), "*.tmp-*"));
        File.Delete(Path.Join(root, ProducerId, "test", "test-receipt.json"));
        var downgraded = await TestEvidenceRunSupport.EnforceArtifactsAsync(root, passed, CancellationToken.None);

        Assert.Equal(EvidenceProducerOutcome.Unavailable, downgraded.Outcome);
        Assert.Empty(downgraded.SatisfiedAssertionIds);
        Assert.Null(downgraded.Artifacts);
        Assert.Contains("'test-receipt'", downgraded.Diagnostic, StringComparison.Ordinal);
        Assert.Contains("Rerun appsurface evidence run", downgraded.Diagnostic, StringComparison.Ordinal);
        var manifest = EvidenceManifestBuilder.Build(plan, [downgraded]);
        Assert.Equal(EvidenceExecutionVerdict.Invalid, manifest.ExecutionVerdict);
        Assert.Empty(manifest.ClosedObligationIds);
        Assert.Equal(EvidenceClaimEligibility.None, manifest.Eligibility);
        var noArtifacts = new EvidenceProducerResult(ProducerId, EvidenceProducerOutcome.Failed, []);
        Assert.Same(noArtifacts, await TestEvidenceRunSupport.EnforceArtifactsAsync(root, noArtifacts, CancellationToken.None));
    }

    [Fact]
    public void TryReadReceipt_ShouldRejectMissingMalformedAndUnknownVersions()
    {
        using var directory = TestDirectory.Create();
        var path = Path.Join(directory.Path, "receipt.json");

        Assert.False(TestEvidenceRunSupport.TryReadReceipt(path, out _));
        File.WriteAllText(path, "not json");
        Assert.False(TestEvidenceRunSupport.TryReadReceipt(path, out _));
        File.WriteAllText(path, """{ "schemaVersion": 2, "projects": [] }""");
        Assert.False(TestEvidenceRunSupport.TryReadReceipt(path, out _));
        File.WriteAllText(path, """{ "schemaVersion": 1 }""");
        Assert.False(TestEvidenceRunSupport.TryReadReceipt(path, out _));
        File.WriteAllText(path, """{ "schemaVersion": 1, "projects": [ { "path": 5 } ] }""");
        Assert.False(TestEvidenceRunSupport.TryReadReceipt(path, out _));
        File.WriteAllBytes(path, TestEvidenceProducer.SerializeReceipt(
        [
            new TestProjectOutcome("a|b.csproj", null, 1, new TestRunCounts(3, 2, 1, 1, 1), TestRunReason.DiscoveryFailed, "ExitCode", "discover", [], null),
        ]));
        Assert.True(TestEvidenceRunSupport.TryReadReceipt(path, out var rows));
        Assert.Equal([new TestReceiptRow("a|b.csproj", 3, 2, 1, 1, 1, "DiscoveryFailed/ExitCode")], rows);
        Assert.Contains("| a\\|b.csproj | 3 | 2 | 1 | 1 | 1 | DiscoveryFailed/ExitCode |", TestEvidenceRunSupport.FormatCountsTable("p", rows), StringComparison.Ordinal);
    }

    [Fact]
    public void FormatIncomplete_ShouldBeEmptyWhenCompleteAndCarryDetailAndSubReasonOtherwise()
    {
        var complete = new TestProjectOutcome("a.csproj", null, 1, TestRunCounts.Zero, TestRunReason.Complete, null, "reconcile", [], null);
        var missing = new TestProjectOutcome("b.csproj", null, 1, TestRunCounts.Zero, TestRunReason.ProjectNotFound, null, "preflight", [], "policy error: missing");
        var listing = new TestProjectOutcome("c.csproj", null, 1, TestRunCounts.Zero, TestRunReason.DiscoveryFailed, "OutputTooLarge", "discover", ["dotnet", "test"], null);

        Assert.Empty(TestEvidenceRunSupport.FormatIncomplete("p", [complete]));
        var lines = TestEvidenceRunSupport.FormatIncomplete("p", [complete, missing, listing]);
        Assert.Equal("evidence run: test producer 'p' is incomplete for b.csproj (2 of 3 project(s) incomplete).", lines[0]);
        Assert.Contains("  detail: policy error: missing", lines);
        Assert.Contains("- producer=p project=c.csproj phase=discover reason=DiscoveryFailed/OutputTooLarge", lines);
        Assert.Contains("  as one POSIX shell line: dotnet test", lines);
        Assert.Throws<ArgumentNullException>(() => TestEvidenceRunSupport.FormatIncomplete("p", null!));
    }

    [Fact]
    public async Task IncompleteEvaluation_UsesTheStepActionOnlyForConsoleGuidance()
    {
        using var fixture = Fixture.Create();
        const string guidance = "Remove conflicting reload aliases and restart.";
        fixture.Source.Evaluation = new TestRunStep("evaluate", [], TestRunReason.BuildFailed, Detail: "reload choice changed")
        {
            NextAction = guidance,
        };

        await Assert.ThrowsAsync<CommandException>(() => fixture.RunAsync());

        var error = fixture.Console.ReadErrorString();
        Assert.Contains("  next: " + guidance, error, StringComparison.Ordinal);
        Assert.DoesNotContain("Rerunning unchanged", error, StringComparison.Ordinal);
        var receipt = TestPathUtils.PathUnder(fixture.Output, "artifacts", ProducerId, TestEvidenceProducer.ReceiptRelativePath);
        Assert.True(TestEvidenceRunSupport.TryReadReceipt(receipt, out var rows));
        Assert.Equal("BuildFailed", Assert.Single(rows).Reason);
        Assert.DoesNotContain(guidance, await File.ReadAllTextAsync(receipt), StringComparison.Ordinal);
    }

    [Fact]
    public void FormatMinimumNotices_ShouldOnlyFlagUnsetMinimumsWithMoreThanOneTest()
    {
        EvidenceTestProject[] declared = [new("a.csproj"), new("b.csproj") { MinimumTests = 2 }, new("c.csproj")];
        TestProjectOutcome Outcome(string path, int discovered) =>
            new(path, null, 1, new TestRunCounts(discovered, discovered, discovered, 0, 0), TestRunReason.Complete, null, "reconcile", [], null);

        var notices = TestEvidenceRunSupport.FormatMinimumNotices(declared, [Outcome("a.csproj", 5), Outcome("b.csproj", 5), Outcome("c.csproj", 1)]);

        Assert.Equal("Notice: a.csproj discovered 5 tests and declares no minimumTests; a filter that starts matching fewer would still pass. Consider \"minimumTests\": 5.", Assert.Single(notices));
    }

    [Fact]
    public void FormatRerunHint_ShouldPrintAShellLineOnlyWhenEveryArgumentCanBeQuoted()
    {
        var safe = TestEvidenceRunSupport.FormatRerunHint(["dotnet", "test", "My Tests.csproj", "--filter", "Name=a b|Name=c&d", ""]);
        Assert.Equal("rerun (run from the project directory), one argument per line:", safe[0]);
        Assert.Contains("    My Tests.csproj", safe);
        Assert.Equal("as one POSIX shell line: dotnet test 'My Tests.csproj' --filter 'Name=a b|Name=c&d' ''", safe[^1]);

        var unsafeQuote = TestEvidenceRunSupport.FormatRerunHint(["dotnet", "test", "--filter", "Name=it's"]);
        Assert.DoesNotContain(unsafeQuote, static line => line.StartsWith("as one POSIX shell line", StringComparison.Ordinal));
        Assert.Contains("    Name=it's", unsafeQuote);
        Assert.Equal(
            "as one POSIX shell line: a-b_c.d/e:f=g,h Z9 'x y' 'a~b' 'a;b' 'a$b'",
            TestEvidenceRunSupport.FormatRerunHint(["a-b_c.d/e:f=g,h", "Z9", "x y", "a~b", "a;b", "a$b"])[^1]);
        Assert.DoesNotContain(
            TestEvidenceRunSupport.FormatRerunHint(["dotnet", "a\nb"]),
            static line => line.StartsWith("as one POSIX shell line", StringComparison.Ordinal));
        Assert.Empty(TestEvidenceRunSupport.FormatRerunHint([]));
        Assert.Throws<ArgumentNullException>(() => TestEvidenceRunSupport.FormatRerunHint(null!));
    }

    [Fact]
    public void EveryReason_ShouldHaveANextActionAndAnAnchor()
    {
        foreach (var reason in Enum.GetValues<TestRunReason>())
        {
            Assert.False(string.IsNullOrWhiteSpace(TestEvidenceRunSupport.DescribeNextAction(reason)));
            Assert.Equal("reason-" + reason.ToString().ToLowerInvariant(), TestEvidenceRunSupport.Anchor(reason));
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => TestEvidenceRunSupport.DescribeNextAction((TestRunReason)999));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly TestDirectory _directory;

        private Fixture(TestDirectory directory, EvidencePolicy policy)
        {
            _directory = directory;
            Root = Path.GetFullPath(directory.Path);
            Output = Path.Join(Root, "evidence");
            PolicyPath = Path.Join(Root, "evidence.policy.json");
            File.WriteAllBytes(PolicyPath, EvidenceCanonicalJson.Serialize(policy));
            var project = TestPathUtils.PathUnder(Root, "repo", ProjectPath);
            Directory.CreateDirectory(Path.GetDirectoryName(project)!);
            File.WriteAllText(project, "<Project />");
        }

        public string Root { get; }

        public string Output { get; }

        public string PolicyPath { get; }

        public FakeSource Source { get; } = new();

        public TestEvidenceProducerOptions? TestProducerOptions { get; private set; }

        public string? StepSummaryPath { get; set; }

        public FakeInMemoryConsole Console { get; } = new();

        public static Fixture Create(string kind = "test", string? filter = null, int? minimumTests = null, bool withResource = false, string? group = null) =>
            new(TestDirectory.Create(), Policy(kind, filter, minimumTests, withResource, group));

        public static EvidencePolicy Policy(string kind = "test", string? filter = null, int? minimumTests = null, bool withResource = false, string? group = null)
        {
            var isTest = kind == EvidenceTestProducerContract.Kind;
            var declaration = new EvidenceProducerDeclaration(
                ProducerId,
                kind,
                "1.0.0",
                [],
                [EvidenceTestProducerContract.AssertionId],
                isTest ? [TestProducerPolicyFixtures.ReceiptSlot(65536)] : [],
                900)
            {
                Test = isTest ? new EvidenceTestDeclaration([new EvidenceTestProject(ProjectPath) { Filter = filter, Group = group, MinimumTests = minimumTests }]) : null,
            };
            return new EvidencePolicy(
                "sample",
                "1",
                "tests",
                [
                    new EvidenceProfile(
                        "tests",
                        EvidenceProfileScope.Targeted,
                        withResource ? [new EvidenceResourceDeclaration("db", "completion", 30, [])] : [],
                        [declaration],
                        [new EvidenceObligation("tests-complete", "tooling", "Selected tests ran and passed.", [ProducerId], EvidenceTestProducerContract.AssertionId)]),
                ],
                []);
        }

        public static EvidencePlan Plan(EvidencePolicy policy) => new EvidencePlanner().Resolve(policy, [new NormalizedDiffPath("scripts/build.sh")]);

        public Task WritePolicyNearPlanSizeLimitAsync(int margin)
        {
            var policy = Policy();
            var profile = Assert.Single(policy.Profiles);
            var obligation = Assert.Single(profile.Obligations);
            // The plan carries this text in the selected profile and in the policy snapshot.
            var rationale = new string('a', EvidenceCanonicalJson.MaximumInputBytes / 2 + margin);
            var sizedProfile = profile with { Obligations = [obligation with { Rationale = rationale }] };
            var json = EvidenceCanonicalJson.Serialize(policy with { Profiles = [sizedProfile] });
            Assert.True(json.Length < EvidenceCanonicalJson.MaximumInputBytes);
            return File.WriteAllBytesAsync(PolicyPath, json);
        }

        public async Task RunAsync(string? configuration = null, bool lockedMode = false, ITestRunSource? source = null)
        {
            var command = new EvidenceRunCommand(new EvidenceCliWorkflow(new EvidencePlanner()), CoverageEvidenceProducerTests.CreateUnusedProducer())
            {
                PolicyPath = PolicyPath,
                Paths = ["scripts/build.sh"],
                OutputDirectory = Output,
                Configuration = configuration,
                LockedMode = lockedMode,
                RepositoryRootResolver = () => Path.Join(Root, "repo"),
                StepSummaryPathResolver = () => StepSummaryPath,
                TestProducerFactory = (id, options) =>
                {
                    TestProducerOptions = options;
                    return new TestEvidenceProducer(id, options with { ScratchRoot = TestPathUtils.PathUnder(Root, "scratch") }, source ?? Source);
                },
            };
            await command.ExecuteAsync(Console);
        }

        public Task ExplainAsync() =>
            new EvidenceExplainCommand(new EvidenceCliWorkflow(new EvidencePlanner()))
            {
                PolicyPath = PolicyPath,
                Paths = ["scripts/build.sh"],
                OutputDirectory = Output,
            }.ExecuteAsync(Console).AsTask();

        public async Task<EvidenceManifest> VerifyAsync() =>
            (await new EvidenceCliWorkflow(new EvidencePlanner()).VerifyAsync(
                Path.Join(Output, "evidence-plan.json"),
                Path.Join(Output, "evidence-manifest.json"),
                CancellationToken.None)).Manifest;

        public void AssertNoHiddenName(string consoleText)
        {
            Assert.DoesNotContain(HiddenTestName, consoleText, StringComparison.Ordinal);
            foreach (var file in Directory.EnumerateFiles(Output, "*", SearchOption.AllDirectories))
            {
                Assert.DoesNotContain(HiddenTestName, File.ReadAllText(file), StringComparison.Ordinal);
            }
        }

        public void Dispose()
        {
            Console.Dispose();
            _directory.Dispose();
        }
    }

    private sealed class EvaluationRunner(ChildProcessResult result) : IChildProcessRunner
    {
        public List<ChildProcessRequest> Requests { get; } = [];

        public Task<ChildProcessResult> RunAsync(ChildProcessRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            Assert.Equal("msbuild", request.Arguments[0]);
            return Task.FromResult(result);
        }
    }

    private sealed class FakeSource : ITestRunSource
    {
        public List<string> Calls { get; } = [];

        public string[] Inventory { get; set; } = [];

        public TestCaseResult[] Results { get; set; } = [];

        public string? CancelAt { get; set; }

        public string? ThrowAt { get; set; }

        public TestRunStep? Evaluation { get; set; }

        public Task<TestRunStep> EvaluateAsync(TestRunProject project, CancellationToken cancellationToken) =>
            Evaluation is { } step ? Task.FromResult(step) : Step("evaluate", project);

        public Task<TestRunStep> RestoreAsync(TestRunProject project, CancellationToken cancellationToken) => Step("restore", project);

        public Task<TestRunStep> BuildAsync(TestRunProject project, CancellationToken cancellationToken) => Step("build", project);

        public async Task<TestRunInventory> DiscoverAsync(TestRunProject project, CancellationToken cancellationToken) =>
            new(await Step("discover", project), Inventory);

        public async Task<TestRunResults> RunAsync(TestRunProject project, string resultsDirectory, CancellationToken cancellationToken) =>
            new(await Step("run", project), Results);

        private Task<TestRunStep> Step(string phase, TestRunProject project)
        {
            Calls.Add(phase);
            if (CancelAt == phase)
            {
                throw new OperationCanceledException();
            }

            if (ThrowAt == phase)
            {
                throw new InvalidOperationException($"boom {HiddenTestName}");
            }

            string[] command = project.Filter is null
                ? ["dotnet", "test", Path.GetFileName(project.FullPath)]
                : ["dotnet", "test", Path.GetFileName(project.FullPath), "--filter", project.Filter];
            return Task.FromResult(new TestRunStep(phase, command));
        }
    }
}
