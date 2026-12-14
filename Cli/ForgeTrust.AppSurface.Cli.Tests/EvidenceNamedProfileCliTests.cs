using CliFx.Infrastructure;
using ForgeTrust.AppSurface.Console;
using ForgeTrust.AppSurface.Evidence.Cli;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Coverage;
using ForgeTrust.AppSurface.Evidence.Planner;
using ForgeTrust.AppSurface.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace ForgeTrust.AppSurface.Cli.Tests;

[Collection(ProgramEntryPointCollection.Name)]
public sealed class EvidenceNamedProfileCliTests
{
    [Fact]
    public async Task PlanningHelp_ShouldDescribeTheNamedProfileOptionOnlyForExplainAndRun()
    {
        var explain = await InvokeCliAsync(["evidence", "explain", "--help"]);
        var run = await InvokeCliAsync(["evidence", "run", "--help"]);
        var doctor = await InvokeCliAsync(["evidence", "doctor", "--help"]);

        Assert.Contains("--profile", explain.AllText, StringComparison.Ordinal);
        Assert.Contains("case-sensitive profile ID", explain.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("--profile=", explain.AllText, StringComparison.Ordinal);
        Assert.Contains("--profile", run.AllText, StringComparison.Ordinal);
        Assert.Contains("case-sensitive profile ID", run.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("--profile", doctor.AllText, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--profile")]
    [InlineData("--PROFILE")]
    public async Task Explain_ShouldResolveNamedProfileAndShowItsObligationsAndOverallCoverageThresholds(string profileOption)
    {
        using var directory = TestDirectory.Create();
        var policyPath = await WritePolicyAsync(directory.Path);
        var outputPath = TestPathUtils.PathUnder(directory.Path, "explain-output");
        var inputAccess = new TrackingEvidenceInputFileAccess();
        var workflow = new EvidenceCliWorkflow(new EvidencePlanner(), inputAccess);

        var result = await InvokeCliAsync(
            ["evidence", "explain", "--policy", policyPath, profileOption, "full", "--output", outputPath],
            workflow);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Selection: named profile \"full\" from policy \"named-profile-policy\"", result.AllText, StringComparison.Ordinal);
        Assert.Contains("Overall coverage thresholds for \"coverage\": line 95.125%, branch 85.375%", result.AllText, StringComparison.Ordinal);
        Assert.Contains("Obligations: full-coverage", result.AllText, StringComparison.Ordinal);
        Assert.Equal(1, inputAccess.OpenCount);
        Assert.Contains(
            $"Artifacts: {TestPathUtils.PathUnder(outputPath, "evidence-plan.json")}, {TestPathUtils.PathUnder(outputPath, "evidence-summary.json")}",
            result.AllText,
            StringComparison.Ordinal);

        var plan = EvidenceCanonicalJson.Deserialize<EvidencePlan>(
            await File.ReadAllBytesAsync(TestPathUtils.PathUnder(outputPath, "evidence-plan.json")));
        Assert.Equal("full", plan.RequestedProfileId);
        Assert.Equal("1.2", plan.ContractVersion);
        Assert.Empty(plan.ChangedPaths);
        Assert.Empty(plan.MatchedRuleIds);
        Assert.Null(plan.PatchSha256);
    }

    [Theory]
    [InlineData(true, false, "Obligations: none")]
    [InlineData(false, true, "Obligations: none")]
    [InlineData(false, false, "Obligations: none (explicit no-evidence profile)")]
    public void FormatSummary_ShouldDistinguishNoObligationsFromNoEvidence(bool hasProducer, bool hasResource, string expectedLine)
    {
        var policy = CreatePolicy();
        var profile = new EvidenceProfile(
            "without-obligations",
            EvidenceProfileScope.Targeted,
            hasResource ? [new EvidenceResourceDeclaration("database", "completion", 30, [])] : [],
            hasProducer ? [new EvidenceProducerDeclaration("inspect", "custom", "1", [], ["ok"], [], 30)] : [],
            []);
        var plan = new EvidencePlanner().ResolveProfile(policy with { Profiles = [.. policy.Profiles, profile] }, profile.Id);

        var summary = EvidenceSummaryFormatter.FormatSummary(plan);

        Assert.Contains(expectedLine, summary.Split(Environment.NewLine));
    }

    [Fact]
    public async Task Run_ShouldWriteTheNamedPlanWithoutRequiringChangedPaths()
    {
        using var directory = TestDirectory.Create();
        var policyPath = await WritePolicyAsync(directory.Path);
        var outputPath = TestPathUtils.PathUnder(directory.Path, "run-output");

        var result = await InvokeCliAsync(
            ["evidence", "run", "--policy", policyPath, "--profile", "full", "--output", outputPath]);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("ASEVD211", result.AllText, StringComparison.Ordinal);
        Assert.Contains(
            $"Artifacts: {TestPathUtils.PathUnder(outputPath, "evidence-plan.json")}, {TestPathUtils.PathUnder(outputPath, "evidence-manifest.json")}, {TestPathUtils.PathUnder(outputPath, "evidence-summary.json")}",
            result.AllText,
            StringComparison.Ordinal);

        var plan = EvidenceCanonicalJson.Deserialize<EvidencePlan>(
            await File.ReadAllBytesAsync(TestPathUtils.PathUnder(outputPath, "evidence-plan.json")));
        Assert.Equal("full", plan.RequestedProfileId);
        Assert.Empty(plan.ChangedPaths);
        Assert.Empty(plan.MatchedRuleIds);
        Assert.Null(plan.PatchSha256);
    }

    [Theory]
    [InlineData("explain")]
    [InlineData("run")]
    public async Task NamedCoverageWithoutAGate_ShouldFailPlanningBeforeCreatingOutput(string command)
    {
        using var directory = TestDirectory.Create();
        var policy = CreatePolicy();
        var profiles = policy.Profiles.Select(profile => profile.Id == "full"
            ? profile with { Producers = [profile.Producers.Single() with { CoverageGate = null }] }
            : profile).ToArray();
        var policyPath = await WritePolicyAsync(directory.Path, policy with { Profiles = profiles });
        var output = TestPathUtils.PathUnder(directory.Path, "output");

        var result = await InvokeCliAsync(["evidence", command, "--policy", policyPath, "--profile", "full", "--output", output]);

        Assert.Contains("ASEVD164", result.AllText, StringComparison.Ordinal);
        Assert.Equal(1, result.ExitCode);
        Assert.False(Directory.Exists(output));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Run_ShouldAttributeNoEvidenceToTheSelectedProfile(bool singleRouteArgument)
    {
        using var directory = TestDirectory.Create();
        var policyPath = await WritePolicyAsync(directory.Path);
        var outputPath = TestPathUtils.PathUnder(directory.Path, "run-output");

        string[] route = singleRouteArgument ? ["evidence run"] : ["evidence", "run"];
        var result = await InvokeCliAsync(
            [.. route, "--policy", policyPath, "--profile", "no-evidence", "--output", outputPath]);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("No evidence is required by the selected profile.", result.Output, StringComparison.Ordinal);
        var plan = EvidenceCanonicalJson.Deserialize<EvidencePlan>(
            await File.ReadAllBytesAsync(TestPathUtils.PathUnder(outputPath, "evidence-plan.json")));
        var manifest = EvidenceCanonicalJson.Deserialize<EvidenceManifest>(
            await File.ReadAllBytesAsync(TestPathUtils.PathUnder(outputPath, "evidence-manifest.json")));
        Assert.Empty(plan.MatchedRuleIds);
        Assert.Equal(EvidenceClaimKind.NoEvidenceRequired, manifest.ClaimKind);
        Assert.True(EvidenceManifestBuilder.VerifyForGate(plan, manifest));
    }

    [Fact]
    public async Task Explain_ShouldRetainCliFxRejectionOfJoinedNamedProfileOption()
    {
        using var directory = TestDirectory.Create();
        var missingPolicy = TestPathUtils.PathUnder(directory.Path, "missing-policy.json");
        var outputPath = TestPathUtils.PathUnder(directory.Path, "joined-profile-output");
        var inputAccess = new TrackingEvidenceInputFileAccess();
        var workflow = new EvidenceCliWorkflow(new EvidencePlanner(), inputAccess);

        var result = await InvokeCliAsync(
            ["evidence", "explain", "--policy", missingPolicy, "--profile=full", "--output", outputPath],
            workflow);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Equal(0, inputAccess.OpenCount);
        Assert.False(Directory.Exists(outputPath));
    }

    [Theory]
    [InlineData("explain", false, "--profile", "full")]
    [InlineData("explain", false, "--PROFILE", null)]
    [InlineData("run", false, "--profile", null)]
    [InlineData("explain", true, "--profile", "full")]
    [InlineData("explain", true, "--PROFILE", null)]
    [InlineData("run", true, "--profile", null)]
    public async Task RepeatedProfileOptions_ShouldBeRejectedBeforeReadingInputs(string command, bool singleRouteArgument,
        string secondOption, string? secondValue)
    {
        string[] route = singleRouteArgument ? [$"evidence {command}"] : ["evidence", command];
        string[] second = secondValue is null ? [secondOption] : [secondOption, secondValue];
        await AssertSelectorRejectedAsync(route, "ASEVD221", ["--profile", "full", .. second]);
    }

    [Fact]
    public Task RepeatedProfileOptionsIncludingAnEmptyJoinedValue_ShouldBeRejected() =>
        AssertSelectorRejectedAsync("explain", "ASEVD221", "--profile=", "--profile", "full");

    [Fact]
    public async Task ExplainAndRun_ShouldRejectMixedSelectorsBeforeReadingInputsOrCreatingOutput()
    {
        await AssertSelectorRejectedAsync("explain", "ASEVD222", "--profile", "full", "--diff-file=");
        await AssertSelectorRejectedAsync("run", "ASEVD222", "--profile", "full", "--path", "docs/one.md", "--path", "docs/two.md");
    }

    [Fact]
    public Task RepeatedProfileWithPath_ShouldRejectAmbiguityBeforeReadingInputsOrCreatingOutput() =>
        AssertSelectorRejectedAsync("explain", "ASEVD222", "--profile", "full", "--profile", "full", "--path", "docs/one.md");

    [Fact]
    public async Task ExplicitlyEmptyProfile_ShouldRemainDistinctFromAnOmittedProfile()
    {
        using var directory = TestDirectory.Create();
        var policyPath = await WritePolicyAsync(directory.Path);

        var empty = await InvokeCliAsync(["evidence", "explain", "--policy", policyPath, "--profile=", "--output", TestPathUtils.PathUnder(directory.Path, "empty-profile-output")]);
        var omitted = await InvokeCliAsync(["evidence", "explain", "--policy", policyPath]);

        Assert.Contains("ASEVD121", empty.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("ASEVD207", empty.AllText, StringComparison.Ordinal);
        Assert.Contains("ASEVD207", omitted.AllText, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--PROFILE", "", "--PATH", "docs/readme.md", "ASEVD222")]
    [InlineData("--PROFILE", "", "--DIFF-FILE=", null, "ASEVD222")]
    [InlineData("--PROFILE", "", null, null, "ASEVD121")]
    [InlineData("--PROFILE=", null, null, null, "ASEVD121")]
    [InlineData("--profile", null, "-z", null, "ASEVD121")]
    public Task MalformedNamedSelectorOptions_ShouldBeRejectedBeforeReadingPolicy(string option, string? value,
        string? otherOption, string? otherValue, string diagnostic) =>
        AssertSelectorRejectedAsync("explain", diagnostic, [.. new[] { option, value, otherOption, otherValue }.OfType<string>()]);

    [Theory]
    [InlineData("--help")]
    [InlineData("--HELP")]
    [InlineData("-h")]
    public async Task HelpAfterProfileOption_ShouldBypassNamedProfileAdmission(string helpOption)
    {
        var result = await InvokeCliAsync(["evidence", "explain", "--profile", helpOption]);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("--profile", result.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("ASEVD121", result.AllText, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProfileOptionWithoutValue_ShouldBeRejectedBeforeCliFx(bool followedByAnotherOption)
    {
        string[] arguments = followedByAnotherOption
            ? ["evidence", "explain", "--profile", "--output", "unused-output"]
            : ["evidence", "explain", "--profile"];

        var result = await InvokeCliAsync(arguments);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("ASEVD121", result.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExplicitlyEmptyProfileWithoutCustomConsole_ShouldReturnUsageExitCode()
    {
        var originalExitCode = Environment.ExitCode;

        try
        {
            Environment.ExitCode = 0;
            await AppSurfaceCliApp.RunAsync(["evidence", "explain", "--profile="]);

            Assert.Equal(2, Environment.ExitCode);
        }
        finally
        {
            Environment.ExitCode = originalExitCode;
        }
    }

    [Fact]
    public async Task AdmissionRegistrationFailure_ShouldRemainNonfatalAndReturnUsageExitCode()
    {
        var originalExitCode = Environment.ExitCode;

        try
        {
            Environment.ExitCode = 23;
            await AppSurfaceCliApp.RunAsync(
                ["evidence", "explain", "--profile="],
                options => options.CustomRegistrations.Add(_ => throw new InvalidOperationException("registration failure")));

            Assert.Equal(2, Environment.ExitCode);
        }
        finally
        {
            Environment.ExitCode = originalExitCode;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Verify_ShouldReportExpectedNamedPlanMismatchOnlyForGateAdmission(bool forGate)
    {
        using var directory = TestDirectory.Create();
        var policyPath = await WritePolicyAsync(directory.Path);
        var workflow = new EvidenceCliWorkflow(new EvidencePlanner());
        var expectedPlan = await workflow.ExplainAsync(
            EvidencePlanningRequest.FromOptions(policyPath, null, null, "full"),
            CancellationToken.None);
        var changedPathPlan = await workflow.ExplainAsync(
            new EvidencePlanningRequest(policyPath, ["docs/readme.md"], null),
            CancellationToken.None);
        var changedPathManifest = EvidenceManifestBuilder.Build(changedPathPlan, []);
        var expectedOutput = TestPathUtils.PathUnder(directory.Path, "expected-output");
        var runOutput = TestPathUtils.PathUnder(directory.Path, "run-output");
        await workflow.WritePlanAsync(expectedPlan, expectedOutput, CancellationToken.None);
        await workflow.WriteManifestAsync(changedPathManifest, runOutput, CancellationToken.None);
        var expectedPlanPath = TestPathUtils.PathUnder(expectedOutput, "evidence-plan.json");
        var manifestPath = TestPathUtils.PathUnder(runOutput, "evidence-manifest.json");

        string[] arguments = ["evidence", "verify", manifestPath, "--plan", expectedPlanPath];
        var result = await InvokeCliAsync(forGate ? [.. arguments, "--for-gate"] : arguments, workflow);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("ASEVD203", result.AllText, StringComparison.Ordinal);
        if (forGate)
        {
            Assert.Contains("named profile \"full\"", result.AllText, StringComparison.Ordinal);
            Assert.Contains(expectedPlan.PlanDigest, result.AllText, StringComparison.Ordinal);
            Assert.Contains(changedPathManifest.PlanDigest, result.AllText, StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains("does not bind to the supplied plan or canonical manifest content", result.AllText, StringComparison.Ordinal);
            Assert.DoesNotContain("Expected plan digest", result.AllText, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task VerifyForGateWithoutExplicitPlan_ShouldKeepTheExistingMismatchDiagnostic()
    {
        using var directory = TestDirectory.Create();
        var policyPath = await WritePolicyAsync(directory.Path);
        var workflow = new EvidenceCliWorkflow(new EvidencePlanner());
        var changedPathPlan = await workflow.ExplainAsync(
            new EvidencePlanningRequest(policyPath, ["docs/readme.md"], null),
            CancellationToken.None);
        var expectedPlan = await workflow.ExplainAsync(
            EvidencePlanningRequest.FromOptions(policyPath, null, null, "full"),
            CancellationToken.None);
        var runOutput = TestPathUtils.PathUnder(directory.Path, "run-output");
        await workflow.WritePlanAsync(expectedPlan, runOutput, CancellationToken.None);
        await workflow.WriteManifestAsync(EvidenceManifestBuilder.Build(changedPathPlan, []), runOutput, CancellationToken.None);
        var manifestPath = TestPathUtils.PathUnder(runOutput, "evidence-manifest.json");

        var result = await InvokeCliAsync(
            ["evidence", "verify", manifestPath, "--for-gate"],
            workflow);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("does not bind to the supplied plan, canonical content, or gate-admission requirements", result.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("Expected plan digest", result.AllText, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("", true)]
    [InlineData(" \t ", true)]
    [InlineData(null, false)]
    [InlineData(null, true)]
    public async Task Verify_ShouldRejectBlankExplicitPlanBeforeReadingInputs(string? planValue, bool forGate)
    {
        using var directory = TestDirectory.Create();
        var runOutput = TestPathUtils.PathUnder(directory.Path, "no-evidence-run");
        await WriteNoEvidenceRunAsync(runOutput, writeAdjacentPlan: true);
        var manifestPath = TestPathUtils.PathUnder(runOutput, "evidence-manifest.json");
        var inputAccess = new TrackingEvidenceInputFileAccess();
        var workflow = new EvidenceCliWorkflow(new EvidencePlanner(), inputAccess);
        string[] planOption = planValue is null ? ["--plan"] : ["--plan", planValue];
        string[] gateOption = forGate ? ["--for-gate"] : [];

        var result = await InvokeCliAsync(
            ["evidence", "verify", manifestPath, .. planOption, .. gateOption],
            workflow);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("ASEVD208", result.AllText, StringComparison.Ordinal);
        Assert.Equal(0, inputAccess.OpenCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VerifyWithoutExplicitPlan_ShouldUseThePlanBesideTheManifest(bool forGate)
    {
        using var directory = TestDirectory.Create();
        var runOutput = TestPathUtils.PathUnder(directory.Path, "no-evidence-run");
        await WriteNoEvidenceRunAsync(runOutput, writeAdjacentPlan: true);
        var manifestPath = TestPathUtils.PathUnder(runOutput, "evidence-manifest.json");
        var inputAccess = new TrackingEvidenceInputFileAccess();
        var workflow = new EvidenceCliWorkflow(new EvidencePlanner(), inputAccess);
        string[] gateOption = forGate ? ["--for-gate"] : [];

        var result = await InvokeCliAsync(
            ["evidence", "verify", manifestPath, .. gateOption],
            workflow);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Evidence manifest verified: NoEvidenceRequired", result.AllText, StringComparison.Ordinal);
        Assert.Equal(2, inputAccess.OpenCount);
    }

    [Fact]
    public async Task VerifyWithExplicitPlan_ShouldVerifyTheSuppliedPlan()
    {
        using var directory = TestDirectory.Create();
        var runOutput = TestPathUtils.PathUnder(directory.Path, "no-evidence-run");
        var plan = await WriteNoEvidenceRunAsync(runOutput, writeAdjacentPlan: false);
        var explicitPlanOutput = TestPathUtils.PathUnder(directory.Path, "explicit-plan");
        var writer = new EvidenceCliWorkflow(new EvidencePlanner());
        await writer.WritePlanAsync(plan, explicitPlanOutput, CancellationToken.None);
        var manifestPath = TestPathUtils.PathUnder(runOutput, "evidence-manifest.json");
        var explicitPlanPath = TestPathUtils.PathUnder(explicitPlanOutput, "evidence-plan.json");
        var inputAccess = new TrackingEvidenceInputFileAccess();
        var workflow = new EvidenceCliWorkflow(new EvidencePlanner(), inputAccess);

        var result = await InvokeCliAsync(
            ["evidence", "verify", manifestPath, "--plan", explicitPlanPath],
            workflow);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Evidence manifest verified: NoEvidenceRequired", result.AllText, StringComparison.Ordinal);
        Assert.Equal(2, inputAccess.OpenCount);
    }

    [Fact]
    public void FormatSummary_ShouldEscapeNamedProfileHeaderAndPreserveDecimalThresholds()
    {
        var policy = CreatePolicy();
        const string controlProfileId = "full\nprofile";
        var profiles = policy.Profiles
            .Select(profile => profile.Id == "full" ? profile with { Id = controlProfileId } : profile)
            .ToArray();
        var controlPolicy = policy with
        {
            ConservativeProfileId = controlProfileId,
            Profiles = profiles,
        };
        var plan = new EvidencePlanner().ResolveProfile(controlPolicy, controlProfileId);

        var summary = EvidenceSummaryFormatter.FormatSummary(plan);

        Assert.Contains("Evidence plan: \"full\\nprofile\" (release)", summary, StringComparison.Ordinal);
        Assert.Contains("Overall coverage thresholds for \"coverage\": line 95.125%, branch 85.375%", summary, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("CoVeRaGe", true)]
    [InlineData("custom", false)]
    public void FormatSummary_ShouldShowThresholdsOnlyForBuiltInCoverage(string kind, bool showThresholds)
    {
        var policy = CreatePolicy();
        var profiles = policy.Profiles.Select(profile => profile.Id == "full"
            ? profile with { Producers = [profile.Producers.Single() with { Id = "inspection", Kind = kind }], Obligations = [] }
            : profile).ToArray();
        var plan = new EvidencePlanner().ResolveProfile(policy with { Profiles = profiles }, "full");

        var summary = EvidenceSummaryFormatter.FormatSummary(plan);

        Assert.Contains("Required producers: inspection", summary, StringComparison.Ordinal);
        Assert.Equal(showThresholds, summary.Contains(
            "Overall coverage thresholds for \"inspection\": line 95.125%, branch 85.375%", StringComparison.Ordinal));
    }

    private static async Task<string> WritePolicyAsync(string root, EvidencePolicy? policy = null)
    {
        var path = TestPathUtils.PathUnder(root, "evidence.policy.json");
        await File.WriteAllBytesAsync(path, EvidenceCanonicalJson.Serialize(policy ?? CreatePolicy()));
        return path;
    }

    private static EvidencePolicy CreatePolicy()
    {
        const string assertionId = "appsurface/coverage/behavioral-patch@1";
        var noEvidence = new EvidenceProfile("no-evidence", EvidenceProfileScope.Targeted, [], [], []);
        var full = new EvidenceProfile(
            "full",
            EvidenceProfileScope.Release,
            [],
            [new EvidenceProducerDeclaration(
                "coverage",
                "coverage",
                "1.0.0",
                [],
                [assertionId],
                [],
                900,
                new EvidenceCoverageGateRequirements(95.125m, 85.375m))],
            [new EvidenceObligation("full-coverage", "behavioral-change", "The full suite meets repository coverage thresholds.", ["coverage"], assertionId)]);

        return new EvidencePolicy(
            "named-profile-policy",
            "1",
            "full",
            [noEvidence, full],
            [new EvidencePolicyRule("documentation-only", "docs/**", "no-evidence")]);
    }

    private static async Task<EvidencePlan> WriteNoEvidenceRunAsync(string outputDirectory, bool writeAdjacentPlan)
    {
        var plan = new EvidencePlanner().ResolveProfile(CreatePolicy(), "no-evidence");
        var manifest = EvidenceManifestBuilder.Build(plan, []);
        var workflow = new EvidenceCliWorkflow(new EvidencePlanner());
        if (writeAdjacentPlan)
        {
            await workflow.WritePlanAsync(plan, outputDirectory, CancellationToken.None);
        }

        await workflow.WriteManifestAsync(manifest, outputDirectory, CancellationToken.None, plan: plan);
        return plan;
    }

    private static Task AssertSelectorRejectedAsync(string command, string diagnostic, params string[] selectors) =>
        AssertSelectorRejectedAsync(["evidence", command], diagnostic, selectors);

    private static async Task AssertSelectorRejectedAsync(string[] route, string diagnostic, params string[] selectors)
    {
        using var directory = TestDirectory.Create();
        var missingPolicy = TestPathUtils.PathUnder(directory.Path, "missing-policy.json");
        var output = TestPathUtils.PathUnder(directory.Path, "output");
        var inputAccess = new TrackingEvidenceInputFileAccess();
        var workflow = new EvidenceCliWorkflow(new EvidencePlanner(), inputAccess);

        var result = await InvokeCliAsync([.. route, "--policy", missingPolicy, "--output", output, .. selectors], workflow);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains(diagnostic, result.AllText, StringComparison.Ordinal);
        Assert.Equal(0, inputAccess.OpenCount);
        Assert.False(Directory.Exists(output));
    }

    private static async Task<CliRunResult> InvokeCliAsync(string[] arguments, EvidenceCliWorkflow? workflow = null)
    {
        using var console = new FakeInMemoryConsole();
        var previousExitCode = Environment.ExitCode;
        try
        {
            Environment.ExitCode = 0;
            await ProgramEntryPoint.RunAsync(arguments, options => options.CustomRegistrations.Add(services =>
            {
                services.AddSingleton<IConsole>(console);
                if (workflow is not null)
                {
                    services.AddSingleton(workflow);
                }

                services.AddTransient<EvidenceRunCommand>(provider => new EvidenceRunCommand(
                    provider.GetRequiredService<EvidenceCliWorkflow>(),
                    provider.GetRequiredService<CoverageEvidenceProducer>())
                {
                    StepSummaryPathResolver = static () => null,
                });
            }));

            return new CliRunResult(console.ReadOutputString(), console.ReadErrorString(), Environment.ExitCode);
        }
        finally
        {
            Environment.ExitCode = previousExitCode;
        }
    }

    private sealed record CliRunResult(string Output, string Error, int ExitCode)
    {
        public string AllText => Output + Environment.NewLine + Error;
    }

    private sealed class TrackingEvidenceInputFileAccess : IEvidenceInputFileAccess
    {
        public int OpenCount { get; private set; }

        public Stream OpenRead(string path)
        {
            OpenCount++;
            return File.OpenRead(path);
        }
    }

}
