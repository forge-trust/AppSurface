using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using ForgeTrust.AppSurface.Coverage.NativeInventory;
using ForgeTrust.AppSurface.Evidence.Validation;
using ForgeTrust.AppSurface.Testing;
using YamlDotNet.RepresentationModel;

namespace ForgeTrust.AppSurface.Aspire.Tests;

public sealed class RepositoryEvidenceWorkflowContractTests
{
    private const string AspireBundleInstallerCommand = "bash ./.github/scripts/setup-pinned-aspire-bundle.sh";
    private const string ExactSdkSelectorInvocation = "./.github/scripts/select-exact-coverage-sdk.ps1 "
        + "-ExpectedSdkVersion $env:COVERAGE_SDK_VERSION -CheckoutDirectory $env:GITHUB_WORKSPACE";
    private const string BuildLockedValidatorInvocation = "./.github/scripts/build-locked-validator.ps1";
    private const string EventHeadExpression = "${{ github.event_name == 'pull_request' && github.event.pull_request.head.sha || github.sha }}";
    private const string NativeCoverageCollectionRoot = "${{ steps.native-coverage-paths.outputs.collection-root }}";
    private const string NativeCoverageRouteImport = ". ./.github/scripts/native-coverage-route.ps1";
    private const string CoverageReuseFeed = "${{ steps.native-coverage-paths.outputs.reuse-feed }}";
    private const string CoverageReuseDiagnostics = "${{ steps.packed-reuse-diagnostics.outputs.path }}";
    private const string NativeNeutralFeed = "${{ steps.native-evidence-paths.outputs.neutral-feed }}";
    private const string NativeNeutralProof = "${{ steps.native-evidence-paths.outputs.neutral-proof }}";
    private const string NativeReuseProof = "${{ steps.reuse-package-proof.outputs.proof-path }}";

    private static readonly string[] ExpectedSharedCliSelectors =
    [
        "FullyQualifiedName~ForgeTrust.AppSurface.Cli.Tests.Evidence",
        "FullyQualifiedName~ForgeTrust.AppSurface.Cli.Tests.CoverageEvidence",
        "FullyQualifiedName~EvidenceTestProducerPlannerTests",
        "FullyQualifiedName~EvidenceArtifactFileValidationTests",
        "FullyQualifiedName~EvidenceRunTestProducerTests",
        "FullyQualifiedName~TestRunReconcilerTests",
        "FullyQualifiedName~DotnetCliTestRunSourceTests",
        "FullyQualifiedName~TestEvidenceProducerTests",
        "FullyQualifiedName~TestEvidenceProducerProcessTests",
        "FullyQualifiedName~VsTestRunnerProbeTests",
    ];

    private static readonly string[] ExpectedNativeCliOnlySelectors =
    [
        "FullyQualifiedName~CoverageFanInSolutionCoverageProducerTests",
        "FullyQualifiedName~CoverageFanInKeycloakCompilerSymbolHandoffTests",
        "FullyQualifiedName~CoverageArtifactMetadataDurabilityTests",
        "FullyQualifiedName~CoverageArtifactEnumerationDecisionTests",
    ];

    private static readonly string[] ExpectedNativeCoverageCliSelectors =
    [
        "FullyQualifiedName~CoverageRunArtifactReaderTests",
        "FullyQualifiedName~CoverageRunLogReplayTests",
        "FullyQualifiedName~CoverageRunOutputGuardSecurityTests",
        "FullyQualifiedName~CoverageGateTests",
        "FullyQualifiedName~CoverageArtifact",
        "FullyQualifiedName~CoverageStorageCommand",
        "FullyQualifiedName~CoverageRunProcessContractTests",
        "FullyQualifiedName~CoverageRunCollectorVersionPreflightTests",
        "FullyQualifiedName~CoverageFanIn",
    ];

    private static readonly string[] ExpectedNativeCoverageAspireSelectors =
    [
        "FullyQualifiedName~ForgeTrust.AppSurface.Aspire.Tests.EvidenceHost",
        "FullyQualifiedName~ForgeTrust.AppSurface.Aspire.Tests.EvidencePrepared",
        "FullyQualifiedName~ForgeTrust.AppSurface.Aspire.Tests.EvidenceProducerKeyMaterialExecution",
        "FullyQualifiedName~ForgeTrust.AppSurface.Aspire.Tests.EvidenceKeyMaterialFailure",
        "FullyQualifiedName~ForgeTrust.AppSurface.Aspire.Tests.EvidenceReusePackageProofTests",
        "FullyQualifiedName~ForgeTrust.AppSurface.Aspire.Tests.EvidencePackedReuseJourneyTests",
        "FullyQualifiedName~ForgeTrust.AppSurface.Aspire.Tests.NativeEvidenceProgramTests",
        "FullyQualifiedName~ForgeTrust.AppSurface.Aspire.Tests.EvidenceValidationCommandTests",
        "FullyQualifiedName~ForgeTrust.AppSurface.Aspire.Tests.EvidenceValidationOptionTests",
        "FullyQualifiedName~ForgeTrust.AppSurface.Aspire.Tests.PathPolicyCompilerContextTests",
        "FullyQualifiedName~ForgeTrust.AppSurface.Aspire.Tests.PathPolicyInfrastructureTests",
        "FullyQualifiedName~ForgeTrust.AppSurface.Aspire.Tests.PathPolicySemanticRuleTests",
        "FullyQualifiedName~ForgeTrust.AppSurface.Aspire.Tests.RepositoryGitChangesTests",
        "FullyQualifiedName~ForgeTrust.AppSurface.Aspire.Tests.RepositoryPathPolicyTests",
        $"FullyQualifiedName~{typeof(LocalEvidenceFingerprintEdgeTests).FullName}",
        $"FullyQualifiedName~{typeof(LocalEvidenceOutputTests).FullName}",
        $"FullyQualifiedName~{typeof(LocalEvidenceReuseDiagnosticsTests).FullName}",
        $"FullyQualifiedName~{typeof(LocalEvidenceReuseTests).FullName}",
        $"FullyQualifiedName~{typeof(LocalEvidenceSdkIdentityTests).FullName}",
        $"FullyQualifiedName~{typeof(LocalEvidenceWorkflowTests).FullName}",
        "FullyQualifiedName~ForgeTrust.AppSurface.Aspire.Tests.EvidenceCommandRunnerTests",
        "FullyQualifiedName~ForgeTrust.AppSurface.Aspire.Tests.RepositoryEvidenceWorkflowContractTests",
        "FullyQualifiedName~ForgeTrust.AppSurface.Aspire.Tests.RepositoryEvidenceWorkflowTests",
        "FullyQualifiedName~ForgeTrust.AppSurface.Aspire.Tests.RepositoryScopedCoverageRoutingTests",
        "FullyQualifiedName~ForgeTrust.AppSurface.Aspire.Tests.ScopedCoverageProducerTests",
        "FullyQualifiedName~ForgeTrust.AppSurface.Aspire.Tests.ScopedCoverageRoutesTests",
        "FullyQualifiedName~ForgeTrust.AppSurface.Aspire.Tests.PackageChecksProducerTests",
        "FullyQualifiedName~ForgeTrust.AppSurface.Aspire.Tests.NativeProducerCleanupTests",
        "FullyQualifiedName~ForgeTrust.AppSurface.Aspire.Tests.RepositoryCommandSettlementTests",
        "FullyQualifiedName~ForgeTrust.AppSurface.Aspire.Tests.ObservationCoverageSupplementTests",
    ];

    private static readonly string[] ExpectedDocsAndCachingSelectors =
    [
        "FullyQualifiedName~ForgeTrust.AppSurface.Caching.Tests.MemoTests",
        "FullyQualifiedName~AppSurfaceDocsHarvestShutdownTests",
        "FullyQualifiedName~AppSurfaceDocsSnapshotCommitTests",
        "FullyQualifiedName~AppSurfaceDocsInstancesTests",
        "FullyQualifiedName~AppSurfaceDocsHarvestCoordinatorTests",
        "FullyQualifiedName~AppSurfaceDocsHarvestProgressReporterTests",
        "FullyQualifiedName~DocAggregatorTests",
        "FullyQualifiedName~AppSurfaceDocsWebModuleTests",
        "FullyQualifiedName~AppSurfaceDocsHarvestFailurePreflightServiceTests",
        "FullyQualifiedName~RecommendationSnapshotTests",
    ];

    private readonly YamlMappingNode _workflow;
    private readonly YamlMappingNode _buildWorkflow;
    private readonly YamlMappingNode _packageWorkflow;

    public RepositoryEvidenceWorkflowContractTests()
    {
        var repository = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
        _workflow = LoadWorkflow(repository, "native-evidence-validation.yml");
        _buildWorkflow = LoadWorkflow(repository, "build.yml");
        _packageWorkflow = LoadWorkflow(repository, "package-gate.yml");
    }

    [Theory]
    [InlineData("code-quality.yml", "dotnet-format", "Build project")]
    [InlineData("package-gate.yml", "package-gate", "Run and verify scoped package evidence")]
    [InlineData("build.yml", "coverage-collection", "Verify Durable template release artifact transport")]
    [InlineData("package-artifacts.yml", "package-artifacts", "Verify package artifacts")]
    [InlineData("nuget-prerelease-publish.yml", "pack-and-verify", "Verify package artifacts")]
    [InlineData("nuget-stable-publish.yml", "pack-and-verify", "Verify package artifacts")]
    [InlineData("release-publish.yml", "publish-docs-archive", "Build AppSurface Docs exporter")]
    [InlineData("coverage-efficiency.yml", "capture-evidence", "Capture coverage efficiency evidence")]
    public void FullSolutionWorkersPrepareTheSdkPairedAspireBundleBeforeBuilding(string workflow, string job, string firstBuild)
    {
        var repository = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
        var document = LoadWorkflow(repository, workflow);
        var steps = document["jobs"].AsMapping()[job].AsMapping()["steps"].AsSequence();
        var prepare = FindStep(steps, "Prepare pinned Aspire CLI bundle");
        Assert.True(IndexOf(steps, prepare) < IndexOf(steps, FindStep(steps, firstBuild)));
        if (workflow == "release-publish.yml")
        {
            var taggedSource = FindStep(steps, "Checkout repository at tag");
            Assert.Equal("${{ needs.validate-release.outputs.tag_commit }}", taggedSource["with"].AsMapping()["ref"].AsScalar());
            Assert.True(IndexOf(steps, taggedSource) < IndexOf(steps, prepare));
        }
        else
            Assert.Equal(AspireBundleInstallerCommand, prepare["run"].AsScalar());
        Assert.False(prepare.Children.ContainsKey(new YamlScalarNode("continue-on-error")));
        if (workflow == "package-gate.yml")
            Assert.Equal("${{ steps.plan.outputs.requires_package_checks == 'true' }}", prepare["if"].AsScalar());
        if (workflow is "nuget-prerelease-publish.yml" or "nuget-stable-publish.yml")
            Assert.Equal(FindStep(steps, firstBuild)["if"].AsScalar(), prepare["if"].AsScalar());
    }

    [Theory]
    [InlineData("aspire-apphost", "AspireAppHostExample.csproj")]
    [InlineData("auth-aspire-keycloak-apphost", "AuthAspireKeycloakAppHost.csproj")]
    public void SharedAspireBundleInstallerMatchesAppHostSdkVersion(string example, string project)
    {
        var repository = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
        var appHost = XDocument.Load(TestPathUtils.PathUnder(repository, "examples", example, project));
        var version = (string)appHost.Descendants("Sdk").Single(sdk => (string?)sdk.Attribute("Name") == "Aspire.AppHost.Sdk").Attribute("Version")!;
        var installer = TestPathUtils.PathUnder(repository, ".github", "scripts", "setup-pinned-aspire-bundle.sh");
        Assert.Contains($"exec dnx --yes aspire.cli@{version} -- setup --install-path \"$HOME/.aspire\" --non-interactive",
            File.ReadAllLines(installer));
    }

    [Fact]
    public void EveryDotnetWorkerInstallsThePinnedSdkOutsideThePreinstalledToolchain()
    {
        var repository = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
        using var global = JsonDocument.Parse(File.ReadAllText(TestPathUtils.PathUnder(repository, "global.json")));
        var sdk = global.RootElement.GetProperty("sdk");
        var pinnedSdk = sdk.GetProperty("version").GetString();
        Assert.Equal("10.0.405", pinnedSdk);
        Assert.Equal(ObservationCoverageSupplement.RequiredSdk, pinnedSdk);
        // Local builds may use a newer .NET 10 SDK; each worker below still installs only the exact version.
        Assert.Equal("latestFeature", sdk.GetProperty("rollForward").GetString());
        Assert.False(sdk.GetProperty("allowPrerelease").GetBoolean());

        var setups = 0;
        foreach (var path in Directory.EnumerateFiles(TestPathUtils.PathUnder(repository, ".github", "workflows"), "*.yml"))
        {
            var workflowName = Path.GetFileName(path);
            var workflow = LoadWorkflow(repository, workflowName);
            foreach (var (jobId, jobNode) in workflow["jobs"].AsMapping().Children)
            {
                var job = jobNode.AsMapping();
                if (!job.Children.TryGetValue(new YamlScalarNode("steps"), out var steps))
                    continue;
                foreach (var step in steps.AsSequence().Children.Cast<YamlMappingNode>())
                {
                    if (!step.Children.TryGetValue(new YamlScalarNode("uses"), out var uses) ||
                        !uses.AsScalar().StartsWith("actions/setup-dotnet@", StringComparison.Ordinal))
                        continue;
                    setups++;
                    var inputs = step["with"].AsMapping();
                    Assert.Equal("${{ runner.temp }}/appsurface-dotnet", step["env"].AsMapping()["DOTNET_INSTALL_DIR"].AsScalar());
                    var binding = inputs["dotnet-version"].AsScalar().Trim();
                    // The #780 study replays a frozen checkout. Its receipt records the SDK used by both arms.
                    var expectedSdk = (workflowName, jobId.AsScalar()) switch
                    {
                        ("evidence-profile-replay.yml", "package-gate") or
                        ("evidence-profile-study.yml", "seed") or
                        ("evidence-profile-study-arm.yml", "sample") => "10.0.402",
                        _ => pinnedSdk
                    };
                    Assert.Equal(expectedSdk, ResolveWorkerSdk(repository, workflowName, workflow, jobId.AsScalar(), step, binding));
                }
            }
        }
        Assert.True(setups > 0);
    }

    [Theory]
    [InlineData("untimed")]
    [InlineData("pairs")]
    [InlineData("first")]
    [InlineData("second")]
    public void StudySdkContractRejectsMiswiredInputs(string jobId)
    {
        var repository = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
        var study = LoadWorkflow(repository, "evidence-profile-study.yml");
        var pair = LoadWorkflow(repository, "evidence-profile-study-pair.yml");
        var arm = LoadWorkflow(repository, "evidence-profile-study-arm.yml");
        var workflow = jobId is "untimed" or "pairs" ? study : pair;
        var inputs = workflow["jobs"].AsMapping()[jobId].AsMapping()["with"].AsMapping();
        inputs.Children[new YamlScalarNode("sdk-version")] = new YamlScalarNode("${{ inputs.node-version }}");

        Assert.Throws<Xunit.Sdk.EqualException>(() => AssertStudySdkForwarding(study, pair, arm));
    }

    private static string? ResolveWorkerSdk(
        string repository, string workflowName, YamlMappingNode workflow, string jobId, YamlMappingNode setup, string binding)
    {
        if (binding == "${{ env.COVERAGE_SDK_VERSION }}")
            return workflow["env"].AsMapping()["COVERAGE_SDK_VERSION"].AsScalar();

        switch (workflowName, jobId, binding)
        {
            case ("evidence-profile-study.yml", "seed", "${{ steps.config.outputs.sdk }}"):
                AssertStudySdkSeed(workflow, setup);
                break;
            case ("evidence-profile-study-arm.yml", "sample", "${{ inputs.sdk-version }}"):
                AssertStudySdkForwarding(
                    LoadWorkflow(repository, "evidence-profile-study.yml"),
                    LoadWorkflow(repository, "evidence-profile-study-pair.yml"),
                    workflow);
                break;
            default:
                return binding;
        }

        using var definition = JsonDocument.Parse(File.ReadAllText(
            TestPathUtils.PathUnder(repository, ".github", "studies", "issue-780", "definition.json")));
        return definition.RootElement.GetProperty("runner").GetProperty("sdk").GetString();
    }

    private static void AssertStudySdkSeed(YamlMappingNode study, YamlMappingNode setup)
    {
        var seed = study["jobs"].AsMapping()["seed"].AsMapping();
        Assert.Equal("${{ steps.config.outputs.sdk }}", seed["outputs"].AsMapping()["sdk"].AsScalar());
        var steps = seed["steps"].AsSequence();
        var configure = FindStep(steps, "Prepare study configuration");
        Assert.Equal("config", configure["id"].AsScalar());
        Assert.Equal("control/.github/studies/issue-780/arm.sh configure", configure["run"].AsScalar());
        Assert.True(IndexOf(steps, configure) < IndexOf(steps, setup));
    }

    [Fact]
    public void StudySeedChecksTimingWithFixtureHistoryBeforeUploadingTheWarmArchive()
    {
        var repository = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
        var study = LoadWorkflow(repository, "evidence-profile-study.yml");
        var steps = study["jobs"].AsMapping()["seed"].AsMapping()["steps"].AsSequence();
        var fixture = FindStep(steps, "Checkout pinned fixture");
        var inputs = fixture["with"].AsMapping();
        Assert.Equal("${{ steps.config.outputs.fixture }}", inputs["ref"].AsScalar());
        Assert.Equal("0", inputs["fetch-depth"].AsScalar());

        var freeze = FindStep(steps, "Freeze prewarmed restore cache");
        var smoke = FindStep(steps, "Verify timing instrumentation contract");
        var upload = FindStep(steps, "Upload warm input");
        Assert.Equal("bash control/.github/studies/issue-780/verify-timing.sh subject", smoke["run"].AsScalar());
        Assert.True(IndexOf(steps, fixture) < IndexOf(steps, freeze));
        Assert.True(IndexOf(steps, freeze) < IndexOf(steps, smoke));
        Assert.True(IndexOf(steps, smoke) < IndexOf(steps, upload));
    }

    private static void AssertStudySdkForwarding(YamlMappingNode study, YamlMappingNode pair, YamlMappingNode arm)
    {
        var studyJobs = study["jobs"].AsMapping();
        Assert.Equal("${{ steps.config.outputs.sdk }}", studyJobs["seed"].AsMapping()["outputs"].AsMapping()["sdk"].AsScalar());
        var untimed = studyJobs["untimed"].AsMapping();
        Assert.Equal("seed", untimed["needs"].AsScalar());
        AssertStudySdkBinding(untimed, "evidence-profile-study-arm.yml", "${{ needs.seed.outputs.sdk }}");
        var pairs = studyJobs["pairs"].AsMapping();
        Assert.Contains(pairs["needs"].AsSequence().Children, dependency => dependency.AsScalar() == "seed");
        AssertStudySdkBinding(pairs, "evidence-profile-study-pair.yml", "${{ needs.seed.outputs.sdk }}");

        AssertRequiredSdkInput(pair);
        AssertRequiredSdkInput(arm);
        var pairJobs = pair["jobs"].AsMapping();
        foreach (var job in new[] { "first", "second" })
            AssertStudySdkBinding(pairJobs[job].AsMapping(), "evidence-profile-study-arm.yml", "${{ inputs.sdk-version }}");
    }

    private static void AssertRequiredSdkInput(YamlMappingNode workflow)
    {
        var inputs = workflow["on"].AsMapping()["workflow_call"].AsMapping()["inputs"].AsMapping();
        var input = inputs["sdk-version"].AsMapping();
        Assert.Equal("true", input["required"].AsScalar());
        Assert.Equal("string", input["type"].AsScalar());
    }

    private static void AssertStudySdkBinding(YamlMappingNode job, string workflow, string binding)
    {
        Assert.Equal($"./.github/workflows/{workflow}", job["uses"].AsScalar());
        Assert.Equal(binding, job["with"].AsMapping()["sdk-version"].AsScalar());
    }

    [Fact]
    public void BuildJobsUseTheSharedExactSdkSelector()
    {
        var jobs = _buildWorkflow["jobs"].AsMapping();
        var expectedJobNames = new[]
        {
            "build",
            "coverage-cli-candidate",
            "coverage-collection",
            "coverage-evidence-plan",
            "coverage-security-platform",
            "packed-durable-consumers",
            "path-policy",
            "path-policy-base",
            "path-policy-head",
            "path-policy-route",
        };
        var selections = jobs.Children
            .Where(job => job.Value.AsMapping().Children.ContainsKey(new YamlScalarNode("steps")))
            .SelectMany(job => job.Value.AsMapping()["steps"].AsSequence().Children.Cast<YamlMappingNode>()
                .Where(step => step.Children.TryGetValue(new YamlScalarNode("name"), out var name)
                    && name.AsScalar() == "Select exact coverage SDK")
                .Select(step => (Job: job.Key.AsScalar(), Step: step)))
            .OrderBy(selection => selection.Job, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(expectedJobNames, selections.Select(selection => selection.Job));
        foreach (var (job, step) in selections)
        {
            Assert.Equal("pwsh", step["shell"].AsScalar());
            var diagnostic = job switch
            {
                "path-policy" or "path-policy-base" or "path-policy-head" or "path-policy-route" => " -FailureMessage \"Path-policy SDK selection failed\"",
                "coverage-evidence-plan" => " -FailureMessage \"Coverage planning SDK selection failed\"",
                _ => "",
            };
            Assert.Equal(ExactSdkSelectorInvocation + diagnostic, step["run"].AsScalar());
        }

        var repository = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
        var selectorScript = File.ReadAllText(TestPathUtils.PathUnder(
            repository, ".github", "scripts", "select-exact-coverage-sdk.ps1"));
        Assert.Contains("Split-Path -Parent", selectorScript, StringComparison.Ordinal);
        Assert.Contains("'global.json'", selectorScript, StringComparison.Ordinal);
        Assert.Contains("rollForward = 'disable'", selectorScript, StringComparison.Ordinal);
        Assert.Contains("dotnet --version", selectorScript, StringComparison.Ordinal);
        Assert.Contains("throw $FailureMessage", selectorScript, StringComparison.Ordinal);
    }

    [Fact]
    public void NativeCoveragePreparesPackedReuseFeedAfterLockedRestoreAndBeforeCollection()
    {
        var job = _buildWorkflow["jobs"].AsMapping()["coverage-security-platform"].AsMapping();
        var securitySteps = job["steps"].AsSequence();
        var restoreStep = FindStep(securitySteps, "Restore selected native coverage tests (locked)");
        var preparationStep = FindStep(securitySteps, "Prepare packed reuse journey feed");
        Assert.DoesNotContain(new YamlScalarNode("if"), restoreStep.Children.Keys);
        Assert.Equal("${{ !matrix.keycloak }}", preparationStep["if"].AsScalar());
        Assert.True(IndexOf(securitySteps, restoreStep) < IndexOf(securitySteps, preparationStep));
        Assert.Equal(CoverageReuseFeed, preparationStep["env"].AsMapping()["APPSURFACE_PACKED_JOURNEY_FEED"].AsScalar());
        var prepare = preparationStep["run"].AsScalar();
        Assert.Contains("pack-candidate-feed --mode reuse", prepare);
        Assert.Contains("--output $env:APPSURFACE_PACKED_JOURNEY_FEED", prepare);
        Assert.Contains("--source-commit $env:COVERAGE_SOURCE_COMMIT", prepare);
        Assert.Contains("--no-restore true", prepare);
        const string publishFeed = "APPSURFACE_PACKED_JOURNEY_FEED=$env:APPSURFACE_PACKED_JOURNEY_FEED";
        Assert.Contains(publishFeed, prepare);
        Assert.Contains("APPSURFACE_PACKED_JOURNEY_VERSION=$env:COVERAGE_CLI_CANDIDATE_VERSION", prepare);
        const string checkExit = "if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }";
        Assert.Contains(checkExit, prepare);
        Assert.True(prepare.IndexOf(checkExit, StringComparison.Ordinal) < prepare.IndexOf(publishFeed, StringComparison.Ordinal));
        var collectorStep = FindStep(securitySteps, "Run coverage security contracts");
        Assert.True(IndexOf(securitySteps, preparationStep) < IndexOf(securitySteps, collectorStep));
    }

    [Fact]
    public void NativeScratchSelectionPrecedesPathSetup()
    {
        var native = NativeJob["steps"].AsSequence();
        var coverage = _buildWorkflow["jobs"].AsMapping()["coverage-security-platform"].AsMapping()["steps"].AsSequence();
        const string selector = "./.github/scripts/select-native-evidence-scratch.ps1";
        foreach (var (steps, checkout, work) in new[]
        {
            (native, "Checkout event source commit and full history", "Define native evidence paths"),
            (coverage, "Checkout code", "Define native coverage paths")
        })
        {
            var selection = FindStep(steps, "Select native evidence scratch");
            Assert.Equal("native-scratch", selection["id"].AsScalar());
            Assert.Equal("pwsh", selection["shell"].AsScalar());
            Assert.Equal(selector, selection["run"].AsScalar());
            Assert.True(IndexOf(steps, FindStep(steps, checkout)) < IndexOf(steps, selection));
            Assert.True(IndexOf(steps, selection) < IndexOf(steps, FindStep(steps, work)));
        }

        Assert.Contains("'--scratch-parent', $env:APPSURFACE_NATIVE_SCRATCH",
            FindStep(native, "Run selected evidence producers")["run"].AsScalar());
    }

    [Fact]
    public void NativeCoverageDiagnosticsUsePublishedPaths()
    {
        var coverage = _buildWorkflow["jobs"].AsMapping()["coverage-security-platform"].AsMapping()["steps"].AsSequence();
        var paths = FindStep(coverage, "Define native coverage paths");
        Assert.Equal("native-coverage-paths", paths["id"].AsScalar());
        Assert.Equal("pwsh", paths["shell"].AsScalar());
        var pathCommand = paths["run"].AsScalar();
        Assert.Contains("$collectionRoot = Join-Path $env:APPSURFACE_NATIVE_SCRATCH 'coverage-native-results'", pathCommand);
        Assert.Contains("$captureName = \"coverage-native-$env:COVERAGE_NATIVE_PRODUCER-$env:COVERAGE_RUN_ID-$env:COVERAGE_RUN_ATTEMPT\"", pathCommand);
        Assert.Contains("$capturePath = Join-Path $env:APPSURFACE_NATIVE_SCRATCH $captureName", pathCommand);
        Assert.Contains("$reuseFeed = Join-Path $env:APPSURFACE_NATIVE_SCRATCH 'packed-reuse-journey-feed'", pathCommand);
        Assert.Contains("\"collection-root=$collectionRoot\"", pathCommand);
        Assert.Contains("\"capture-path=$capturePath\"", pathCommand);
        Assert.Contains("\"reuse-feed=$reuseFeed\"", pathCommand);
        Assert.Contains("| Add-Content -LiteralPath $env:GITHUB_OUTPUT", pathCommand);

        var collector = FindStep(coverage, "Run coverage security contracts");
        Assert.True(IndexOf(coverage, paths) < IndexOf(coverage, FindStep(coverage, "Prepare packed reuse journey feed")));
        var collectorEnvironment = collector["env"].AsMapping();
        Assert.Equal(CoverageReuseDiagnostics, collectorEnvironment["APPSURFACE_PACKED_JOURNEY_DIAGNOSTICS"].AsScalar());
        var packedDiagnostics = FindStep(coverage, "Create packed reuse diagnostics directory");
        Assert.Equal("packed-reuse-diagnostics", packedDiagnostics["id"].AsScalar());
        Assert.Contains("& ./.github/scripts/new-packed-reuse-root.ps1", packedDiagnostics["run"].AsScalar(), StringComparison.Ordinal);
        Assert.Contains("Add-Content -LiteralPath $env:GITHUB_OUTPUT -Value \"path=$root\"", packedDiagnostics["run"].AsScalar(), StringComparison.Ordinal);
        Assert.True(IndexOf(coverage, packedDiagnostics) < IndexOf(coverage, collector));

        var coverageUpload = FindStep(coverage, "Upload coverage security diagnostics");
        Assert.Equal("${{ always() && !matrix.keycloak && steps.native-coverage-paths.outcome == 'success' }}", coverageUpload["if"].AsScalar());
        Assert.Equal("actions/upload-artifact@043fb46d1a93c77aae656e7c1c64a875d1fc6a0a", coverageUpload["uses"].AsScalar());
        var uploadWith = coverageUpload["with"].AsMapping();
        Assert.Equal("coverage-security-diagnostics-${{ matrix.producerId }}", uploadWith["name"].AsScalar());
        Assert.Equal(new[]
        {
            NativeCoverageCollectionRoot,
            CoverageReuseFeed + "/pack-logs/pack-*.log"
        }, uploadWith["path"].AsScalar().Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.Equal("warn", uploadWith["if-no-files-found"].AsScalar());
        Assert.Equal("7", uploadWith["retention-days"].AsScalar());

        var packedUpload = FindStep(coverage, "Upload packed reuse journey diagnostics");
        Assert.Equal("${{ always() && steps.packed-reuse-diagnostics.outputs.path != '' }}", packedUpload["if"].AsScalar());
        var packedUploadWith = packedUpload["with"].AsMapping();
        var packedPaths = packedUploadWith["path"].AsScalar()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(new[]
        {
            CoverageReuseDiagnostics + "/**/pack-*.log",
            CoverageReuseDiagnostics + "/**/source.log",
            CoverageReuseDiagnostics + "/**/proof/proof.json",
            CoverageReuseDiagnostics + "/**/proof/*.log",
            CoverageReuseDiagnostics + "/**/proof/packed-progress.jsonl",
            CoverageReuseDiagnostics + "/**/fixture-progress.jsonl"
        }, packedPaths);
        Assert.Equal("7", packedUploadWith["retention-days"].AsScalar());
    }

    [Fact]
    public void NativeEvidenceDiagnosticsUsePublishedPaths()
    {
        var steps = NativeJob["steps"].AsSequence();
        var paths = FindStep(steps, "Define native evidence paths");
        Assert.Equal("native-evidence-paths", paths["id"].AsScalar());
        Assert.Equal("pwsh", paths["shell"].AsScalar());
        Assert.True(IndexOf(steps, paths) < IndexOf(steps, FindStep(steps, "Collect event-bound changed paths")));
        Assert.True(IndexOf(steps, paths) < IndexOf(steps, FindStep(steps, "Prepare shared neutral package feed")));
        var pathCommand = paths["run"].AsScalar();
        Assert.Contains("$evidenceRoot = Join-Path $env:APPSURFACE_NATIVE_SCRATCH 'evidence'", pathCommand);
        Assert.Contains("$neutralFeed = Join-Path $env:APPSURFACE_NATIVE_SCRATCH 'native-coverage-library-feed'", pathCommand);
        Assert.Contains("$neutralProof = Join-Path $env:APPSURFACE_NATIVE_SCRATCH 'native-coverage-library-proof'", pathCommand);
        Assert.Contains("\"EVIDENCE_ROOT=$evidenceRoot\" | Out-File -FilePath $env:GITHUB_ENV", pathCommand);
        Assert.Contains("\"evidence-root=$evidenceRoot\"", pathCommand);
        Assert.Contains("\"neutral-feed=$neutralFeed\"", pathCommand);
        Assert.Contains("\"neutral-proof=$neutralProof\"", pathCommand);
        Assert.Contains("| Add-Content -LiteralPath $env:GITHUB_OUTPUT", pathCommand);

        var upload = FindStep(steps, "Preserve evidence inputs, plan, proof, and artifacts");
        Assert.Equal("${{ always() && steps.native-evidence-paths.outcome == 'success' }}", upload["if"].AsScalar());
        var uploadWith = upload["with"].AsMapping();
        Assert.Equal(new[]
        {
            "${{ steps.native-evidence-paths.outputs.evidence-root }}/",
            NativeNeutralFeed + "/pack-logs/pack-*.log",
            NativeNeutralProof + "/proof.json",
            NativeNeutralProof + "/*.log",
            NativeNeutralProof + "/direct/runs/**",
            NativeNeutralProof + "/published-proof/runs/**"
        }, uploadWith["path"].AsScalar().Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.Equal("warn", uploadWith["if-no-files-found"].AsScalar());
        Assert.Equal("7", uploadWith["retention-days"].AsScalar());
    }

    [Fact]
    public void NativeCollectorFilterMatchesTheOrderedSelectorPolicy()
    {
        var repository = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
        var job = _buildWorkflow["jobs"].AsMapping()["coverage-security-platform"].AsMapping();
        var securitySteps = job["steps"].AsSequence();
        var collectorStep = FindStep(securitySteps, "Run coverage security contracts");
        var collector = collectorStep["run"].AsScalar();
        var inventory = ReadSelectorInventory(repository);
        var selectors = inventory.Where(entry => entry.Scope is "native" or "shared-cli")
            .Select(entry => entry.Selector).ToArray();
        var expected = ExpectedNativeCoverageCliSelectors
            .Concat(ExpectedSharedCliSelectors.Take(2))
            .Concat(ExpectedNativeCoverageAspireSelectors)
            .Concat(ExpectedSharedCliSelectors.Skip(2))
            .Concat(ExpectedDocsAndCachingSelectors)
            .ToArray();

        Assert.Equal(expected, selectors);
        var lockedRestoreStep = FindStep(securitySteps, "Restore selected native coverage tests (locked)");
        var lockedRestore = lockedRestoreStep["run"].AsScalar();
        const string loadProjects = "$projects = @(ConvertFrom-Json -AsHashtable $env:COVERAGE_TEST_PROJECTS)";
        Assert.Contains(loadProjects, lockedRestore);
        Assert.Contains("foreach ($project in $projects)", lockedRestore);
        Assert.Contains("dotnet restore $project --locked-mode", lockedRestore);
        Assert.Equal("${{ toJSON(matrix.testProjects) }}",
            lockedRestoreStep["env"].AsMapping()["COVERAGE_TEST_PROJECTS"].AsScalar());
        Assert.DoesNotContain(new YamlScalarNode("if"), lockedRestoreStep.Children.Keys);
        var collectorEnvironment = collectorStep["env"].AsMapping();
        Assert.Contains(loadProjects, collector);
        Assert.Equal("${{ toJSON(matrix.testProjects) }}", collectorEnvironment["COVERAGE_TEST_PROJECTS"].AsScalar());
        Assert.Equal("${{ matrix.filter }}", collectorEnvironment["COVERAGE_TEST_FILTER"].AsScalar());
        Assert.Contains("$filter = $env:COVERAGE_TEST_FILTER", collector, StringComparison.Ordinal);
        Assert.DoesNotContain("--print-test-filter native", collector, StringComparison.Ordinal);
        Assert.DoesNotContain("native-coverage-test-projects.txt", collector, StringComparison.Ordinal);
        Assert.Equal(NativeCoverageCollectionRoot, collectorEnvironment["COVERAGE_NATIVE_COLLECTION_ROOT"].AsScalar());
        Assert.Contains("'--output', $env:COVERAGE_NATIVE_COLLECTION_ROOT", collector);
        var captureStep = FindStep(securitySteps, "Attest successful native coverage evidence");
        Assert.True(IndexOf(securitySteps, collectorStep) < IndexOf(securitySteps, captureStep));
        var capture = captureStep["run"].AsScalar();
        Assert.Equal(NativeCoverageCollectionRoot, captureStep["env"].AsMapping()["COVERAGE_NATIVE_COLLECTION_ROOT"].AsScalar());
        Assert.Contains("$collectionArguments = @('--collection-root', $env:COVERAGE_NATIVE_COLLECTION_ROOT)", capture);
        Assert.Contains("-CollectionArguments $collectionArguments", capture);
    }

    [Fact]
    public void NativeCliSelectorCompositionIncludesTheSharedAndLaneSpecificTests()
    {
        var repository = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
        var inventory = ReadSelectorInventory(repository);
        var sharedSelectors = inventory.Where(entry => entry.Scope == "shared-cli")
            .Select(entry => entry.Selector).ToArray();
        Assert.Equal(ExpectedSharedCliSelectors, sharedSelectors);
        var lifecycle = FindStep(NativeJob["steps"].AsSequence(), "Test native lifecycle contracts for selected producers")["run"].AsScalar();
        var exclusiveSelectors = inventory.Where(entry => entry.Scope == "lifecycle-cli")
            .Select(entry => entry.Selector).ToArray();
        var composedSelectors = inventory.Where(entry => entry.Scope is "lifecycle-cli" or "shared-cli")
            .Select(entry => entry.Selector).ToArray();

        Assert.Equal(ExpectedNativeCliOnlySelectors, exclusiveSelectors);
        Assert.Equal(ExpectedNativeCliOnlySelectors.Concat(ExpectedSharedCliSelectors), composedSelectors);
        Assert.Contains("dotnet restore $dogfoodProject --locked-mode", lifecycle);
        Assert.Contains("dotnet build $dogfoodProject --configuration Release --no-restore", lifecycle);
        Assert.Contains("$cliFilter = & dotnet $dogfood --print-test-filter lifecycle-cli", lifecycle);
        Assert.Contains("dotnet test Cli/ForgeTrust.AppSurface.Cli.Tests/ForgeTrust.AppSurface.Cli.Tests.csproj", lifecycle);
        Assert.Contains("--filter $cliFilter", lifecycle);
        Assert.Contains("if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }", lifecycle);
    }

    [Fact]
    public void NativeLanesRetainBothSuitesWithTheirBoundedExecutionAllowances()
    {
        AssertRunnerTimeouts(NativeJob, ("ubuntu-latest", "25"), ("windows-latest", "45"), ("macos-latest", "45"));
        var command = FindStep(NativeJob["steps"].AsSequence(), "Test native lifecycle contracts for selected producers")["run"].AsScalar();
        Assert.Contains("dotnet test Aspire/ForgeTrust.AppSurface.Aspire.Tests/ForgeTrust.AppSurface.Aspire.Tests.csproj", command);
        Assert.Contains("dotnet test Cli/ForgeTrust.AppSurface.Cli.Tests/ForgeTrust.AppSurface.Cli.Tests.csproj", command);
    }

    [Fact]
    public void NativeProducerInventoryIsClosedAndAddsExactlyTheTwoKeycloakArm64Lanes()
    {
        var baseline = NativeCoverageProducerInventory.Create(false);
        var keycloak = NativeCoverageProducerInventory.Create(true);

        Assert.Equal(3, baseline.Count);
        Assert.Equal(["linux", "windows", "darwin"], baseline.Select(producer => producer.Id));
        Assert.Equal(5, keycloak.Count);
        Assert.Equal(["linux", "windows", "darwin", "darwin-arm64-keycloak", "linux-arm64-keycloak"],
            keycloak.Select(producer => producer.Id));
        Assert.All(keycloak.Where(producer => producer.Keycloak), producer =>
        {
            Assert.Equal("Arm64", producer.OsArchitecture);
            Assert.Equal("Arm64", producer.ProcessArchitecture);
            Assert.NotEmpty(producer.Filter);
        });
        Assert.Equal(
            [NativeCoverageProducerInventory.KeycloakAdapterTestProject, NativeCoverageProducerInventory.KeycloakCoreTestProject],
            keycloak.Single(producer => producer.Id == "darwin-arm64-keycloak").TestProjects);
        Assert.Equal(
            "FullyQualifiedName~ForgeTrust.AppSurface.Auth.Aspire.Keycloak.Tests|FullyQualifiedName~ForgeTrust.AppSurface.Auth.Keycloak.Tests",
            keycloak.Single(producer => producer.Id == "darwin-arm64-keycloak").Filter);
        Assert.Equal([NativeCoverageProducerInventory.KeycloakAdapterTestProject],
            keycloak.Single(producer => producer.Id == "linux-arm64-keycloak").TestProjects);
        Assert.Equal("FullyQualifiedName~AppSurfaceKeycloakLinuxArm64WorkerTests",
            keycloak.Single(producer => producer.Id == "linux-arm64-keycloak").Filter);

        using var serialized = JsonDocument.Parse(NativeCoverageProducerInventory.SerializeWorkflowInventory(true));
        Assert.Equal(5, serialized.RootElement.GetProperty("cardinality").GetInt32());
        var namespaces = serialized.RootElement.GetProperty("keycloakFailureSummaryNamespaces");
        Assert.Equal(2, namespaces.EnumerateObject().Count());
        Assert.Equal(["ForgeTrust.AppSurface.Auth.Aspire.Keycloak.Tests"],
            namespaces.GetProperty(NativeCoverageProducerInventory.KeycloakAdapterTestProject)
                .EnumerateArray().Select(value => value.GetString()));
        Assert.Equal(["ForgeTrust.AppSurface.Auth.Keycloak.Tests", "ForgeTrust.AppSurface.Auth.Keycloak.Tests.Tests"],
            namespaces.GetProperty(NativeCoverageProducerInventory.KeycloakCoreTestProject)
                .EnumerateArray().Select(value => value.GetString()));
        var matrix = serialized.RootElement.GetProperty("matrix").GetProperty("include").EnumerateArray().ToArray();
        var reused = Assert.Single(keycloak, producer => producer.ReusesSolutionCollection);
        Assert.Equal("linux", reused.Id);
        Assert.Equal("solution", reused.Filter);
        var matrixProducers = keycloak.Where(producer => !producer.ReusesSolutionCollection).ToArray();
        Assert.Equal(matrixProducers.Length, matrix.Length);
        for (var index = 0; index < matrixProducers.Length; index++)
        {
            Assert.Equal(matrixProducers[index].Id, matrix[index].GetProperty("producerId").GetString());
            Assert.Equal(matrixProducers[index].Runner, matrix[index].GetProperty("runner").GetString());
            Assert.Equal(matrixProducers[index].TestProjects,
                matrix[index].GetProperty("testProjects").EnumerateArray().Select(project => project.GetString()));
            Assert.Equal(matrixProducers[index].Filter, matrix[index].GetProperty("filter").GetString());
            Assert.Equal(matrixProducers[index].Keycloak, matrix[index].GetProperty("keycloak").GetBoolean());
        }
    }

    [Theory]
    [InlineData(false, "coverlet-collector-cobertura-v1")]
    [InlineData(true, "coverlet-collector-cobertura-async-v1")]
    public void NativeProducerInventoryDeclaresTheV3QualificationPins(bool includeKeycloak, string expectedProfile)
    {
        using var inventory = JsonDocument.Parse(NativeCoverageProducerInventory.SerializeWorkflowInventory(includeKeycloak));
        Assert.Equal(expectedProfile, inventory.RootElement.GetProperty("reportProfileId").GetString());
        var collector = inventory.RootElement.GetProperty("collector");
        Assert.Equal(NativeCoverageProducerInventory.V3CollectorPackageId, collector.GetProperty("packageId").GetString());
        Assert.Equal(NativeCoverageProducerInventory.V3CollectorPackageVersion, collector.GetProperty("version").GetString());
        Assert.Equal(NativeCoverageProducerInventory.V3AccountingScopeId,
            inventory.RootElement.GetProperty("accountingScopeId").GetString());
    }

    [Fact]
    public void ValidationBuildPrecedesEventBoundCollection()
    {
        var steps = NativeJob["steps"].AsSequence();
        var build = FindStep(steps, "Restore and build native validation");
        var collect = FindStep(steps, "Collect event-bound changed paths");

        Assert.True(IndexOf(steps, build) < IndexOf(steps, collect));
        Assert.Equal(BuildLockedValidatorInvocation, build["run"].AsScalar());
        Assert.Contains("steps.build.outcome == 'success'", collect["if"].AsScalar());
        var command = collect["run"].AsScalar();
        Assert.Contains(" collect --repository ", command);
        Assert.Contains("--repository $env:GITHUB_WORKSPACE", command);
        Assert.Contains("--event-file $env:GITHUB_EVENT_PATH", command);
        Assert.Contains("--event-name $env:GITHUB_EVENT_NAME", command);
        Assert.Contains("--workflow-sha $env:GITHUB_SHA", command);
        Assert.Contains("source-state.json", command);
        Assert.Contains("$sourceState.headCommit", command);
    }

    [Fact]
    public void LockedValidatorBuildIsSharedAcrossAllSixWorkflowSites()
    {
        var buildJobs = _buildWorkflow["jobs"].AsMapping();
        var coverageCollectionSteps = buildJobs["coverage-collection"].AsMapping()["steps"].AsSequence();
        var buildSites = new[]
        {
            FindStep(buildJobs["path-policy-route"].AsMapping()["steps"].AsSequence(), "Restore and build validator"),
            FindStep(buildJobs["coverage-evidence-plan"].AsMapping()["steps"].AsSequence(), "Build validation tool"),
            FindStep(coverageCollectionSteps, "Build validation tool"),
            FindStep(buildJobs["build"].AsMapping()["steps"].AsSequence(), "Build validation tool"),
            FindStep(NativeJob["steps"].AsSequence(), "Restore and build native validation"),
            FindStep(_packageWorkflow["jobs"].AsMapping()["package-gate"].AsMapping()["steps"].AsSequence(), "Build repository validation tool"),
        };

        Assert.All(buildSites, step =>
        {
            Assert.Equal("pwsh", step["shell"].AsScalar());
            Assert.Equal(BuildLockedValidatorInvocation, step["run"].AsScalar());
        });
        Assert.Equal(
            FindStep(coverageCollectionSteps, "Collect solution coverage")["if"].AsScalar(),
            buildSites[2]["if"].AsScalar());

        var repository = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
        var script = File.ReadAllText(TestPathUtils.PathUnder(repository, ".github", "scripts", "build-locked-validator.ps1"));
        const string restore = "dotnet restore $project --locked-mode";
        const string build = "dotnet build $project --configuration Release --no-restore";
        const string targetPathQuery = "dotnet msbuild $project -property:Configuration=Release -getProperty:TargetPath -nologo";
        Assert.Contains(restore, script, StringComparison.Ordinal);
        Assert.True(script.IndexOf(restore, StringComparison.Ordinal) < script.IndexOf(build, StringComparison.Ordinal));
        Assert.Contains("$restoreExitCode = $LASTEXITCODE", script, StringComparison.Ordinal);
        Assert.Contains("exit $restoreExitCode", script, StringComparison.Ordinal);
        Assert.Contains("$buildExitCode = $LASTEXITCODE", script, StringComparison.Ordinal);
        Assert.Contains("exit $buildExitCode", script, StringComparison.Ordinal);
        Assert.Contains(targetPathQuery, script, StringComparison.Ordinal);
        Assert.True(script.IndexOf(build, StringComparison.Ordinal) < script.IndexOf(targetPathQuery, StringComparison.Ordinal));
        Assert.Contains("$targetPathExitCode = $LASTEXITCODE", script, StringComparison.Ordinal);
        Assert.Contains("exit $targetPathExitCode", script, StringComparison.Ordinal);
        Assert.Contains("Test-Path -LiteralPath $validatorPath -PathType Leaf", script, StringComparison.Ordinal);
        Assert.DoesNotContain("net10.0", script, StringComparison.Ordinal);
        Assert.Contains("$project = Join-Path $env:GITHUB_WORKSPACE", script, StringComparison.Ordinal);
        Assert.Contains("$env:GITHUB_WORKSPACE", script, StringComparison.Ordinal);
        Assert.Contains("$env:GITHUB_ENV", script, StringComparison.Ordinal);
        Assert.Contains("VALIDATOR_DLL=$validatorPath", script, StringComparison.Ordinal);

        foreach (var workflow in new[] { "build.yml", "native-evidence-validation.yml", "package-gate.yml" })
        {
            var path = TestPathUtils.PathUnder(repository, ".github", "workflows", workflow);
            var source = File.ReadAllText(path);
            Assert.DoesNotContain("ForgeTrust.AppSurface.Evidence.Validation.dll", source, StringComparison.Ordinal);
            Assert.Contains("VALIDATOR_DLL", source, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void PullRequestsCheckOutTheExactEventHeadWithFullHistory()
    {
        var checkout = FindStep(NativeJob["steps"].AsSequence(), "Checkout event source commit and full history");
        var with = checkout["with"].AsMapping();

        Assert.Equal(EventHeadExpression, with["ref"].AsScalar());
        Assert.Equal("0", with["fetch-depth"].AsScalar());
        Assert.Equal("false", with["persist-credentials"].AsScalar());
    }

    [Fact]
    public void WorkflowUsesCSharpChangesAndRunsRequiredContractsForNonemptyPlans()
    {
        var steps = NativeJob["steps"].AsSequence();
        var source = string.Join("\n", steps.Select(step => step.AsMapping().Children.TryGetValue(new YamlScalarNode("run"), out var run) ? run.AsScalar() : ""));
        Assert.DoesNotContain("python", source, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("evidence_changed_paths.py", source, StringComparison.Ordinal);

        foreach (var name in new[] { "Plan changed-path evidence", "Pack selected native producer input", "Run selected evidence producers", "Verify retained evidence manifest" })
        {
            var step = FindStep(steps, name);
            if (name != "Pack selected native producer input")
                Assert.Contains("changes/changed-paths.json", step["run"].AsScalar());
        }

        var lifecycle = FindStep(steps, "Test native lifecycle contracts for selected producers");
        var condition = lifecycle["if"].AsScalar();
        Assert.Contains("steps.plan.outputs.has_producers == 'true'", condition);
        var testCommand = lifecycle["run"].AsScalar();
        Assert.Contains("RepositoryGitChangesTests", testCommand);
        Assert.Contains("RepositoryEvidenceWorkflowContractTests", testCommand);
        Assert.Contains("LocalEvidenceWorkflowTests", testCommand);
        Assert.Contains("dotnet test Cli/ForgeTrust.AppSurface.Cli.Tests/ForgeTrust.AppSurface.Cli.Tests.csproj", testCommand);
        Assert.Contains("--filter $cliFilter", testCommand);
        Assert.Contains("RepositoryEvidenceWorkflowTests", testCommand);
        Assert.Contains("SolutionCoverageHandoffTests", testCommand);

        var producer = FindStep(steps, "Run selected evidence producers");
        Assert.Contains("steps.plan.outcome == 'success'", producer["if"].AsScalar());
        var verify = FindStep(steps, "Verify retained evidence manifest");
        Assert.Contains("steps.build.outcome == 'success'", verify["if"].AsScalar());
        Assert.Contains("steps.plan.outcome == 'success'", verify["if"].AsScalar());
    }

    [Fact]
    public void StableManifestGateRequiresNativeEvidence()
    {
        var jobs = _workflow["jobs"].AsMapping();
        var gate = jobs["evidence-manifest-gate"].AsMapping();
        Assert.Equal("Evidence manifest gate", gate["name"].AsScalar());
        Assert.Equal(["native-evidence"], gate["needs"].AsSequence().Select(job => job.AsScalar()));
        Assert.Equal("${{ always() }}", gate["if"].AsScalar());
        var gateSteps = gate["steps"].AsSequence();
        var failGate = FindStep(gateSteps, "Fail unless all three native lanes passed verification");
        Assert.Contains("needs.native-evidence.result != 'success'", failGate["if"].AsScalar());
        Assert.Equal("${{ needs.native-evidence.result }}", failGate["env"].AsMapping()["NATIVE_EVIDENCE_RESULT"].AsScalar());
        Assert.Contains("\"$NATIVE_EVIDENCE_RESULT\"", failGate["run"].AsScalar());
        Assert.EndsWith("exit 1", failGate["run"].AsScalar().TrimEnd());

        var workflowPath = TestPathUtils.PathUnder(
            TestPathUtils.FindRepoRoot(AppContext.BaseDirectory), ".github", "workflows", "native-evidence-validation.yml");
        var workflow = File.ReadAllText(workflowPath);
        Assert.DoesNotContain("continue-on-error", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("paths-ignore", workflow, StringComparison.Ordinal);
    }

    [Fact]
    public void NativeWorkflowUsesTheSharedExactSdkSelectorBeforeLockedBuild()
    {
        Assert.Equal("10.0.405", _workflow["env"].AsMapping()["COVERAGE_SDK_VERSION"].AsScalar());

        var steps = NativeJob["steps"].AsSequence();
        var install = FindStep(steps, "Install exact .NET SDK");
        var select = FindStep(steps, "Select matching SDK");
        var build = FindStep(steps, "Restore and build native validation");

        Assert.Equal("${{ env.COVERAGE_SDK_VERSION }}", install["with"].AsMapping()["dotnet-version"].AsScalar());
        Assert.True(IndexOf(steps, install) < IndexOf(steps, select));
        Assert.True(IndexOf(steps, select) < IndexOf(steps, build));
        Assert.Equal("pwsh", select["shell"].AsScalar());
        Assert.Equal(
            ExactSdkSelectorInvocation + " -FailureMessage \"Native validation SDK selection failed\"",
            select["run"].AsScalar());
        Assert.Equal(BuildLockedValidatorInvocation, build["run"].AsScalar());
    }

    [Fact]
    public void NativeWorkflowUsesNativeScopeForEveryRepositoryOperation()
    {
        var steps = NativeJob["steps"].AsSequence();
        foreach (var (name, operation) in new[]
        {
            ("Plan changed-path evidence", "plan"),
            ("Verify retained evidence manifest", "verify"),
        })
        {
            var command = FindStep(steps, name)["run"].AsScalar();
            Assert.Contains($"{operation} --scope native", command);
        }
        Assert.Contains("'run', '--scope', 'native'", FindStep(steps, "Run selected evidence producers")["run"].AsScalar());
    }

    [Fact]
    public void CoveragePlanningUsesTheExactEventHead()
    {
        var jobs = _buildWorkflow["jobs"].AsMapping();
        var preflight = jobs["coverage-evidence-plan"].AsMapping();
        var preflightOutputs = preflight["outputs"].AsMapping();
        Assert.Equal("${{ steps.plan.outputs.requires_coverage }}", preflightOutputs["requires_coverage"].AsScalar());
        Assert.Equal("${{ steps.plan.outputs.requires_solution_coverage }}", preflightOutputs["requires_solution_coverage"].AsScalar());
        Assert.Equal("${{ steps.plan.outputs.requires_scoped_coverage }}", preflightOutputs["requires_scoped_coverage"].AsScalar());
        Assert.Equal("${{ steps.plan.outputs.requires_native_coverage }}", preflightOutputs["requires_native_coverage"].AsScalar());
        Assert.Equal("${{ steps.plan.outputs.use_v3_fanin }}", preflightOutputs["use_v3_fanin"].AsScalar());
        Assert.Equal("${{ steps.plan.outputs.include_keycloak_native_coverage }}", preflightOutputs["include_keycloak_native_coverage"].AsScalar());
        Assert.DoesNotContain(new YamlScalarNode("native_coverage_matrix"), preflightOutputs.Children.Keys);
        Assert.Equal("${{ steps.plan.outputs.native_coverage_inventory }}", preflightOutputs["native_coverage_inventory"].AsScalar());
        Assert.Equal("${{ steps.plan.outputs.selected_diff_base }}", preflightOutputs["selected_diff_base"].AsScalar());
        Assert.DoesNotContain(new YamlScalarNode("diff_base"), preflightOutputs.Children.Keys);
        Assert.Equal("${{ steps.plan.outputs.v3_diff_base }}", preflightOutputs["v3_diff_base"].AsScalar());
        var checkout = FindStep(preflight["steps"].AsSequence(), "Checkout exact event head with full history");
        var checkoutWith = checkout["with"].AsMapping();
        Assert.Equal(EventHeadExpression, checkoutWith["ref"].AsScalar());
        Assert.Equal("0", checkoutWith["fetch-depth"].AsScalar());

        var preflightPlan = FindStep(preflight["steps"].AsSequence(), "Collect and plan solution coverage");
        Assert.Equal("${{ github.event.pull_request.base.sha }}", preflightPlan["env"].AsMapping()["GITHUB_PULL_REQUEST_BASE_SHA"].AsScalar());
        var preflightRun = preflightPlan["run"].AsScalar();
        Assert.Contains(" collect --repository ", preflightRun);
        Assert.Contains("source.baseCommit", preflightRun);
        Assert.Contains("plan --scope coverage", preflightRun);
        Assert.Contains("$selection = & ./.github/scripts/coverage-plan-routing.ps1 -Mode Publish -SelectionPath (Join-Path $plan 'selection.json')", preflightRun);
        // Pull requests may take a scoped route; pushes, schedules and manual runs always run the repository-wide gate.
        Assert.Contains("--full-coverage $fullCoverage", preflightRun);
        Assert.Contains("\"full_coverage=$fullCoverage\"", preflightRun);
        Assert.Equal("${{ steps.plan.outputs.full_coverage }}", preflight["outputs"].AsMapping()["full_coverage"].AsScalar());
        Assert.Contains("$env:GITHUB_EVENT_NAME -eq 'pull_request') { 'false' } else { 'true' }", preflightRun);
        Assert.Contains("$isPullRequest = $env:GITHUB_EVENT_NAME -eq 'pull_request'", preflightRun);
        Assert.Contains("$includeKeycloakNative = $selection.includeKeycloakNativeCoverage", preflightRun);
        Assert.Contains("@('native-coverage-inventory')", preflightRun);
        Assert.DoesNotContain("--operation", preflightRun, StringComparison.Ordinal);
        Assert.Contains("if ($includeKeycloakNative) {\n  $inventoryArgs += @('--include-keycloak-native', 'true')", preflightRun);
        Assert.Contains("native_coverage_inventory=$($inventory | ConvertTo-Json -Compress -Depth 8)", preflightRun);
        Assert.DoesNotContain("native_coverage_matrix=", preflightRun, StringComparison.Ordinal);
        Assert.Contains("$v3DiffBase = [string]$env:GITHUB_PULL_REQUEST_BASE_SHA", preflightRun);
        const string selectDiffBase = "$selectedDiffBase = if ($selection.useV3FanIn) { $v3DiffBase } elseif ($isPullRequest) { $source.baseCommit } else { '' }";
        Assert.Contains(selectDiffBase, preflightRun);
        Assert.True(preflightRun.IndexOf("$v3DiffBase -cnotmatch '^[0-9a-f]{40}$'", StringComparison.Ordinal)
            < preflightRun.IndexOf(selectDiffBase, StringComparison.Ordinal));
        Assert.Contains("\"selected_diff_base=$selectedDiffBase\"", preflightRun);
        Assert.Equal(1, preflightRun.Split("selected_diff_base=", StringSplitOptions.None).Length - 1);
        Assert.Contains("\"v3_diff_base=$v3DiffBase\"", preflightRun);
        Assert.Equal(1, preflightRun.Split("v3_diff_base=", StringSplitOptions.None).Length - 1);
        Assert.Contains("$v3DiffBase -cnotmatch '^[0-9a-f]{40}$'", preflightRun);
        Assert.Contains("$env:VALIDATOR_DLL", preflightRun);
        Assert.DoesNotContain("python", preflightRun, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void NativeCoverageMatrixAndCaptureAreConfigured()
    {
        var jobs = _buildWorkflow["jobs"].AsMapping();
        var coverageSecurity = jobs["coverage-security-platform"].AsMapping();
        Assert.Equal(["coverage-evidence-plan", "coverage-cli-candidate"], coverageSecurity["needs"].AsSequence().Select(node => node.AsScalar()));
        Assert.Contains("needs.coverage-evidence-plan.outputs.requires_native_coverage == 'true'", coverageSecurity["if"].AsScalar());
        Assert.Equal("${{ fromJSON(needs.coverage-evidence-plan.outputs.native_coverage_inventory).matrix }}",
            coverageSecurity["strategy"].AsMapping()["matrix"].AsScalar());
        Assert.Equal("${{ (matrix.nativePlatform == 'Darwin' || matrix.nativePlatform == 'Windows') && 85 || 35 }}",
            coverageSecurity["timeout-minutes"].AsScalar());
        Assert.Equal("Coverage security contracts (${{ matrix.runner }})", coverageSecurity["name"].AsScalar());
        Assert.Equal("${{ matrix.keycloak }}",
            coverageSecurity["env"].AsMapping()["COVERAGE_KEYCLOAK_LANE"].AsScalar());
        Assert.Equal("${{ matrix.runner }}", coverageSecurity["runs-on"].AsScalar());
        var securitySteps = coverageSecurity["steps"].AsSequence();
        var jobEnvironment = coverageSecurity["env"].AsMapping();
        Assert.Equal("${{ needs.coverage-evidence-plan.outputs.selected_diff_base }}",
            jobEnvironment["COVERAGE_DIFF_BASE"].AsScalar());
        Assert.Equal("${{ matrix.producerId }}", jobEnvironment["COVERAGE_NATIVE_PRODUCER"].AsScalar());
        Assert.DoesNotContain(new YamlScalarNode("COVERAGE_RUN_SCOPE"), jobEnvironment.Children.Keys);
        Assert.Equal("${{ github.run_id }}", jobEnvironment["COVERAGE_RUN_ID"].AsScalar());
        Assert.Equal("${{ needs.coverage-evidence-plan.outputs.evidence_attempt }}", jobEnvironment["COVERAGE_RUN_ATTEMPT"].AsScalar());
        Assert.Equal("${{ needs.coverage-evidence-plan.outputs.use_v3_fanin }}",
            jobEnvironment["COVERAGE_USE_V3_FANIN"].AsScalar());
        Assert.Equal("${{ needs.coverage-evidence-plan.outputs.include_keycloak_native_coverage }}",
            jobEnvironment["COVERAGE_INCLUDE_KEYCLOAK"].AsScalar());
        Assert.Equal("${{ github.workspace }}/.nuget/packages", jobEnvironment["NUGET_PACKAGES"].AsScalar());
        Assert.All(jobEnvironment.Children.Values, value => Assert.DoesNotContain("runner.", value.AsScalar()));
        Assert.DoesNotContain(new YamlScalarNode("AppSurfaceKeycloakWorkerBuildRoot"), jobEnvironment.Children.Keys);
        var directories = FindStep(securitySteps, "Configure Keycloak coverage directories");
        Assert.Equal("${{ matrix.keycloak }}", directories["if"].AsScalar());
        Assert.Equal("pwsh", directories["shell"].AsScalar());
        var configureDirectories = directories["run"].AsScalar();
        Assert.Contains("Join-Path $env:RUNNER_TEMP 'coverage-keycloak-packages'", configureDirectories);
        Assert.Contains("Join-Path $env:RUNNER_TEMP 'coverage-keycloak-worker-build'", configureDirectories);
        Assert.Contains("Add-Content -LiteralPath $env:GITHUB_ENV", configureDirectories);
        Assert.Contains("NUGET_PACKAGES=$packages", configureDirectories);
        Assert.Contains("AppSurfaceKeycloakWorkerBuildRoot=$workerBuildRoot", configureDirectories);
        Assert.True(IndexOf(securitySteps, directories) < IndexOf(securitySteps, FindStep(securitySteps, "Setup .NET SDK")));
        var canonicalCheckout = FindStep(securitySteps, "Preserve committed bytes on Windows");
        Assert.Equal("${{ runner.os == 'Windows' }}", canonicalCheckout["if"].AsScalar());
        Assert.Equal("git config --global core.autocrlf false", canonicalCheckout["run"].AsScalar());
        Assert.True(IndexOf(securitySteps, canonicalCheckout) < IndexOf(securitySteps, FindStep(securitySteps, "Checkout code")));
        var captureStep = FindStep(securitySteps, "Attest successful native coverage evidence");
        Assert.Equal("pwsh", captureStep["shell"].AsScalar());
        Assert.DoesNotContain(new YamlScalarNode("continue-on-error"), captureStep.Children.Keys);
        var capture = captureStep["run"].AsScalar();
        Assert.Contains(NativeCoverageRouteImport, capture);
        Assert.Contains("$nativeCommand = New-NativeCoverageCommand -Repository $PWD.Path -Platform $env:COVERAGE_NATIVE_PLATFORM -CollectionArguments $collectionArguments", capture);
        Assert.Contains("$command = $nativeCommand.Command", capture);
        Assert.Contains("$producer = $env:COVERAGE_NATIVE_PRODUCER", capture);
        Assert.Contains("$collectionArguments = @('--native-producer', $producer, '--collection', $collection)", capture);
        Assert.Matches("Test-Path -LiteralPath \\$collection[^\\n]*\\n\\s*Add-Content -LiteralPath \\$env:GITHUB_OUTPUT -Value \"collection-path=\\$collection\"", capture);
        Assert.Contains("$collectionArguments = @('--collection-root', $env:COVERAGE_NATIVE_COLLECTION_ROOT)", capture);
        var restore = FindStep(securitySteps, "Restore selected native coverage tests (locked)");
        Assert.Contains("ConvertFrom-Json -AsHashtable $env:COVERAGE_TEST_PROJECTS", restore["run"].AsScalar());
        Assert.Contains("dotnet restore $project --locked-mode", restore["run"].AsScalar());
        Assert.Equal("pwsh", restore["shell"].AsScalar());
        Assert.Equal("${{ toJSON(matrix.testProjects) }}", restore["env"].AsMapping()["COVERAGE_TEST_PROJECTS"].AsScalar());
        Assert.DoesNotContain(new YamlScalarNode("if"), restore.Children.Keys);
        var setupDotnetCache = FindStep(securitySteps, "Setup .NET SDK")["with"].AsMapping()["cache-dependency-path"].AsScalar();
        Assert.Contains("Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak.Tests/packages.*.lock.json", setupDotnetCache);
        Assert.Contains("Auth/ForgeTrust.AppSurface.Auth.Keycloak.Tests/packages.*.lock.json", setupDotnetCache);
        var sdkSelection = FindStep(securitySteps, "Select exact coverage SDK");
        Assert.True(IndexOf(securitySteps, sdkSelection) < IndexOf(securitySteps, restore));
        var bundle = FindStep(securitySteps, "Install pinned Aspire bundle for Keycloak coverage");
        Assert.Equal(AspireBundleInstallerCommand, bundle["run"].AsScalar());
        Assert.Equal("${{ matrix.keycloak }}", bundle["if"].AsScalar());
        Assert.False(bundle.Children.ContainsKey(new YamlScalarNode("continue-on-error")));
        Assert.True(IndexOf(securitySteps, restore) < IndexOf(securitySteps, bundle));
        Assert.True(IndexOf(securitySteps, bundle) < IndexOf(securitySteps, FindStep(securitySteps, "Restore and build dogfood adapter (locked)")));
        var collectorStep = FindStep(securitySteps, "Run coverage security contracts");
        Assert.True(IndexOf(securitySteps, restore) < IndexOf(securitySteps, collectorStep));
        Assert.True(IndexOf(securitySteps, bundle) < IndexOf(securitySteps, captureStep));
        Assert.Contains("if ($keycloakLane)", capture);
        Assert.Contains("$keycloakLane = $env:COVERAGE_KEYCLOAK_LANE -eq 'true'", capture);
        Assert.Contains("!matrix.keycloak", collectorStep["if"].AsScalar());
        Assert.Equal("${{ fromJSON(needs.coverage-evidence-plan.outputs.native_coverage_inventory).v3DiffPolicyId }}",
            captureStep["env"].AsMapping()["COVERAGE_V3_DIFF_POLICY_ID"].AsScalar());
        Assert.Contains("if ($IsMacOS -and $nativeCommand.RouteContractVersion -eq '3')", capture);
        Assert.Contains("/usr/bin/time -l dotnet @command", capture);
        Assert.Contains("$resourceLog = \"$env:COVERAGE_DOGFOOD_OUTPUT.time.log\"", capture);
        Assert.Contains("darwin-rss.json", capture);
        Assert.Contains("$proofPath = Join-Path $env:COVERAGE_DOGFOOD_OUTPUT 'shadow-proof.json'", capture);
        Assert.Contains("captureBinding = $proof.captureBinding", capture);
        Assert.Contains("if ($rss.Count -ne 1) { throw \"Native coverage capture omitted the macOS maximum RSS.\" }", capture);
        var captureOutput = captureStep["env"].AsMapping()["COVERAGE_DOGFOOD_OUTPUT"].AsScalar();
        Assert.Equal("${{ steps.native-coverage-paths.outputs.capture-path }}", captureOutput);
        var nativeUpload = FindStep(securitySteps, "Upload attested native coverage")["with"].AsMapping();
        Assert.Equal("coverage-native-${{ matrix.producerId }}-${{ needs.coverage-evidence-plan.outputs.evidence_attempt }}", nativeUpload["name"].AsScalar());
        Assert.Equal("${{ steps.capture-native-coverage.outputs.capture-path }}", nativeUpload["path"].AsScalar());
    }

    [Fact]
    public void BaselineNativeCollectorPreservesHangDiagnosticsAndDisablesTailwind()
    {
        var steps = _buildWorkflow["jobs"].AsMapping()["coverage-security-platform"].AsMapping()["steps"].AsSequence();
        var collector = FindStep(steps, "Run coverage security contracts");
        Assert.Equal("pwsh", collector["shell"].AsScalar());
        var prepareDiagnostics = FindStep(steps, "Create packed reuse diagnostics directory");
        Assert.Equal("${{ !matrix.keycloak }}", prepareDiagnostics["if"].AsScalar());
        Assert.Equal("packed-reuse-diagnostics", prepareDiagnostics["id"].AsScalar());
        Assert.Equal("pwsh", prepareDiagnostics["shell"].AsScalar());
        Assert.True(IndexOf(steps, prepareDiagnostics) < IndexOf(steps, collector));
        var prepareCommand = prepareDiagnostics["run"].AsScalar();
        Assert.Contains("& ./.github/scripts/new-packed-reuse-root.ps1", prepareCommand);
        Assert.Contains("Add-Content -LiteralPath $env:GITHUB_OUTPUT -Value \"path=$root\"", prepareCommand);
        Assert.Equal("${{ steps.packed-reuse-diagnostics.outputs.path }}",
            collector["env"].AsMapping()["APPSURFACE_PACKED_JOURNEY_DIAGNOSTICS"].AsScalar());
        var command = collector["run"].AsScalar();
        Assert.Equal(2, command.Split("& $env:COVERAGE_CLI_PATH @arguments", StringSplitOptions.None).Length);
        Assert.Contains("$arguments = @('coverage', 'run')", command);
        Assert.Contains("foreach ($project in $projects)", command);
        Assert.Contains("$arguments += @('--test-project', $project)", command);
        Assert.Matches(
            "(?s)'--configuration', 'Release', '--no-restore'.*'--test-argument', '/p:TailwindEnabled=false'.*'--test-argument', '--filter', '--test-argument', \\$filter",
            command);
        Assert.Contains("'--logger', 'console;verbosity=detailed'", command);
        Assert.Contains("'--test-results', 'junit', '--artifact-retention', 'full'", command);
        Assert.Contains("'--test-argument', '--blame-hang', '--test-argument', '--blame-hang-timeout', '--test-argument', '2m'", command);
        Assert.Contains("'--test-argument', '--blame-hang-dump-type', '--test-argument', 'mini'", command);
        Assert.Contains("if ($LASTEXITCODE -ne 0) { throw \"Native coverage collection failed\" }", command);
        Assert.DoesNotContain("TailwindRuntimeBinaryResolutionEnabled", command, StringComparison.Ordinal);
        var docsStylesheet = FindStep(steps, "Prepare generated docs stylesheet for coverage security tests");
        Assert.Equal("${{ !matrix.keycloak }}", docsStylesheet["if"].AsScalar());
        Assert.Equal("pwsh", docsStylesheet["shell"].AsScalar());
        Assert.Contains("""
            $docsStylesheet = "Web/ForgeTrust.AppSurface.Docs/wwwroot/css/site.gen.css"
            New-Item -ItemType Directory -Force -Path (Split-Path -Parent $docsStylesheet)
            Set-Content -NoNewline -Path $docsStylesheet -Value ""
            """.ReplaceLineEndings("\n"), docsStylesheet["run"].AsScalar().ReplaceLineEndings("\n"));
    }

    [Fact]
    public void NativeCoverageFailureArtifactsAreUploaded()
    {
        var securitySteps = _buildWorkflow["jobs"].AsMapping()["coverage-security-platform"].AsMapping()["steps"].AsSequence();
        var captureStep = FindStep(securitySteps, "Attest successful native coverage evidence");
        var capture = captureStep["run"].AsScalar();
        var summarizeFailure = FindStep(securitySteps, "Summarize failed Keycloak native collection");
        Assert.Equal("summarize-native-collection-failure", summarizeFailure["id"].AsScalar());
        Assert.Equal("${{ !cancelled() && matrix.keycloak && steps.capture-native-coverage.outcome == 'failure' && steps.capture-native-coverage.outputs.collection-path != '' }}",
            summarizeFailure["if"].AsScalar());
        Assert.Equal("pwsh", summarizeFailure["shell"].AsScalar());
        var summaryEnvironment = summarizeFailure["env"].AsMapping();
        Assert.Equal("${{ steps.capture-native-coverage.outputs.collection-path }}", summaryEnvironment["COVERAGE_NATIVE_COLLECTION"].AsScalar());
        Assert.Equal("${{ needs.coverage-evidence-plan.outputs.native_coverage_inventory }}",
            summaryEnvironment["COVERAGE_NATIVE_INVENTORY"].AsScalar());
        Assert.Contains("write-keycloak-native-failure-summary.ps1 -CollectionDirectory $env:COVERAGE_NATIVE_COLLECTION", summarizeFailure["run"].AsScalar());
        Assert.Contains("-ProducerId $env:COVERAGE_NATIVE_PRODUCER -InventoryJson $env:COVERAGE_NATIVE_INVENTORY", summarizeFailure["run"].AsScalar());
        Assert.Contains("summary-path=$summary", summarizeFailure["run"].AsScalar());
        Assert.True(IndexOf(securitySteps, captureStep) < IndexOf(securitySteps, summarizeFailure));
        var failureUpload = FindStep(securitySteps, "Upload failed native capture result");
        Assert.True(IndexOf(securitySteps, summarizeFailure) < IndexOf(securitySteps, failureUpload));
        Assert.Equal("${{ !cancelled() && steps.capture-native-coverage.outcome == 'failure' && steps.capture-native-coverage.outputs.capture-path != '' }}",
            failureUpload["if"].AsScalar());
        var failureArtifact = failureUpload["with"].AsMapping();
        Assert.Equal("coverage-capture-failure-${{ matrix.producerId }}-${{ github.run_attempt }}", failureArtifact["name"].AsScalar());
        const string capturePath = "${{ steps.capture-native-coverage.outputs.capture-path }}";
        Assert.Equal(capturePath + "/native-result.json\n" + capturePath + ".time.log\n"
            + "${{ steps.summarize-native-collection-failure.outputs.summary-path }}\n", failureArtifact["path"].AsScalar());
        Assert.Equal("ignore", failureArtifact["if-no-files-found"].AsScalar());
        var diagnosticsUpload = FindStep(securitySteps, "Upload coverage security diagnostics");
        Assert.Equal("${{ always() && !matrix.keycloak && steps.native-coverage-paths.outcome == 'success' }}", diagnosticsUpload["if"].AsScalar());
        Assert.Equal("actions/upload-artifact@043fb46d1a93c77aae656e7c1c64a875d1fc6a0a", diagnosticsUpload["uses"].AsScalar());
        var diagnosticsArtifact = diagnosticsUpload["with"].AsMapping();
        Assert.Equal("coverage-security-diagnostics-${{ matrix.producerId }}", diagnosticsArtifact["name"].AsScalar());
        Assert.Equal([
            NativeCoverageCollectionRoot,
            CoverageReuseFeed + "/pack-logs/pack-*.log",
        ], diagnosticsArtifact["path"].AsScalar().Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.Equal("warn", diagnosticsArtifact["if-no-files-found"].AsScalar());
        Assert.Equal("7", diagnosticsArtifact["retention-days"].AsScalar());
        var packedUpload = FindStep(securitySteps, "Upload packed reuse journey diagnostics");
        Assert.Equal("${{ always() && steps.packed-reuse-diagnostics.outputs.path != '' }}", packedUpload["if"].AsScalar());
        Assert.Equal(diagnosticsUpload["uses"].AsScalar(), packedUpload["uses"].AsScalar());
        var packedArtifact = packedUpload["with"].AsMapping();
        Assert.Equal("packed-reuse-journey-diagnostics-${{ matrix.producerId }}-${{ github.run_attempt }}",
            packedArtifact["name"].AsScalar());
        const string diagnosticsPath = "${{ steps.packed-reuse-diagnostics.outputs.path }}";
        Assert.Equal([
            diagnosticsPath + "/**/pack-*.log",
            diagnosticsPath + "/**/source.log",
            diagnosticsPath + "/**/proof/proof.json",
            diagnosticsPath + "/**/proof/*.log",
            diagnosticsPath + "/**/proof/packed-progress.jsonl",
            diagnosticsPath + "/**/fixture-progress.jsonl",
        ], packedArtifact["path"].AsScalar().Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.Equal("ignore", packedArtifact["if-no-files-found"].AsScalar());
        Assert.Equal("7", packedArtifact["retention-days"].AsScalar());
        Assert.Contains("""
            if (Test-Path -LiteralPath $env:COVERAGE_DOGFOOD_OUTPUT) { throw "Native coverage output path is not fresh." }
            $resourceLog = "$env:COVERAGE_DOGFOOD_OUTPUT.time.log"
            if (Test-Path -LiteralPath $resourceLog) { throw "Native coverage timing output is not fresh." }
            Add-Content -LiteralPath $env:GITHUB_OUTPUT -Value "capture-path=$env:COVERAGE_DOGFOOD_OUTPUT"
            """.ReplaceLineEndings("\n"), capture.ReplaceLineEndings("\n"));
        Assert.True(capture.IndexOf("capture-path=", StringComparison.Ordinal) < capture.IndexOf("dotnet @command", StringComparison.Ordinal));
        Assert.DoesNotContain("python", capture, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DownstreamCoverageVerificationAndMergeGateAreRequired()
    {
        var jobs = _buildWorkflow["jobs"].AsMapping();
        var build = jobs["build"].AsMapping();
        var steps = build["steps"].AsSequence();
        const string fanInDecision = "needs.coverage-evidence-plan.outputs.use_v3_fanin == 'true'";
        const string fanInSelected = "${{ " + fanInDecision + " }}";
        var resolveNativeInput = FindStep(steps, "Resolve native coverage input directory");
        Assert.DoesNotContain(new YamlScalarNode("if"), resolveNativeInput.Children.Keys);
        var download = FindStep(steps, "Download same-run native coverage evidence");
        Assert.True(IndexOf(steps, resolveNativeInput) < IndexOf(steps, download));
        Assert.Equal(fanInSelected, download["if"].AsScalar());
        var nativeDownloadInputs = download["with"].AsMapping();
        Assert.Equal("coverage-native-*-${{ needs.coverage-evidence-plan.outputs.evidence_attempt }}", nativeDownloadInputs["pattern"].AsScalar());
        var buildEnvironment = build["env"].AsMapping();
        Assert.DoesNotContain(new YamlScalarNode("COVERAGE_NATIVE_INPUTS"), buildEnvironment.Children.Keys);
        Assert.All(buildEnvironment.Children.Values, value => Assert.DoesNotContain("runner.", value.AsScalar()));
        Assert.Equal("${{ needs.coverage-evidence-plan.outputs.use_v3_fanin }}",
            buildEnvironment["COVERAGE_USE_V3_FANIN"].AsScalar());
        Assert.Equal("${{ needs.coverage-evidence-plan.outputs.v3_diff_base }}",
            buildEnvironment["COVERAGE_V3_DIFF_BASE"].AsScalar());
        Assert.Equal("${{ env.COVERAGE_NATIVE_INPUTS }}", nativeDownloadInputs["path"].AsScalar());

        var buildStepNames = string.Join("\n", steps.Select(step => step.AsMapping()["name"].AsScalar()));
        Assert.DoesNotContain("shadow", buildStepNames, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("replay", buildStepNames, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("COVERAGE_V3_SHADOW", buildStepNames, StringComparison.Ordinal);
        var repository = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
        var workflowText = File.ReadAllText(TestPathUtils.PathUnder(repository, ".github", "workflows", "build.yml"));
        foreach (var retired in new[]
        {
            "coverage_fanin.py", "test_coverage_fanin.py", "render-junit-test-summary.py", "TEST_RESULT_SUMMARY",
            "coverage run " + '\\', "Gate PR coverage with AppSurface CLI", "Gate baseline coverage with AppSurface CLI",
        })
            Assert.DoesNotContain(retired, workflowText, StringComparison.Ordinal);

        var run = FindStep(steps, "Run solution coverage and gate");
        Assert.True(IndexOf(steps, download) < IndexOf(steps, run));
        Assert.Equal("solution-coverage", run["id"].AsScalar());
        Assert.DoesNotContain(new YamlScalarNode("if"), run.Children.Keys);
        Assert.DoesNotContain(new YamlScalarNode("continue-on-error"), run.Children.Keys);
        var runEnvironment = run["env"].AsMapping();
        Assert.Equal("${{ needs.coverage-evidence-plan.outputs.selected_diff_base }}", runEnvironment["COVERAGE_DIFF_BASE"].AsScalar());
        Assert.Equal("${{ needs.coverage-evidence-plan.outputs.requires_coverage }}", runEnvironment["COVERAGE_REQUIRED"].AsScalar());
        Assert.Equal("${{ needs.coverage-evidence-plan.outputs.requires_solution_coverage }}", runEnvironment["COVERAGE_SOLUTION_REQUIRED"].AsScalar());
        Assert.Equal("${{ needs.coverage-evidence-plan.outputs.requires_scoped_coverage }}", runEnvironment["COVERAGE_SCOPED_REQUIRED"].AsScalar());
        Assert.Equal("${{ needs.coverage-evidence-plan.outputs.requires_native_coverage }}", runEnvironment["COVERAGE_NATIVE_REQUIRED"].AsScalar());
        Assert.Equal("${{ needs.coverage-evidence-plan.outputs.include_keycloak_native_coverage }}",
            runEnvironment["COVERAGE_INCLUDE_KEYCLOAK"].AsScalar());
        var command = run["run"].AsScalar();
        var validatorBuild = FindStep(steps, "Build validation tool");
        Assert.Equal(BuildLockedValidatorInvocation, validatorBuild["run"].AsScalar());
        Assert.True(IndexOf(steps, validatorBuild) < IndexOf(steps, run));
        Assert.Contains("validation=\"$VALIDATOR_DLL\"", command);
        Assert.Contains("plan --scope coverage --full-coverage \"$full_coverage\"", command);
        Assert.Contains("run --scope coverage --full-coverage \"$full_coverage\"", command);
        Assert.Contains("verify --scope coverage --full-coverage \"$full_coverage\"", command);
        Assert.Contains("--manifest \"$evidence_root/evidence-manifest.json\" --artifact-root \"$evidence_root/artifacts\"", command);
        Assert.Contains("--native-coverage-directory \"$COVERAGE_NATIVE_INPUTS\" --native-coverage-contract-version 3", command);
        Assert.Contains("--coverage-cli \"$COVERAGE_CLI_PATH\"", command);
        Assert.Contains("if [[ \"$COVERAGE_USE_V3_FANIN\" == \"true\" ]]; then", command);
        Assert.Contains("if [[ \"$COVERAGE_REQUIRED\" == \"true\" ]]; then args+=(--coverage-cli", command);
        Assert.Contains("if [[ \"$COVERAGE_SOLUTION_REQUIRED\" == \"true\" ]]; then", command);
        Assert.Equal(3, command.Split("--full-coverage \"$full_coverage\"", StringSplitOptions.None).Length - 1);
        Assert.Contains("full_coverage=\"$FULL_COVERAGE\"", command);
        Assert.DoesNotContain("full_coverage=false", command, StringComparison.Ordinal);
        Assert.Equal("${{ needs.coverage-evidence-plan.outputs.full_coverage }}", run["env"].AsMapping()["FULL_COVERAGE"].AsScalar());
        const string verifyRouting = "pwsh -NoProfile -NonInteractive -File ./.github/scripts/coverage-plan-routing.ps1 -Mode Verify -SelectionPath \"$plan/selection.json\"";
        Assert.Contains(verifyRouting, command);
        var routingIndex = command.IndexOf(verifyRouting, StringComparison.Ordinal);
        Assert.True(command.IndexOf("plan --scope coverage", StringComparison.Ordinal) < routingIndex);
        Assert.True(routingIndex < command.IndexOf("args=(run --scope coverage", StringComparison.Ordinal));
        foreach (var step in new[] { "Setup pnpm for scoped coverage", "Setup Node.js for scoped coverage", "Prepare pinned Aspire CLI bundle for scoped coverage" }
            .Select(name => FindStep(steps, name)))
        {
            Assert.Contains("needs.coverage-evidence-plan.outputs.requires_scoped_coverage == 'true'", step["if"].AsScalar());
            Assert.True(IndexOf(steps, step) < IndexOf(steps, run));
        }

        // The collection job's Aspire step is pinned to the AppHost SDK; the scoped copy must stay identical to it.
        var collectionSteps = _buildWorkflow["jobs"].AsMapping()["coverage-collection"].AsMapping()["steps"].AsSequence();
        Assert.Equal(FindStep(collectionSteps, "Prepare pinned Aspire CLI bundle")["run"].AsScalar(),
            FindStep(steps, "Prepare pinned Aspire CLI bundle for scoped coverage")["run"].AsScalar());

        Assert.Contains("needs.coverage-evidence-plan.outputs.requires_solution_coverage == 'true'",
            FindStep(steps, "Download same-attempt coverage collection")["if"].AsScalar());
        Assert.Equal(1, command.Split("--diff-base", StringSplitOptions.None).Length - 1);
        Assert.Contains("args+=(--diff-base \"$COVERAGE_DIFF_BASE\")", command);
        Assert.Contains("dotnet \"$validation\" \"${args[@]}\"", command);
        Assert.DoesNotContain("coverage-solution.sh", command, StringComparison.Ordinal);
        Assert.DoesNotContain("--operation fanin", command, StringComparison.Ordinal);
        Assert.DoesNotContain("Coverage.Dogfood.csproj", command, StringComparison.Ordinal);
        Assert.DoesNotContain("HEAD^1", command, StringComparison.Ordinal);
        var qualification = FindStep(steps, "Verify retained v3 fan-in qualification");
        Assert.True(IndexOf(steps, run) < IndexOf(steps, qualification));
        Assert.Equal(fanInSelected, qualification["if"].AsScalar());
        Assert.Equal("${{ needs.coverage-evidence-plan.outputs.native_coverage_inventory }}",
            qualification["env"].AsMapping()["COVERAGE_NATIVE_INVENTORY"].AsScalar());
        Assert.DoesNotContain(new YamlScalarNode("COVERAGE_NATIVE_INPUTS"), qualification["env"].AsMapping().Children.Keys);
        Assert.Equal("TestResults/coverage-evidence/coverage-fanin",
            qualification["env"].AsMapping()["COVERAGE_FANIN_DIRECTORY"].AsScalar());
        Assert.Equal("bash ./.github/scripts/verify-coverage-v3-fanin.sh", qualification["run"].AsScalar());
        Assert.True(File.Exists(TestPathUtils.PathUnder(repository,
            ".github", "scripts", "verify-coverage-v3-fanin.sh")));

        var combinedPatchSummary = FindStep(steps, "Show combined patch coverage");
        Assert.Equal("${{ always() && !cancelled() && " + fanInDecision + " }}", combinedPatchSummary["if"].AsScalar());

        foreach (var name in new[] { "Upload test-result diagnostics", "Upload coverage gate reports" })
            Assert.Contains("needs.coverage-evidence-plan.outputs.requires_coverage == 'true'", FindStep(steps, name)["if"].AsScalar());
        const string fanInFiles = "TestResults/coverage-evidence/coverage-fanin/**";
        var diagnosticsPaths = FindStep(steps, "Upload test-result diagnostics")["with"].AsMapping()["path"].AsScalar();
        Assert.Equal(["TestResults/coverage-evidence/**", "!" + fanInFiles],
            diagnosticsPaths.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        var unselectedCoverageUpload = FindStep(steps, "Upload unselected coverage manifest");
        Assert.Contains("needs.coverage-evidence-plan.outputs.requires_coverage != 'true'", unselectedCoverageUpload["if"].AsScalar());
        var unselectedCoveragePaths = unselectedCoverageUpload["with"].AsMapping()["path"].AsScalar();
        Assert.Contains("evidence-plan.json", unselectedCoveragePaths);
        Assert.Contains("selection.json", unselectedCoveragePaths);
        Assert.Contains("evidence-manifest.json", unselectedCoveragePaths);
        var gateReports = FindStep(steps, "Upload coverage gate reports")["with"].AsMapping()["path"].AsScalar();
        Assert.Contains(fanInFiles, gateReports.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.Contains("TestResults/coverage-evidence/artifacts/scoped-*/**", gateReports);
        Assert.Contains("TestResults/coverage-evidence/coverage-scoped/*/*.log", gateReports);
        // Scoped routes publish no repository-wide report, so Codecov only receives full-gate coverage.
        var coverageUpload = FindStep(steps, "Upload coverage reports to Codecov");
        Assert.True(IndexOf(steps, qualification) < IndexOf(steps, coverageUpload));
        Assert.Equal(
            "${{ success() && needs.coverage-evidence-plan.outputs.requires_solution_coverage == 'true' && steps.solution-coverage.outcome == 'success' && env.CODECOV_TOKEN_PRESENT == 'true' }}",
            coverageUpload["if"].AsScalar());
        var uploadInputs = coverageUpload["with"].AsMapping();
        Assert.Equal("${{ " + fanInDecision + " && 'TestResults/coverage-evidence/coverage-fanin/composed/coverage.cobertura.xml'"
            + " || 'TestResults/coverage-evidence/coverage/coverage.cobertura.xml' }}", uploadInputs["files"].AsScalar());
        Assert.Equal("true", uploadInputs["disable_search"].AsScalar());
    }

    [Fact]
    public void CoverageManifestGateRequiresPathPolicyAndSelectedEvidence()
    {
        var jobs = _buildWorkflow["jobs"].AsMapping();
        var manifestGate = jobs["coverage-manifest-gate"].AsMapping();
        Assert.Equal("Coverage evidence gate", manifestGate["name"].AsScalar());
        Assert.Equal("${{ always() }}", manifestGate["if"].AsScalar());
        Assert.Equal(["coverage-evidence-plan", "coverage-cli-candidate", "coverage-security-platform", "packed-durable-consumers", "coverage-collection", "build", "path-policy"],
            manifestGate["needs"].AsSequence().Select(node => node.AsScalar()));
        var verdict = Assert.Single(manifestGate["steps"].AsSequence().Children).AsMapping();
        Assert.Equal("Verify coverage gate dependencies", verdict["name"].AsScalar());
        Assert.DoesNotContain(new YamlScalarNode("if"), verdict.Children.Keys);
        Assert.DoesNotContain(new YamlScalarNode("continue-on-error"), verdict.Children.Keys);
        var verdictInputs = verdict["env"].AsMapping();
        Assert.Equal("${{ github.event_name }}", verdictInputs["COVERAGE_EVENT_NAME"].AsScalar());
        Assert.Equal("${{ needs.path-policy.result }}", verdictInputs["COVERAGE_PATH_POLICY_RESULT"].AsScalar());
        Assert.Contains("require_result path-policy \"$COVERAGE_PATH_POLICY_RESULT\" success", verdict["run"].AsScalar());
        foreach (var (variable, job) in new[]
        {
            ("COVERAGE_PLAN_RESULT", "coverage-evidence-plan"),
            ("COVERAGE_CLI_CANDIDATE_RESULT", "coverage-cli-candidate"),
            ("PACKED_DURABLE_CONSUMERS_RESULT", "packed-durable-consumers"),
            ("COVERAGE_COLLECTION_RESULT", "coverage-collection"),
            ("COVERAGE_NATIVE_RESULT", "coverage-security-platform"),
            ("COVERAGE_BUILD_RESULT", "build"),
        })
            Assert.Equal("${{ needs." + job + ".result }}", verdictInputs[variable].AsScalar());
        Assert.Equal("${{ needs.coverage-evidence-plan.outputs.requires_coverage }}",
            verdictInputs["COVERAGE_REQUIRED"].AsScalar());
        Assert.Equal("${{ needs.coverage-evidence-plan.outputs.requires_native_coverage }}",
            verdictInputs["COVERAGE_NATIVE_REQUIRED"].AsScalar());
    }

    [Fact]
    public void FinalCoverageBuildWaitsForPackedDurableConsumersWithSeparateJobBudgets()
    {
        var jobs = _buildWorkflow["jobs"].AsMapping();
        var build = jobs["build"].AsMapping();
        Assert.Equal(["coverage-evidence-plan", "coverage-cli-candidate", "coverage-security-platform", "packed-durable-consumers", "coverage-collection"],
            build["needs"].AsSequence().Select(node => node.AsScalar()));
        Assert.Equal("60", build["timeout-minutes"].AsScalar());
        Assert.Equal(
            "${{ !cancelled() && needs.coverage-evidence-plan.result == 'success' && needs.packed-durable-consumers.result == 'success'"
            + " && needs.coverage-collection.result == 'success' && ((needs.coverage-evidence-plan.outputs.requires_coverage == 'true'"
            + " && needs.coverage-cli-candidate.result == 'success') || (needs.coverage-evidence-plan.outputs.requires_coverage != 'true'"
            + " && needs.coverage-cli-candidate.result == 'skipped')) && ((needs.coverage-evidence-plan.outputs.requires_native_coverage == 'true'"
            + " && needs.coverage-security-platform.result == 'success') || (needs.coverage-evidence-plan.outputs.requires_native_coverage != 'true'"
            + " && needs.coverage-security-platform.result == 'skipped')) }}",
            build["if"].AsScalar());

        var packed = jobs["packed-durable-consumers"].AsMapping();
        Assert.Equal("ubuntu-latest", packed["runs-on"].AsScalar());
        Assert.Equal("15", packed["timeout-minutes"].AsScalar());
        Assert.DoesNotContain(new YamlScalarNode("continue-on-error"), packed.Children.Keys);
        Assert.DoesNotContain(new YamlScalarNode("if"), packed.Children.Keys);
        var steps = packed["steps"].AsSequence();
        var sdk = FindStep(steps, "Setup .NET SDK");
        Assert.Equal("${{ env.COVERAGE_SDK_VERSION }}", sdk["with"].AsMapping()["dotnet-version"].AsScalar());
        var selection = FindStep(steps, "Select exact coverage SDK");
        Assert.Equal("pwsh", selection["shell"].AsScalar());
        Assert.Equal(ExactSdkSelectorInvocation, selection["run"].AsScalar());
        var restore = FindStep(steps, "Restore .NET packages (locked)");
        Assert.Equal("dotnet restore ForgeTrust.AppSurface.slnx --locked-mode", restore["run"].AsScalar());
        Assert.True(IndexOf(steps, sdk) < IndexOf(steps, selection));
        Assert.True(IndexOf(steps, selection) < IndexOf(steps, restore));
        const string proofStepName = "Verify packed Durable consumers";
        var proof = FindStep(steps, proofStepName);
        Assert.Equal("./Durable/verify-packed-consumers.sh", proof["run"].AsScalar());
        Assert.DoesNotContain(new YamlScalarNode("continue-on-error"), proof.Children.Keys);
        Assert.DoesNotContain(new YamlScalarNode("if"), proof.Children.Keys);
        Assert.True(IndexOf(steps, restore) < IndexOf(steps, proof));
        Assert.DoesNotContain(proofStepName, build["steps"].AsSequence().Select(step => step.AsMapping()["name"].AsScalar()));
    }

    [Fact]
    public void PathPolicyRunsOnTheExactPullRequestHeadIndependentlyOfCoverage()
    {
        var jobs = _buildWorkflow["jobs"].AsMapping();
        var routeJob = jobs["path-policy-route"].AsMapping();
        Assert.Equal("${{ github.event_name == 'pull_request' }}", routeJob["if"].AsScalar());
        Assert.Equal("15", routeJob["timeout-minutes"].AsScalar());
        Assert.False(routeJob.Children.ContainsKey(new YamlScalarNode("needs")));
        Assert.Equal("${{ steps.route.outputs.route }}", routeJob["outputs"].AsMapping()["route"].AsScalar());
        Assert.Equal("read", routeJob["permissions"].AsMapping()["contents"].AsScalar());
        var routeSteps = routeJob["steps"].AsSequence();
        var routeCheckout = FindStep(routeSteps, "Checkout exact event head with full history");
        Assert.Equal("actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1", routeCheckout["uses"].AsScalar());
        Assert.Equal("${{ github.event.pull_request.head.sha }}", routeCheckout["with"].AsMapping()["ref"].AsScalar());
        Assert.Equal("0", routeCheckout["with"].AsMapping()["fetch-depth"].AsScalar());
        Assert.Equal("false", routeCheckout["with"].AsMapping()["persist-credentials"].AsScalar());
        var routeStep = FindStep(routeSteps, "Route broad path-policy inputs");
        Assert.Equal("route", routeStep["id"].AsScalar());
        Assert.Equal("bash", routeStep["shell"].AsScalar());
        var routeBuild = FindStep(routeSteps, "Restore and build validator");
        Assert.Equal(BuildLockedValidatorInvocation, routeBuild["run"].AsScalar());
        Assert.Equal("pwsh", routeBuild["shell"].AsScalar());
        Assert.True(IndexOf(routeSteps, FindStep(routeSteps, "Select exact coverage SDK")) < IndexOf(routeSteps, routeBuild));
        Assert.True(IndexOf(routeSteps, routeBuild) < IndexOf(routeSteps, routeStep));
        var routeScript = routeStep["run"].AsScalar();
        Assert.Contains("--event-file \"$GITHUB_EVENT_PATH\" --event-name pull_request --phase plan --reports", routeScript);
        Assert.Contains("sha256sum", routeScript);
        Assert.Contains("validator_hash=$digest", routeScript);
        Assert.Equal("${{ steps.route.outputs.validator_hash }}", routeJob["outputs"].AsMapping()["validator_hash"].AsScalar());
        var validatorUpload = FindStep(routeSteps, "Upload locked path-policy validator");
        Assert.True(IndexOf(routeSteps, routeStep) < IndexOf(routeSteps, validatorUpload));
        Assert.Equal("error", validatorUpload["with"].AsMapping()["if-no-files-found"].AsScalar());
        Assert.Equal("path-validator-${{ github.run_id }}-${{ github.run_attempt }}", validatorUpload["with"].AsMapping()["name"].AsScalar());

        var expectedShards = PathPolicyShard.Names;
        var headJob = jobs["path-policy-head"].AsMapping();
        Assert.Equal(["path-policy-route"], headJob["needs"].AsSequence().Select(node => node.AsScalar()));
        Assert.Equal("${{ needs.path-policy-route.outputs.route == 'distributed' }}", headJob["if"].AsScalar());
        Assert.Equal(expectedShards, headJob["strategy"].AsMapping()["matrix"].AsMapping()["shard"].AsSequence().Select(node => node.AsScalar()));
        var baseJob = jobs["path-policy-base"].AsMapping();
        Assert.Equal(["path-policy-route"], baseJob["needs"].AsSequence().Select(node => node.AsScalar()));
        Assert.Equal("${{ needs.path-policy-route.outputs.route == 'distributed' }}", baseJob["if"].AsScalar());
        Assert.DoesNotContain("always()", baseJob["if"].AsScalar(), StringComparison.Ordinal);
        Assert.Equal(expectedShards, baseJob["strategy"].AsMapping()["matrix"].AsMapping()["shard"].AsSequence().Select(node => node.AsScalar()));

        var job = jobs["path-policy"].AsMapping();
        Assert.Equal("Pull request filesystem path policy", job["name"].AsScalar());
        Assert.Equal("${{ always() && github.event_name == 'pull_request' }}", job["if"].AsScalar());
        Assert.Equal("90", job["timeout-minutes"].AsScalar());
        Assert.Equal(["path-policy-route", "path-policy-head", "path-policy-base"], job["needs"].AsSequence().Select(node => node.AsScalar()));
        Assert.False(job.Children.ContainsKey(new YamlScalarNode("continue-on-error")));
        var permissions = job["permissions"].AsMapping();
        Assert.Single(permissions.Children);
        Assert.Equal("read", permissions["contents"].AsScalar());
        Assert.DoesNotContain("secrets.", job.ToString(), StringComparison.Ordinal);

        var steps = job["steps"].AsSequence();
        var routeGate = FindStep(steps, "Verify path-policy route and required workers");
        Assert.Equal("${{ always() }}", routeGate["if"].AsScalar());
        Assert.Contains("PATH_POLICY_ROUTE_RESULT", routeGate["env"].AsMapping().Children.Keys.Select(node => node.AsScalar()));
        Assert.Contains("PATH_POLICY_HEAD_RESULT", routeGate["env"].AsMapping().Children.Keys.Select(node => node.AsScalar()));
        Assert.Contains("PATH_POLICY_BASE_RESULT", routeGate["env"].AsMapping().Children.Keys.Select(node => node.AsScalar()));
        Assert.Contains("$PATH_POLICY_ROUTE_RESULT\" != success", routeGate["run"].AsScalar());
        Assert.Contains("$PATH_POLICY_HEAD_RESULT\" != success", routeGate["run"].AsScalar());
        Assert.Contains("$PATH_POLICY_BASE_RESULT\" != success", routeGate["run"].AsScalar());

        foreach (var worker in new[] { (Name: "path-policy-head", Phase: "head"), (Name: "path-policy-base", Phase: "base") })
        {
            var workerJob = jobs[worker.Name].AsMapping();
            Assert.Single(workerJob["permissions"].AsMapping().Children);
            Assert.Equal("read", workerJob["permissions"].AsMapping()["contents"].AsScalar());
            Assert.False(workerJob.Children.ContainsKey(new YamlScalarNode("continue-on-error")));
            var workerSteps = workerJob["steps"].AsSequence();
            var checkout = FindStep(workerSteps, "Checkout exact event head with full history");
            Assert.Equal("actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1", checkout["uses"].AsScalar());
            Assert.Equal("${{ github.event.pull_request.head.sha }}", checkout["with"].AsMapping()["ref"].AsScalar());
            Assert.Equal("0", checkout["with"].AsMapping()["fetch-depth"].AsScalar());
            Assert.Equal("false", checkout["with"].AsMapping()["persist-credentials"].AsScalar());
            var baseline = FindStep(workerSteps, "Fetch the historical Config fixture baseline");
            Assert.Equal("bash", baseline["shell"].AsScalar());
            Assert.False(baseline.Children.ContainsKey(new YamlScalarNode("if")));
            Assert.True(IndexOf(workerSteps, checkout) < IndexOf(workerSteps, baseline));
            Assert.Contains("baseline=$(<tests/config-key-compatibility/baseline-commit.txt)", baseline["run"].AsScalar());
            Assert.Contains("git fetch --no-tags origin \"$baseline\"", baseline["run"].AsScalar());
            Assert.False(baseline.Children.ContainsKey(new YamlScalarNode("continue-on-error")));
            var sdk = FindStep(workerSteps, "Setup .NET SDK");
            Assert.Equal("actions/setup-dotnet@a98b56852c35b8e3190ac28c8c2271da59106c68", sdk["uses"].AsScalar());
            Assert.Equal("${{ env.COVERAGE_SDK_VERSION }}", sdk["with"].AsMapping()["dotnet-version"].AsScalar());
            var select = FindStep(workerSteps, "Select exact coverage SDK");
            var aspire = FindStep(workerSteps, "Prepare pinned Aspire CLI bundle");
            var download = FindStep(workerSteps, "Download locked path-policy validator");
            var verify = FindStep(workerSteps, "Verify locked path-policy validator");
            Assert.True(IndexOf(workerSteps, sdk) < IndexOf(workerSteps, select));
            Assert.Equal(AspireBundleInstallerCommand, aspire["run"].AsScalar());
            Assert.Equal(validatorUpload["with"].AsMapping()["name"].AsScalar(), download["with"].AsMapping()["name"].AsScalar());
            Assert.Equal("${{ needs.path-policy-route.outputs.validator_hash }}", verify["env"].AsMapping()["VALIDATOR_HASH"].AsScalar());
            Assert.Equal("${{ needs.path-policy-route.outputs.validator_file }}", verify["env"].AsMapping()["VALIDATOR_FILE"].AsScalar());
            var verifyScript = verify["run"].AsScalar();
            Assert.Contains("sha256sum --check -", verifyScript);
            Assert.True(verifyScript.IndexOf("sha256sum --check -", StringComparison.Ordinal) < verifyScript.IndexOf("tar -xf", StringComparison.Ordinal));
            var workerCheck = FindStep(workerSteps, worker.Phase == "head" ? "Check head path-policy shard" : "Check base path-policy shard");
            Assert.True(IndexOf(workerSteps, select) < IndexOf(workerSteps, aspire));
            Assert.True(IndexOf(workerSteps, aspire) < IndexOf(workerSteps, download));
            Assert.True(IndexOf(workerSteps, download) < IndexOf(workerSteps, verify));
            Assert.True(IndexOf(workerSteps, verify) < IndexOf(workerSteps, workerCheck));
            Assert.True(IndexOf(workerSteps, baseline) < IndexOf(workerSteps, workerCheck));
            Assert.Contains($"--phase {worker.Phase} --shard \"${{{{ matrix.shard }}}}\" --reports \"$RUNNER_TEMP/path-reports\"", workerCheck["run"].AsScalar());
            var upload = FindStep(workerSteps, $"Upload same-attempt {worker.Phase} path-policy report");
            Assert.Equal("actions/upload-artifact@043fb46d1a93c77aae656e7c1c64a875d1fc6a0a", upload["uses"].AsScalar());
            Assert.Contains("${{ github.run_id }}-${{ github.run_attempt }}-${{ matrix.shard }}", upload["with"].AsMapping()["name"].AsScalar());
            Assert.Equal("error", upload["with"].AsMapping()["if-no-files-found"].AsScalar());
            Assert.False(upload["with"].AsMapping().Children.ContainsKey(new YamlScalarNode("overwrite")));
        }

        var headSteps = jobs["path-policy-head"].AsMapping()["steps"].AsSequence();
        var baseSteps = jobs["path-policy-base"].AsMapping()["steps"].AsSequence();
        foreach (var sharedStepName in new[]
        {
            "Checkout exact event head with full history", "Fetch the historical Config fixture baseline", "Setup .NET SDK",
            "Select exact coverage SDK", "Prepare pinned Aspire CLI bundle", "Download locked path-policy validator",
            "Verify locked path-policy validator",
        })
        {
            Assert.Same(FindStep(headSteps, sharedStepName), FindStep(baseSteps, sharedStepName));
            Assert.Same(FindStep(headSteps, sharedStepName), FindStep(steps, sharedStepName));
        }

        Assert.DoesNotContain(baseSteps, step => step.AsMapping()["name"].AsScalar().Contains("head path-policy reports", StringComparison.Ordinal));
        var finalDownload = FindStep(steps, "Download all same-attempt path-policy reports");
        Assert.Equal("actions/download-artifact@3e5f45b2cfb9172054b4087a40e8e0b5a5461e7c", finalDownload["uses"].AsScalar());
        Assert.Equal("path-policy-*-${{ github.run_id }}-${{ github.run_attempt }}-*", finalDownload["with"].AsMapping()["pattern"].AsScalar());

        var checkStep = FindStep(steps, "Check pull request path policy");
        var check = checkStep["run"].AsScalar();
        Assert.Contains("dotnet \"$VALIDATOR_DLL\" path-policy --repository \"$GITHUB_WORKSPACE\" --event-file \"$GITHUB_EVENT_PATH\" --event-name pull_request", check);
        Assert.Contains("--phase verify --reports \"$RUNNER_TEMP/path-reports\"", check);
        Assert.True(IndexOf(steps, FindStep(steps, "Verify locked path-policy validator")) < IndexOf(steps, checkStep));

        foreach (var name in new[] { "coverage-evidence-plan", "coverage-cli-candidate", "coverage-security-platform", "packed-durable-consumers", "coverage-collection", "build" })
        {
            if (jobs[name].AsMapping().Children.TryGetValue(new YamlScalarNode("needs"), out var needs))
                Assert.DoesNotContain("path-policy", needs.AsSequence().Select(node => node.AsScalar()));
        }
    }

    [Fact]
    public void InstalledCoverageCandidateAndConsumersUseTheSameEventHead()
    {
        var expected = EventHeadExpression;
        var repository = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
        var installerPath = TestPathUtils.PathUnder(repository, ".github", "scripts", "install-coverage-candidate.ps1");
        Assert.True(File.Exists(installerPath));
        var installer = File.ReadAllText(installerPath);
        Assert.Contains("$manifest.commit -ne $env:COVERAGE_SOURCE_COMMIT", installer, StringComparison.Ordinal);
        Assert.Contains("$manifest.commit -ne $commit", installer, StringComparison.Ordinal);
        Assert.Contains("$manifest.tree -ne $tree", installer, StringComparison.Ordinal);
        var jobs = _buildWorkflow["jobs"].AsMapping();
        var environment = _buildWorkflow["env"].AsMapping();
        Assert.Equal(expected, environment["COVERAGE_SOURCE_COMMIT"].AsScalar());
        Assert.Equal("coverage-candidate-feed", environment["COVERAGE_CLI_CANDIDATE_FEED_NAME"].AsScalar());
        const string artifactName = "coverage-cli-candidate-${{ needs.coverage-evidence-plan.outputs.evidence_attempt }}";
        const string feedPath = "${{ runner.temp }}/${{ env.COVERAGE_CLI_CANDIDATE_FEED_NAME }}";
        foreach (var (name, consumer) in new (string Name, string? Consumer)[]
        {
            ("coverage-cli-candidate", null),
            ("coverage-security-platform", "Attest successful native coverage evidence"),
            ("coverage-collection", "Collect solution coverage"),
            ("build", "Run solution coverage and gate"),
        })
        {
            var job = jobs[name].AsMapping();
            var steps = job["steps"].AsSequence();
            var checkout = FindStep(steps, "Checkout code")["with"].AsMapping();
            Assert.Equal(expected, checkout["ref"].AsScalar());
            Assert.Equal("0", checkout["fetch-depth"].AsScalar());
            if (consumer is null)
            {
                Assert.Contains("requires_coverage == 'true'", job["if"].AsScalar());
                var pack = FindStep(steps, "Pack source and SDK bound candidate CLI")["run"].AsScalar();
                Assert.Contains("test \"$source_commit\" = \"$COVERAGE_SOURCE_COMMIT\"", pack);
                Assert.Contains("candidate_feed=\"$RUNNER_TEMP/$COVERAGE_CLI_CANDIDATE_FEED_NAME\"", pack);
                var upload = FindStep(steps, "Upload same-run candidate CLI package");
                Assert.StartsWith("actions/upload-artifact@", upload["uses"].AsScalar());
                Assert.Equal(artifactName, upload["with"].AsMapping()["name"].AsScalar());
                Assert.Equal(feedPath, upload["with"].AsMapping()["path"].AsScalar());
            }
            else
            {
                Assert.Contains("coverage-cli-candidate", job["needs"].AsSequence().Select(node => node.AsScalar()));
                var download = FindStep(steps, "Download same-source CLI candidate package");
                var install = FindStep(steps, "Verify and install candidate CLI");
                Assert.StartsWith("actions/download-artifact@", download["uses"].AsScalar());
                Assert.Equal(artifactName, download["with"].AsMapping()["name"].AsScalar());
                Assert.Equal(feedPath, download["with"].AsMapping()["path"].AsScalar());
                Assert.Equal("pwsh", install["shell"].AsScalar());
                Assert.Equal("./.github/scripts/install-coverage-candidate.ps1", install["run"].AsScalar());
                Assert.True(IndexOf(steps, download) < IndexOf(steps, install));
                Assert.True(IndexOf(steps, install) < IndexOf(steps, FindStep(steps, consumer)));
            }
        }
    }

    [Fact]
    public void KeycloakCoverageWorkerRelocationStillExcludesDefaultGeneratedDirectories()
    {
        var repository = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
        var props = XDocument.Load(TestPathUtils.PathUnder(repository, "Directory.Build.props"));
        var worker = Assert.Single(props.Descendants("PropertyGroup"), group =>
            ((string?)group.Attribute("Condition"))?.Contains("AppSurfaceKeycloakWorkerBuildRoot", StringComparison.Ordinal) == true);

        Assert.Contains("ForgeTrust.AppSurface.Auth.Aspire.Keycloak.RealmReadyWorker", (string)worker.Attribute("Condition")!);
        Assert.Equal("$(AppSurfaceKeycloakWorkerBuildRoot)/bin/", (string?)worker.Element("BaseOutputPath"));
        Assert.Equal("$(AppSurfaceKeycloakWorkerBuildRoot)/obj/", (string?)worker.Element("BaseIntermediateOutputPath"));
        var project = XDocument.Load(TestPathUtils.PathUnder(repository, "Auth", "ForgeTrust.AppSurface.Auth.Aspire.Keycloak",
            "realm-ready", "ForgeTrust.AppSurface.Auth.Aspire.Keycloak.RealmReadyWorker.csproj"));
        var relocated = Assert.Single(project.Descendants("PropertyGroup"), group =>
            (string?)group.Attribute("Condition") == "'$(AppSurfaceKeycloakWorkerBuildRoot)' != ''");
        var exclusions = ((string?)relocated.Element("DefaultItemExcludes"))?.Split(';');
        Assert.NotNull(exclusions);
        Assert.Contains("$(DefaultItemExcludes)", exclusions);
        Assert.Contains("bin/**", exclusions);
        Assert.Contains("obj/**", exclusions);
    }

    [Fact]
    public void CoverageCandidateWorkflowContractsFailBeforePackingAndUploading()
    {
        var repository = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
        Assert.True(File.Exists(TestPathUtils.PathUnder(repository, "tests", "coverage-candidate", "install-coverage-candidate.tests.ps1")));
        Assert.True(File.Exists(TestPathUtils.PathUnder(repository, "tests", "coverage-native-failure", "contracts.ps1")));
        Assert.True(File.Exists(TestPathUtils.PathUnder(repository, "tests", "coverage-v3-fanin", "verifier.tests.sh")));

        var steps = _buildWorkflow["jobs"].AsMapping()["coverage-cli-candidate"].AsMapping()["steps"].AsSequence();
        var contracts = FindStep(steps, "Test coverage candidate workflow contracts");
        Assert.Equal("pwsh", contracts["shell"].AsScalar());
        Assert.False(contracts.Children.ContainsKey(new YamlScalarNode("if")));
        Assert.False(contracts.Children.ContainsKey(new YamlScalarNode("continue-on-error")));

        var command = contracts["run"].AsScalar();
        Assert.Contains("$ErrorActionPreference = 'Stop'", command);
        const string candidateTests = "& ./tests/coverage-candidate/install-coverage-candidate.tests.ps1";
        const string nativeFailureTests = "& ./tests/coverage-native-failure/contracts.ps1";
        var candidateTestsIndex = command.IndexOf(candidateTests, StringComparison.Ordinal);
        var nativeFailureTestsIndex = command.IndexOf(nativeFailureTests, StringComparison.Ordinal);
        Assert.True(candidateTestsIndex >= 0);
        Assert.True(nativeFailureTestsIndex > candidateTestsIndex);

        var verifierTests = FindStep(steps, "Test retained v3 fan-in verifier fixtures");
        Assert.Equal("bash", verifierTests["shell"].AsScalar());
        Assert.Equal("bash ./tests/coverage-v3-fanin/verifier.tests.sh", verifierTests["run"].AsScalar());
        Assert.False(verifierTests.Children.ContainsKey(new YamlScalarNode("if")));
        Assert.False(verifierTests.Children.ContainsKey(new YamlScalarNode("continue-on-error")));

        var pack = FindStep(steps, "Pack source and SDK bound candidate CLI");
        var upload = FindStep(steps, "Upload same-run candidate CLI package");
        Assert.True(IndexOf(steps, contracts) < IndexOf(steps, verifierTests));
        Assert.True(IndexOf(steps, verifierTests) < IndexOf(steps, pack));
        Assert.True(IndexOf(steps, pack) < IndexOf(steps, upload));
        foreach (var step in new[] { pack, upload })
        {
            Assert.False(step.Children.ContainsKey(new YamlScalarNode("if")));
            Assert.False(step.Children.ContainsKey(new YamlScalarNode("continue-on-error")));
        }
        Assert.Equal("error", upload["with"].AsMapping()["if-no-files-found"].AsScalar());
    }

    [Fact]
    public void KeycloakThemeEvidenceRunsReplayContractsBeforeSdkAndProof()
    {
        var steps = _buildWorkflow["jobs"].AsMapping()["keycloak-theme-evidence"].AsMapping()["steps"].AsSequence();
        var checkout = FindStep(steps, "Checkout code");
        var replayContracts = FindStep(steps, "Test Docker-free Keycloak replay contracts");
        var sdk = FindStep(steps, "Setup .NET SDK");
        var themeProof = FindStep(steps, "Prove the pinned sample theme image and disposable realm");

        Assert.Equal("python3 -B -m unittest discover -s tests/keycloak-identity-feasibility -p 'test_*.py'",
            replayContracts["run"].AsScalar());
        Assert.False(replayContracts.Children.ContainsKey(new YamlScalarNode("if")));
        Assert.False(replayContracts.Children.ContainsKey(new YamlScalarNode("continue-on-error")));
        Assert.True(IndexOf(steps, checkout) < IndexOf(steps, replayContracts));
        Assert.True(IndexOf(steps, replayContracts) < IndexOf(steps, sdk));
        Assert.True(IndexOf(steps, replayContracts) < IndexOf(steps, themeProof));
        var sdkInputs = sdk["with"].AsMapping();
        Assert.Equal("10.0.405", sdkInputs["dotnet-version"].AsScalar());
        var cacheLockfiles = sdkInputs["cache-dependency-path"].AsScalar()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Contains("Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak/packages.lock.json", cacheLockfiles);
        Assert.Contains($"{NativeCoverageProducerInventory.KeycloakAdapterTestDirectory}/packages.*.lock.json", cacheLockfiles);
        Assert.Contains("examples/auth-aspire-keycloak-apphost/packages.*.lock.json", cacheLockfiles);
    }

    [Fact]
    public void KeycloakThemeEvidenceRequiresThePackedSingleFileAndUpgradeProofs()
    {
        var repository = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
        Assert.True(File.Exists(TestPathUtils.PathUnder(repository, "tests", "keycloak-identity-feasibility", "verify-packed-worker-single-file.py")));
        Assert.True(File.Exists(TestPathUtils.PathUnder(repository, "tests", "keycloak-identity-feasibility", "verify-worker-consumer.py")));

        var steps = _buildWorkflow["jobs"].AsMapping()["keycloak-theme-evidence"].AsMapping()["steps"].AsSequence();
        var sdk = FindStep(steps, "Setup .NET SDK");
        var restore = FindStep(steps, "Restore focused Keycloak proof (locked)");
        var lifecycleProof = FindStep(steps, "Verify theme lifecycle contracts");
        var packedWorkerProof = FindStep(steps, "Verify packed single-file worker resolution and offline upgrade");
        var themeProof = FindStep(steps, "Prove the pinned sample theme image and disposable realm");

        Assert.Equal("bash", packedWorkerProof["shell"].AsScalar());
        Assert.Equal("python3 -B tests/keycloak-identity-feasibility/verify-packed-worker-single-file.py --dotnet \"$(command -v dotnet)\"",
            packedWorkerProof["run"].AsScalar());
        Assert.False(packedWorkerProof.Children.ContainsKey(new YamlScalarNode("if")));
        Assert.False(packedWorkerProof.Children.ContainsKey(new YamlScalarNode("continue-on-error")));
        Assert.True(IndexOf(steps, sdk) < IndexOf(steps, restore));
        Assert.True(IndexOf(steps, restore) < IndexOf(steps, lifecycleProof));
        Assert.True(IndexOf(steps, lifecycleProof) < IndexOf(steps, packedWorkerProof));
        Assert.True(IndexOf(steps, packedWorkerProof) < IndexOf(steps, themeProof));
    }

    [Fact]
    public void SelectedNativePackagesRetainInstalledCoverageAndMetadataRejectionProofs()
    {
        var steps = NativeJob["steps"].AsSequence();
        var pack = FindStep(steps, "Pack selected native producer input");
        var preparation = FindStep(steps, "Prepare shared neutral package feed");
        var proof = FindStep(steps, "Prove installed neutral coverage package and published application");
        var reuseProof = FindStep(steps, "Prove installed reuse tool and package-only prepared host");
        var rejection = FindStep(steps, "Reject case-varied engine version skew before proof output");
        Assert.True(IndexOf(steps, pack) < IndexOf(steps, preparation));
        Assert.True(IndexOf(steps, preparation) < IndexOf(steps, proof));
        Assert.True(IndexOf(steps, preparation) < IndexOf(steps, reuseProof));
        Assert.Contains("steps.pack.outcome == 'success'", preparation["if"].AsScalar());
        var preparationCommand = preparation["run"].AsScalar();
        var neutralFeedCommand = FindDotnetInvocation(preparationCommand, "pack-candidate-feed");
        AssertCommandOption(neutralFeedCommand, "--mode", "neutral");
        AssertCommandOption(neutralFeedCommand, "--repository", "$env:GITHUB_WORKSPACE");
        AssertCommandOption(neutralFeedCommand, "--output", "$env:NATIVE_PACKAGE_FEED");
        AssertCommandOption(neutralFeedCommand, "--version", "$env:PACKAGE_VERSION");
        AssertCommandOption(neutralFeedCommand, "--source-commit", "$env:SOURCE_COMMIT");
        AssertCommandOption(neutralFeedCommand, "--package", "$env:PACKAGE_PATH");
        var preparationEnvironment = preparation["env"].AsMapping();
        Assert.Equal(NativeNeutralFeed, preparationEnvironment["NATIVE_PACKAGE_FEED"].AsScalar());
        Assert.Equal("${{ steps.diff.outputs.source_commit }}", preparationEnvironment["SOURCE_COMMIT"].AsScalar());
        Assert.Equal("${{ steps.pack.outputs.package }}", preparationEnvironment["PACKAGE_PATH"].AsScalar());
        Assert.Equal("${{ steps.pack.outputs.version }}", preparationEnvironment["PACKAGE_VERSION"].AsScalar());
        Assert.True(IndexOf(steps, proof) < IndexOf(steps, rejection));
        Assert.Contains("steps.pack.outcome == 'success'", rejection["if"].AsScalar());
        foreach (var step in new[] { proof, reuseProof })
        {
            Assert.Equal("${{ !cancelled() && steps.prepare-neutral-feed.outcome == 'success' }}", step["if"].AsScalar());
            var env = step["env"].AsMapping();
            Assert.Equal(NativeNeutralFeed, env["NATIVE_PACKAGE_FEED"].AsScalar());
            Assert.Equal("${{ steps.prepare-neutral-feed.outputs.version }}", env["NATIVE_PACKAGE_VERSION"].AsScalar());
        }
        var neutralProofCommand = FindDotnetInvocation(proof["run"].AsScalar(), "--package-proof");
        Assert.Equal(NativeNeutralProof, proof["env"].AsMapping()["NATIVE_PACKAGE_PROOF"].AsScalar());
        AssertCommandOption(neutralProofCommand, "--feed", "$env:NATIVE_PACKAGE_FEED");
        AssertCommandOption(neutralProofCommand, "--version", "$env:NATIVE_PACKAGE_VERSION");
        AssertCommandOption(neutralProofCommand, "--output", "$env:NATIVE_PACKAGE_PROOF");

        var reuseCommand = reuseProof["run"].AsScalar();
        Assert.Contains("& ./.github/scripts/new-packed-reuse-root.ps1", reuseCommand, StringComparison.Ordinal);
        Assert.Contains("Add-Content -LiteralPath $env:GITHUB_OUTPUT -Value \"proof-path=$proof\"", reuseCommand, StringComparison.Ordinal);
        Assert.Contains("$validation = $env:VALIDATOR_DLL", reuseCommand, StringComparison.Ordinal);
        var extendFeedCommand = FindDotnetInvocation(reuseCommand, "pack-candidate-feed");
        AssertCommandOption(extendFeedCommand, "--mode", "extend-neutral");
        AssertCommandOption(extendFeedCommand, "--repository", "$env:GITHUB_WORKSPACE");
        AssertCommandOption(extendFeedCommand, "--output", "$env:NATIVE_PACKAGE_FEED");
        AssertCommandOption(extendFeedCommand, "--version", "$env:NATIVE_PACKAGE_VERSION");
        AssertCommandOption(extendFeedCommand, "--source-commit", "$env:SOURCE_COMMIT");
        var reuseProofCommand = FindDotnetInvocation(reuseCommand, "reuse-package-proof");
        AssertCommandOption(reuseProofCommand, "--feed", "$env:NATIVE_PACKAGE_FEED");
        AssertCommandOption(reuseProofCommand, "--version", "$env:NATIVE_PACKAGE_VERSION");
        AssertCommandOption(reuseProofCommand, "--source-commit", "$env:SOURCE_COMMIT");
        AssertCommandOption(reuseProofCommand, "--dotnet", "(Get-Command dotnet).Source");
        AssertCommandOption(reuseProofCommand, "--output", "$proof");
        Assert.True(reuseCommand.IndexOf(extendFeedCommand, StringComparison.Ordinal) < reuseCommand.IndexOf(reuseProofCommand, StringComparison.Ordinal));
        Assert.Equal("${{ steps.diff.outputs.source_commit }}", reuseProof["env"].AsMapping()["SOURCE_COMMIT"].AsScalar());
        Assert.Contains("$LASTEXITCODE -eq 0 -or (Test-Path $output)", rejection["run"].AsScalar());
        Assert.Contains("<repository type='git' commit='$candidateCommit'/>", rejection["run"].AsScalar());
        Assert.Contains("coverage.private-dependency-invalid", rejection["run"].AsScalar());
        var lifecycle = FindStep(steps, "Test native lifecycle contracts for selected producers")["run"].AsScalar();
        Assert.Contains("FullyQualifiedName~EvidenceReusePackageProofTests", lifecycle);
        var upload = FindStep(steps, "Preserve evidence inputs, plan, proof, and artifacts")["with"].AsMapping()["path"].AsScalar();
        Assert.Contains("${{ steps.native-evidence-paths.outputs.neutral-feed }}/pack-logs/pack-*.log", upload);
        Assert.Contains("${{ steps.native-evidence-paths.outputs.neutral-proof }}/proof.json", upload);
        Assert.DoesNotContain(NativeReuseProof, upload, StringComparison.Ordinal);
        var packedUpload = FindStep(steps, "Preserve packed reuse acceptance proof");
        Assert.Equal("${{ always() && steps.reuse-package-proof.outputs.proof-path != '' }}", packedUpload["if"].AsScalar());
        var packedPaths = packedUpload["with"].AsMapping()["path"].AsScalar()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        const string packedRoot = "${{ steps.reuse-package-proof.outputs.proof-path }}/";
        Assert.All(packedPaths, path => Assert.StartsWith(packedRoot, path, StringComparison.Ordinal));
        Assert.Contains(packedRoot + "packed-progress.jsonl", packedPaths);
        Assert.Contains(packedRoot + "proof.json", packedPaths);
        Assert.Contains(packedRoot + "*.log", packedPaths);
    }

    [Fact]
    public void NativeLaneSummaryLinksAvailableEvidenceArtifacts()
    {
        var steps = NativeJob["steps"].AsSequence();
        Assert.Equal("upload-packed-reuse", FindStep(steps, "Preserve packed reuse acceptance proof")["id"].AsScalar());
        var summary = FindStep(steps, "Write lane summary");
        var environment = summary["env"].AsMapping();
        Assert.Equal("${{ steps.upload.outputs.artifact-url }}", environment["ARTIFACT_URL"].AsScalar());
        Assert.Equal("${{ steps.upload-packed-reuse.outputs.artifact-url }}", environment["PACKED_REUSE_ARTIFACT_URL"].AsScalar());
        var script = summary["run"].AsScalar();
        var artifactUrls = new[] { "ARTIFACT_URL", "PACKED_REUSE_ARTIFACT_URL" }
            .Select(variable => Regex.Escape($"$env:{variable}"));
        foreach (var url in artifactUrls)
        {
            Assert.Matches(
                $$"""(?im)^[ \t]*if\s*\(\s*{{url}}\s*\)\s*\{\s*\$lines\.Add\s*\(\s*"[^"]*{{url}}(?!\w)[^"]*"\s*\)\s*\}""",
                script);
        }
    }

    [Fact]
    public void CollectionOverlapsNativeAndPackedChecksWhileFinalAcceptanceStillRequiresBoth()
    {
        var jobs = _buildWorkflow["jobs"].AsMapping();
        var collection = jobs["coverage-collection"].AsMapping();
        Assert.Equal(["coverage-evidence-plan", "coverage-cli-candidate", "observation-worker-qualification"], collection["needs"].AsSequence().Select(node => node.AsScalar()));
        Assert.Contains("needs.coverage-evidence-plan.outputs.requires_coverage == 'true'", collection["if"].AsScalar());
        Assert.Contains("needs.coverage-cli-candidate.result == 'success'", collection["if"].AsScalar());
        var steps = collection["steps"].AsSequence();
        var node = FindStep(steps, "Setup Node.js");
        var browserIdentityTest = FindStep(steps, "Test supervised browser identity feasibility");
        Assert.Equal("24", node["with"].AsMapping()["node-version"].AsScalar());
        Assert.Equal("node --test tests/keycloak-identity-feasibility/supervised-browser.test.mjs",
            browserIdentityTest["run"].AsScalar());
        Assert.Equal(IndexOf(steps, node) + 1, IndexOf(steps, browserIdentityTest));
        var candidateInstall = FindStep(steps, "Verify and install candidate CLI");
        var collect = FindStep(steps, "Collect solution coverage");
        Assert.True(IndexOf(steps, FindStep(steps, "Verify Cloud Run execution fixture comparisons")) < IndexOf(steps, collect));
        Assert.True(IndexOf(steps, candidateInstall) < IndexOf(steps, collect));
        Assert.Contains("needs.coverage-evidence-plan.outputs.requires_solution_coverage == 'true'", candidateInstall["if"].AsScalar());
        Assert.Contains("requires_solution_coverage == 'true'", collect["if"].AsScalar());
        Assert.Contains("collect-coverage --repository ", collect["run"].AsScalar());
        Assert.DoesNotContain("--operation", collect["run"].AsScalar(), StringComparison.Ordinal);
        Assert.Contains("--coverage-cli \"$COVERAGE_CLI_PATH\"", collect["run"].AsScalar());
        Assert.Equal("${{ needs.coverage-evidence-plan.outputs.include_keycloak_native_coverage }}",
            collect["env"].AsMapping()["COVERAGE_INCLUDE_KEYCLOAK"].AsScalar());
        Assert.Contains("if [[ \"$COVERAGE_INCLUDE_KEYCLOAK\" == \"true\" ]]; then\n  args+=(--include-keycloak-native true)", collect["run"].AsScalar());
        const string timingFile = "\"$RUNNER_TEMP/coverage-schedule/timings.json\"";
        Assert.Matches(
            $@"if \[\[ -f {Regex.Escape(timingFile)} \]\]; then\s+args\+=\(--coverage-schedule-timings {Regex.Escape(timingFile)}\)",
            collect["run"].AsScalar());
        Assert.DoesNotContain("--native-coverage-directory", collect["run"].AsScalar());
        var history = FindStep(steps, "Restore advisory coverage scheduling history");
        var contracts = FindStep(steps, "Test C# coverage scheduling history contracts");
        Assert.Equal("dotnet run --file tests/coverage-schedule-history/contracts.cs", contracts["run"].AsScalar());
        Assert.Equal($"dotnet run --file .github/scripts/coverage-schedule-history.cs -- restore --output {timingFile}", history["run"].AsScalar());
        Assert.True(IndexOf(steps, contracts) < IndexOf(steps, history));
        Assert.True(IndexOf(steps, history) < IndexOf(steps, collect));
        Assert.Equal("${{ github.token }}", history["env"].AsMapping()["GH_TOKEN"].AsScalar());
        Assert.Equal("${{ github.event.repository.default_branch }}", history["env"].AsMapping()["GITHUB_DEFAULT_BRANCH"].AsScalar());
        var upload = FindStep(steps, "Preserve same-attempt coverage collection");
        Assert.Contains("success()", upload["if"].AsScalar());
        Assert.Equal("solution-coverage-collection-${{ needs.coverage-evidence-plan.outputs.evidence_attempt }}", upload["with"].AsMapping()["name"].AsScalar());
        Assert.Equal("solution-coverage-collection",
            _buildWorkflow["env"].AsMapping()["COVERAGE_COLLECTION_DIRECTORY_NAME"].AsScalar());
        const string collectionPath = "${{ runner.temp }}/${{ env.COVERAGE_COLLECTION_DIRECTORY_NAME }}";
        const string collectionShellPath = "$RUNNER_TEMP/$COVERAGE_COLLECTION_DIRECTORY_NAME";
        Assert.Contains($"--output \"{collectionShellPath}\"", collect["run"].AsScalar());
        Assert.Equal(collectionPath, upload["with"].AsMapping()["path"].AsScalar());
        var diagnostics = FindStep(steps, "Upload test-result diagnostics");
        Assert.Equal(collectionPath + "/**", diagnostics["with"].AsMapping()["path"].AsScalar().TrimEnd());
        const string summaryStepName = "Publish bounded test-result and slow-test diagnostics summary";
        var diagnosticsSummary = FindStep(steps, summaryStepName);
        Assert.Equal("${{ always() && !cancelled() && needs.coverage-evidence-plan.outputs.requires_solution_coverage == 'true' }}",
            diagnosticsSummary["if"].AsScalar());
        var summaryCommand = diagnosticsSummary["run"].AsScalar();
        Assert.Contains($"diagnostics_markdown=\"{collectionShellPath}/coverage/slow-test-diagnostics.md\"",
            summaryCommand);
        Assert.Contains("Test-result and slow-test diagnostics were truncated in this summary", summaryCommand);
        Assert.Contains("""Download the \`coverage-collection-diagnostics\` artifact for the complete report.""", summaryCommand);
        const string junitUploadName = "Upload test results to Codecov";
        var testResults = FindStep(steps, junitUploadName);
        Assert.Equal("${{ always() && !cancelled() && needs.coverage-evidence-plan.outputs.requires_solution_coverage == 'true' && env.CODECOV_TOKEN_PRESENT == 'true' }}",
            testResults["if"].AsScalar());
        Assert.Equal("${{ secrets.CODECOV_TOKEN != '' }}", collection["env"].AsMapping()["CODECOV_TOKEN_PRESENT"].AsScalar());
        var testResultsInputs = testResults["with"].AsMapping();
        Assert.Equal(collectionPath + "/coverage/junit-*.xml", testResultsInputs["files"].AsScalar());
        Assert.Equal("test_results", testResultsInputs["report_type"].AsScalar());
        var build = jobs["build"].AsMapping();
        var gateSteps = build["steps"].AsSequence();
        var gateStepNames = gateSteps.Select(step => step.AsMapping()["name"].AsScalar()).ToArray();
        Assert.DoesNotContain(junitUploadName, gateStepNames);
        Assert.DoesNotContain(summaryStepName, gateStepNames);
        var download = FindStep(gateSteps, "Download same-attempt coverage collection");
        Assert.Equal(upload["with"].AsMapping()["name"].AsScalar(), download["with"].AsMapping()["name"].AsScalar());
        Assert.Equal(collectionPath, download["with"].AsMapping()["path"].AsScalar());
        Assert.DoesNotContain(new YamlScalarNode("run-id"), download["with"].AsMapping().Children.Keys);
        Assert.Contains($"--coverage-collection \"{collectionShellPath}\"",
            FindStep(gateSteps, "Run solution coverage and gate")["run"].AsScalar());
        var qualification = FindStep(gateSteps, "Verify retained v3 fan-in qualification");
        Assert.Equal("${{ needs.coverage-evidence-plan.outputs.native_coverage_inventory }}",
            qualification["env"].AsMapping()["COVERAGE_NATIVE_INVENTORY"].AsScalar());
        Assert.DoesNotContain(new YamlScalarNode("continue-on-error"), qualification.Children.Keys);
        var timings = FindStep(steps, "Publish advisory coverage scheduling timings");
        Assert.Equal(collectionPath + "/coverage/timings.json", timings["with"].AsMapping()["path"].AsScalar());
        Assert.Contains("github.event_name == 'push'", timings["if"].AsScalar());
        Assert.Contains("github.ref == 'refs/heads/main'", timings["if"].AsScalar());
    }

    [Fact]
    public void ObservationQualificationUsesTheCheckedInHarnessAndRunsWithoutCoverage()
    {
        var repository = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
        var qualification = LoadWorkflow(repository, "observation-worker.yml");
        var job = qualification["jobs"].AsMapping()["worker-selector"].AsMapping();
        Assert.DoesNotContain(new YamlScalarNode("if"), job.Children.Keys);
        var workers = job["steps"].AsSequence();
        var bind = FindStep(workers, "Bind the complete current source and fixed selector");
        var execute = FindStep(workers, "Execute the fixed genuine Linux procedure with its original clocks");
        Assert.DoesNotContain(new YamlScalarNode("if"), bind.Children.Keys);
        Assert.DoesNotContain(new YamlScalarNode("if"), execute.Children.Keys);
        const string project = "ForgeTrust.AppSurface.Evidence.Observation.Qualification";
        const string nativeRoot = $"tools/{project}/native";
        var discovery = bind["run"].AsScalar();
        Assert.Contains($"Path('{nativeRoot}').resolve()", discovery);
        Assert.Contains("loader.discover(str(root), pattern='test_*.py')", discovery);
        Assert.Contains("suite.countTestCases() == 0", discovery);
        var commands = workers.Select(node => node.AsMapping())
            .Where(step => step.Children.ContainsKey(new YamlScalarNode("run")))
            .Select(step => step["run"].AsScalar()).ToArray();
        foreach (var entry in new[] { "capture-source.py", "prepare-runtime.py", "publish.py", "run-native.py", "check-retention.py", "observation-coverage.py" })
        {
            Assert.True(File.Exists(TestPathUtils.PathUnder(repository, "tools", project, "native", entry)), entry);
            Assert.Contains(commands, command => command.Contains($"{nativeRoot}/{entry}", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void ObservationCoverageUsesTheCurrentBuildAttemptBeforeCollectionIsSealed()
    {
        var repository = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
        var qualification = LoadWorkflow(repository, "observation-worker.yml");
        Assert.Contains(new YamlScalarNode("workflow_call"), qualification["on"].AsMapping().Children.Keys);
        var input = qualification["on"].AsMapping()["workflow_call"].AsMapping()["inputs"]
            .AsMapping()["requires_solution_coverage"].AsMapping();
        Assert.Equal("true", input["required"].AsScalar());
        Assert.Equal("boolean", input["type"].AsScalar());
        Assert.Equal(EventHeadExpression, qualification["env"].AsMapping()["C1_SOURCE"].AsScalar());
        var workerJob = qualification["jobs"].AsMapping()["worker-selector"].AsMapping();
        Assert.Equal("None", workerJob["env"].AsMapping()["C1_SELECTOR"].AsScalar());
        Assert.DoesNotContain(new YamlScalarNode("strategy"), workerJob.Children.Keys);
        var workers = workerJob["steps"].AsSequence();
        var original = FindStep(workers, "Execute the fixed genuine Linux procedure with its original clocks");
        var pristine = FindStep(workers, "Retain current selector receipts and private diagnostics");
        var replay = FindStep(workers, "Measure supervisor and worker coverage in separate native replays");
        var upload = FindStep(workers, "Preserve same-attempt Observation native coverage");
        var checkout = workers[0].AsMapping();
        Assert.StartsWith("actions/checkout@", checkout["uses"].AsScalar(), StringComparison.Ordinal);
        Assert.Equal("${{ env.C1_SOURCE }}", checkout["with"].AsMapping()["ref"].AsScalar());
        Assert.Equal("false", checkout["with"].AsMapping()["persist-credentials"].AsScalar());
        Assert.True(IndexOf(workers, checkout) < IndexOf(workers, original));
        Assert.True(IndexOf(workers, original) < IndexOf(workers, pristine));
        Assert.True(IndexOf(workers, pristine) < IndexOf(workers, replay));
        Assert.True(IndexOf(workers, replay) < IndexOf(workers, upload));
        Assert.Contains("sudo --non-interactive /usr/bin/env -i", original["run"].AsScalar());
        Assert.Contains("/usr/bin/timeout --signal=KILL 900 /usr/bin/python3 -B", original["run"].AsScalar());
        Assert.Contains("status == 0 || status == 1", original["run"].AsScalar());
        Assert.Contains("steps.native.outputs.driver_returned == 'true'",
            FindStep(workers, "Validate bounded private artifacts")["if"].AsScalar());
        Assert.Contains("observation-coverage.py capture", replay["run"].AsScalar());
        const string collectCoverage = "${{ success() && inputs.requires_solution_coverage }}";
        Assert.Equal(collectCoverage, replay["if"].AsScalar());
        Assert.Equal(collectCoverage, upload["if"].AsScalar());

        var jobs = _buildWorkflow["jobs"].AsMapping();
        var caller = jobs["observation-worker-qualification"].AsMapping();
        Assert.Equal("./.github/workflows/observation-worker.yml", caller["uses"].AsScalar());
        Assert.Equal("${{ !cancelled() && (github.event_name == 'pull_request' || needs.coverage-evidence-plan.outputs.requires_coverage == 'true') }}",
            caller["if"].AsScalar());
        var planned = caller["with"].AsMapping()["requires_solution_coverage"].AsScalar();
        Assert.Equal("${{ needs.coverage-evidence-plan.outputs.requires_solution_coverage == 'true' }}", planned);
        var collection = jobs["coverage-collection"].AsMapping();
        Assert.EndsWith("&& (needs.observation-worker-qualification.result == 'success' || " +
            "(github.event_name != 'pull_request' && needs.coverage-evidence-plan.outputs.requires_coverage != 'true' && " +
            "needs.observation-worker-qualification.result == 'skipped')) }}", collection["if"].AsScalar(), StringComparison.Ordinal);
        var steps = collection["steps"].AsSequence();
        var download = FindStep(steps, "Download same-attempt Observation native coverage");
        var collect = FindStep(steps, "Collect solution coverage");
        Assert.True(IndexOf(steps, download) < IndexOf(steps, collect));
        Assert.Equal(planned, collect["if"].AsScalar());
        Assert.Equal(planned, download["if"].AsScalar());
        var transport = download["with"].AsMapping();
        var artifact = upload["with"].AsMapping()["name"].AsScalar();
        Assert.Equal("observation-coverage-None-${{ github.run_id }}-${{ github.run_attempt }}", artifact);
        Assert.Equal(artifact, transport["name"].AsScalar());
        Assert.Equal("${{ runner.temp }}/observation-coverage/" + artifact, transport["path"].AsScalar());
        Assert.DoesNotContain(new YamlScalarNode("merge-multiple"), transport.Children.Keys);
        Assert.DoesNotContain(new YamlScalarNode("run-id"), transport.Children.Keys);
        var collectCommand = collect["run"].AsScalar();
        Assert.Contains("--output \"$RUNNER_TEMP/$COVERAGE_COLLECTION_DIRECTORY_NAME\"", collectCommand);
        Assert.Contains("--evidence-attempt \"$COVERAGE_RUN_ATTEMPT\"", collectCommand);
        Assert.Contains("--observation-coverage-directory \"$RUNNER_TEMP/observation-coverage\"", collectCommand);
        Assert.Equal("${{ needs.coverage-evidence-plan.outputs.include_keycloak_native_coverage }}",
            collect["env"].AsMapping()["COVERAGE_INCLUDE_KEYCLOAK"].AsScalar());
        Assert.Contains("if [[ \"$COVERAGE_INCLUDE_KEYCLOAK\" == \"true\" ]]; then\n  args+=(--include-keycloak-native true)",
            collectCommand);
    }

    [Fact]
    public void LinuxNativeCaptureReusesUnfilteredSolutionCollection()
    {
        var repository = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
        var collection = _buildWorkflow["jobs"].AsMapping()["coverage-collection"].AsMapping();
        Assert.StartsWith("ubuntu-", collection["runs-on"].AsScalar(), StringComparison.Ordinal);
        var steps = collection["steps"].AsSequence();
        var collect = FindStep(steps, "Collect solution coverage");
        var capture = FindStep(steps, "Attest Linux native coverage from the solution collection");
        var upload = FindStep(steps, "Upload attested Linux native coverage");
        var failureUpload = FindStep(steps, "Upload failed Linux native capture result");
        Assert.True(IndexOf(steps, collect) < IndexOf(steps, capture));
        Assert.True(IndexOf(steps, capture) < IndexOf(steps, upload));
        Assert.True(IndexOf(steps, capture) < IndexOf(steps, failureUpload));
        Assert.Equal("capture-linux-coverage", capture["id"].AsScalar());
        const string selected = "${{ success() && needs.coverage-evidence-plan.outputs.requires_native_coverage == 'true' }}";
        Assert.Equal(selected, capture["if"].AsScalar());
        Assert.Equal(selected, upload["if"].AsScalar());

        var command = capture["run"].AsScalar();
        var captureEnvironment = capture["env"].AsMapping();
        Assert.Equal("${{ runner.temp }}/coverage-native-linux-${{ github.run_id }}-${{ needs.coverage-evidence-plan.outputs.evidence_attempt }}",
            captureEnvironment["COVERAGE_DOGFOOD_OUTPUT"].AsScalar());
        Assert.Equal("${{ needs.coverage-evidence-plan.outputs.selected_diff_base }}",
            captureEnvironment["COVERAGE_DIFF_BASE"].AsScalar());
        Assert.Equal("${{ needs.coverage-evidence-plan.outputs.include_keycloak_native_coverage }}",
            captureEnvironment["COVERAGE_INCLUDE_KEYCLOAK"].AsScalar());
        Assert.Equal("${{ needs.coverage-evidence-plan.outputs.use_v3_fanin }}",
            captureEnvironment["COVERAGE_USE_V3_FANIN"].AsScalar());
        Assert.Equal("${{ fromJSON(needs.coverage-evidence-plan.outputs.native_coverage_inventory).v3DiffPolicyId }}",
            captureEnvironment["COVERAGE_V3_DIFF_POLICY_ID"].AsScalar());
        Assert.Equal("pwsh", capture["shell"].AsScalar());
        const string publishPath = "Add-Content -LiteralPath $env:GITHUB_OUTPUT -Value \"capture-path=$env:COVERAGE_DOGFOOD_OUTPUT\"";
        Assert.Contains(publishPath, command);
        Assert.Contains(NativeCoverageRouteImport, command);
        Assert.True(command.IndexOf(publishPath, StringComparison.Ordinal) < command.IndexOf(NativeCoverageRouteImport, StringComparison.Ordinal));
        Assert.Contains("Join-Path $env:RUNNER_TEMP $env:COVERAGE_COLLECTION_DIRECTORY_NAME 'coverage'", command);
        Assert.Contains("$nativeCommand = New-NativeCoverageCommand -Repository $env:GITHUB_WORKSPACE -Platform 'Linux' -CollectionArguments @('--solution-collection-root', $collection)", command);
        Assert.Contains("$command = $nativeCommand.Command", command);
        Assert.Contains("dotnet @command", command);
        Assert.Contains("exit $LASTEXITCODE", command);
        Assert.Equal("coverage-native-linux-${{ needs.coverage-evidence-plan.outputs.evidence_attempt }}", upload["with"].AsMapping()["name"].AsScalar());
        const string capturePath = "${{ steps.capture-linux-coverage.outputs.capture-path }}";
        Assert.Equal(capturePath, upload["with"].AsMapping()["path"].AsScalar());
        Assert.Equal("${{ !cancelled() && steps.capture-linux-coverage.outcome == 'failure' && steps.capture-linux-coverage.outputs.capture-path != '' }}",
            failureUpload["if"].AsScalar());
        var failureArtifact = failureUpload["with"].AsMapping();
        Assert.Equal("coverage-capture-failure-linux-${{ github.run_attempt }}", failureArtifact["name"].AsScalar());
        Assert.Equal(capturePath + "/native-result.json", failureArtifact["path"].AsScalar());
        Assert.Equal("ignore", failureArtifact["if-no-files-found"].AsScalar());

        // The Linux policy declares an unfiltered run, so the collector must never gain a test filter.
        var producer = File.ReadAllText(TestPathUtils.PathUnder(repository,
            "tools", "ForgeTrust.AppSurface.Evidence.Validation", "SolutionCoverageProducer.cs"));
        Assert.Contains("\"coverage\", \"run\", \"--solution\"", producer, StringComparison.Ordinal);
        Assert.DoesNotContain("--filter", producer, StringComparison.Ordinal);
        Assert.DoesNotContain("--test-argument", producer, StringComparison.Ordinal);
        var solution = File.ReadAllText(TestPathUtils.PathUnder(repository, "ForgeTrust.AppSurface.slnx"));
        Assert.All(File.ReadAllLines(TestPathUtils.PathUnder(repository, ".github", "workflows", "native-coverage-test-projects.txt")),
            project => Assert.Contains($"Path=\"{project}\"", solution, StringComparison.Ordinal));
    }

    [Fact]
    public void CoverageJobsShareThePlanningAttemptSoFailedJobsCanBeRerun()
    {
        // "Re-run failed jobs" advances github.run_attempt but keeps successful jobs and their outputs. Every identity
        // for the shared coverage lanes comes from the planning job. Observation replay uses the actual attempt.
        const string planned = "${{ needs.coverage-evidence-plan.outputs.evidence_attempt }}";
        const string plannedCandidateVersion = "${{ needs.coverage-evidence-plan.outputs.candidate_version }}";
        Assert.DoesNotContain(new YamlScalarNode("COVERAGE_CLI_CANDIDATE_VERSION"), _buildWorkflow["env"].AsMapping().Children.Keys);
        var jobs = _buildWorkflow["jobs"].AsMapping();
        var planOutputs = jobs["coverage-evidence-plan"].AsMapping()["outputs"].AsMapping();
        Assert.Equal("${{ github.run_attempt }}", planOutputs["evidence_attempt"].AsScalar());
        Assert.Equal("0.1.0-ci.${{ github.run_id }}.${{ github.run_attempt }}", planOutputs["candidate_version"].AsScalar());
        foreach (var name in new[] { "coverage-cli-candidate", "coverage-security-platform", "coverage-collection", "build" })
        {
            var job = jobs[name].AsMapping();
            Assert.Contains("coverage-evidence-plan", job["needs"].AsSequence().Select(node => node.AsScalar()));
            var environment = job["env"].AsMapping();
            Assert.Equal(plannedCandidateVersion, environment["COVERAGE_CLI_CANDIDATE_VERSION"].AsScalar());
            if (name != "coverage-cli-candidate") Assert.Equal(planned, environment["COVERAGE_RUN_ATTEMPT"].AsScalar());

            foreach (var step in job["steps"].AsSequence().Select(node => node.AsMapping())
                .Where(step => step.Children.ContainsKey("uses")))
            {
                var action = step["uses"].AsScalar();
                if (action.StartsWith("actions/download-artifact@", StringComparison.Ordinal))
                {
                    if (name == "coverage-collection" && step["name"].AsScalar() == "Download same-attempt Observation native coverage")
                        continue; // The Observation workflow contract above checks this exact download.

                    var inputs = step["with"].AsMapping();
                    var selector = inputs.Children.TryGetValue("name", out var exact) ? exact : inputs["pattern"];
                    Assert.EndsWith("-" + planned, selector.AsScalar(), StringComparison.Ordinal);
                    Assert.DoesNotContain(new YamlScalarNode("run-id"), inputs.Children.Keys);
                }
                else if (action.StartsWith("actions/upload-artifact@", StringComparison.Ordinal))
                {
                    // A rerun job publishes the same name again unless the name carries its own attempt.
                    var inputs = step["with"].AsMapping();
                    if (!inputs["name"].AsScalar().EndsWith("-${{ github.run_attempt }}", StringComparison.Ordinal))
                        Assert.Equal("true", inputs["overwrite"].AsScalar());
                }
            }
        }

        var candidateUpload = FindStep(jobs["coverage-cli-candidate"].AsMapping()["steps"].AsSequence(), "Upload same-run candidate CLI package");
        var collectionSteps = jobs["coverage-collection"].AsMapping()["steps"].AsSequence();
        Assert.Equal(FindStep(collectionSteps, "Preserve same-attempt coverage collection")["with"].AsMapping()["retention-days"].AsScalar(),
            candidateUpload["with"].AsMapping()["retention-days"].AsScalar());
        Assert.Contains("--evidence-attempt \"$COVERAGE_RUN_ATTEMPT\"", FindStep(collectionSteps, "Collect solution coverage")["run"].AsScalar());
        var buildSteps = jobs["build"].AsMapping()["steps"].AsSequence();
        Assert.Contains("--evidence-attempt \"$COVERAGE_RUN_ATTEMPT\"", FindStep(buildSteps, "Run solution coverage and gate")["run"].AsScalar());
        var repository = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
        var qualification = File.ReadAllText(TestPathUtils.PathUnder(repository,
            ".github", "scripts", "verify-coverage-v3-fanin.sh"));
        Assert.DoesNotContain("GITHUB_RUN_ATTEMPT", qualification, StringComparison.Ordinal);
        Assert.Equal(2, qualification.Split("--arg attempt \"$COVERAGE_RUN_ATTEMPT\"", StringSplitOptions.None).Length - 1);
    }

    [Fact]
    public void CollectionJobOutlastsItsCommandDeadlineSoDiagnosticsCanUpload()
    {
        var collection = _buildWorkflow["jobs"].AsMapping()["coverage-collection"].AsMapping();
        var jobLimit = TimeSpan.FromMinutes(int.Parse(collection["timeout-minutes"].AsScalar(), CultureInfo.InvariantCulture));

        Assert.Equal(TimeSpan.FromMinutes(105), jobLimit);
        Assert.Equal(TimeSpan.FromMinutes(90), SolutionCoverageProducer.CollectionCommandTimeout);
        Assert.True(jobLimit - SolutionCoverageProducer.CollectionCommandTimeout >= TimeSpan.FromMinutes(15));
    }

    [Theory]
    [InlineData("build.yml", "coverage-collection")]
    [InlineData("build.yml", "build")]
    [InlineData("package-gate.yml", "package-gate")]
    [InlineData("package-artifacts.yml", "package-artifacts")]
    [InlineData("nuget-prerelease-publish.yml", "pack-and-verify")]
    [InlineData("nuget-stable-publish.yml", "pack-and-verify")]
    public void BrowserProofJobsUseTheSupportedPlaywrightUbuntuImage(string workflow, string job)
    {
        var repository = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
        var jobs = LoadWorkflow(repository, workflow)["jobs"].AsMapping();

        Assert.Equal("ubuntu-24.04", jobs[job].AsMapping()["runs-on"].AsScalar());
    }

    [Fact]
    public void DocsExportOverlapsBuildButDeploymentWaitsForAllPreviouslyRequiredAcceptance()
    {
        var jobs = _buildWorkflow["jobs"].AsMapping();
        Assert.DoesNotContain(new YamlScalarNode("needs"), jobs["export-appsurface-docs"].AsMapping().Children.Keys);
        var deploy = jobs["deploy-appsurface-docs"].AsMapping();
        Assert.Equal(["export-appsurface-docs", "build", "coverage-manifest-gate"],
            deploy["needs"].AsSequence().Select(node => node.AsScalar()));
        Assert.Equal("${{ github.ref == 'refs/heads/main' && (github.event_name == 'push' || github.event_name == 'workflow_dispatch') }}", deploy["if"].AsScalar());
    }

    /// <summary>
    /// The pnpm and Node.js setup steps are repeated across the repository's ordinary workflows. Pins the pnpm version to
    /// <c>Web/package.json</c>'s <c>packageManager</c> and every Node.js major to one value, so a toolchain bump that misses
    /// a copy fails here instead of running that workflow's web build on a different toolchain. The evidence-profile
    /// study workflows take their versions as inputs on purpose and are excluded.
    /// </summary>
    [Fact]
    public void WorkflowWebToolchainPinsMatchThePackageManagerDeclaration()
    {
        var repository = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
        using var package = JsonDocument.Parse(File.ReadAllText(TestPathUtils.PathUnder(repository, "Web", "package.json")));
        var packageManager = package.RootElement.GetProperty("packageManager").GetString()!;
        Assert.StartsWith("pnpm@", packageManager, StringComparison.Ordinal);
        var pnpmVersion = packageManager["pnpm@".Length..];
        var pnpmPins = new List<string>();
        var nodePins = new List<string>();
        foreach (var file in Directory.EnumerateFiles(TestPathUtils.PathUnder(repository, ".github", "workflows"), "*.yml")
            .Where(file => !Path.GetFileName(file).StartsWith("evidence-profile-study", StringComparison.Ordinal)))
        {
            var workflow = LoadWorkflow(repository, Path.GetFileName(file));
            foreach (var (_, job) in workflow["jobs"].AsMapping().Children)
            {
                if (!job.AsMapping().Children.TryGetValue(new YamlScalarNode("steps"), out var steps)) continue;
                foreach (var step in steps.AsSequence().Select(node => node.AsMapping())
                    .Where(step => step.Children.ContainsKey(new YamlScalarNode("uses"))))
                {
                    var uses = step["uses"];
                    var with = step.Children.TryGetValue(new YamlScalarNode("with"), out var inputs) ? inputs.AsMapping() : new YamlMappingNode();
                    var name = step.Children.TryGetValue(new YamlScalarNode("name"), out var named) ? named.AsScalar() : uses.AsScalar();
                    var location = $"{Path.GetFileName(file)} step '{name}'";
                    if (uses.AsScalar().StartsWith("pnpm/action-setup@", StringComparison.Ordinal))
                        pnpmPins.Add(location + " pnpm " + with["version"].AsScalar());
                    else if (uses.AsScalar().StartsWith("actions/setup-node@", StringComparison.Ordinal))
                        nodePins.Add(location + " node " + with["node-version"].AsScalar());
                }
            }
        }

        Assert.NotEmpty(pnpmPins);
        Assert.All(pnpmPins, pin => Assert.EndsWith(" pnpm " + pnpmVersion, pin, StringComparison.Ordinal));
        Assert.NotEmpty(nodePins);
        Assert.Single(nodePins.Select(pin => pin[(pin.LastIndexOf(" node ", StringComparison.Ordinal) + 6)..]).Distinct(StringComparer.Ordinal));
    }

    [Fact]
    public void PackageGatePlansBeforeNodeAndUsesOnlyScopedPackageProducer()
    {
        var job = _packageWorkflow["jobs"].AsMapping()["package-gate"].AsMapping();
        var steps = job["steps"].AsSequence();
        var plan = FindStep(steps, "Collect and plan package checks");
        var planCommand = plan["run"].AsScalar();
        Assert.Contains(" collect --repository ", planCommand);
        Assert.Contains("plan --scope packages", planCommand);
        Assert.Contains("requiresPackageChecks", planCommand);

        var pnpm = FindStep(steps, "Setup pnpm");
        var node = FindStep(steps, "Setup Node.js");
        var assets = FindStep(steps, "Verify web assets");
        foreach (var step in new[] { pnpm, node, assets })
            Assert.Contains("steps.plan.outputs.requires_package_checks == 'true'", step["if"].AsScalar());
        Assert.True(IndexOf(steps, plan) < IndexOf(steps, pnpm));
        Assert.True(IndexOf(steps, plan) < IndexOf(steps, node));

        var evidence = FindStep(steps, "Run and verify scoped package evidence");
        Assert.Contains("run --scope packages", evidence["run"].AsScalar());
        Assert.Contains("verify --scope packages", evidence["run"].AsScalar());
        var allCommands = string.Join("\n", steps.Select(step => step.AsMapping().Children.TryGetValue(new YamlScalarNode("run"), out var run) ? run.AsScalar() : ""));
        Assert.DoesNotContain("dotnet restore ForgeTrust.AppSurface.slnx", allCommands, StringComparison.Ordinal);
        Assert.DoesNotContain("dotnet build ForgeTrust.AppSurface.slnx", allCommands, StringComparison.Ordinal);
        Assert.DoesNotContain("ForgeTrust.AppSurface.PackageIndex.csproj", allCommands, StringComparison.Ordinal);
        Assert.DoesNotContain("verify-packages", allCommands, StringComparison.Ordinal);
        Assert.DoesNotContain("python", planCommand, StringComparison.OrdinalIgnoreCase);

        var diagnostics = FindStep(steps, "Upload package validation diagnostics");
        var diagnosticPaths = diagnostics["with"].AsMapping()["path"].AsScalar();
        Assert.DoesNotContain("${{ runner.temp }}/package-evidence-*/package-checks/**", diagnosticPaths);
        Assert.DoesNotContain("${{ runner.temp }}/package-evidence-*/package-checks/artifacts/**", diagnosticPaths);
        Assert.DoesNotContain("nuget-packages", diagnosticPaths);
    }

    private static void AssertRunnerTimeouts(YamlMappingNode job, params (string Runner, string Timeout)[] expected)
    {
        Assert.Equal("${{ matrix.os }}", job["runs-on"].AsScalar());
        Assert.Equal("${{ matrix.timeout }}", job["timeout-minutes"].AsScalar());
        var matrix = job["strategy"].AsMapping()["matrix"].AsMapping();
        Assert.Single(matrix.Children);
        var runners = matrix["include"].AsSequence().Select(row => row.AsMapping());
        Assert.Equal(expected, runners.Select(row => (row["os"].AsScalar(), row["timeout"].AsScalar())));
    }

    private static YamlMappingNode LoadWorkflow(string repository, string name)
    {
        using var reader = File.OpenText(Path.Join(repository, ".github", "workflows", name));
        var yaml = new YamlStream();
        yaml.Load(reader);
        return (YamlMappingNode)yaml.Documents.Single().RootNode;
    }

    private static (string Scope, string Selector)[] ReadSelectorInventory(string repository)
    {
        var path = Path.Join(repository, ".github", "workflows", "native-coverage-test-selectors.txt");
        return File.ReadAllLines(path).Select(line =>
        {
            var entry = line.Split('\t', 2);
            Assert.Equal(2, entry.Length);
            Assert.Contains(entry[0], new[] { "native", "shared-cli", "lifecycle-cli" });
            Assert.StartsWith("FullyQualifiedName~", entry[1], StringComparison.Ordinal);
            return (entry[0], entry[1]);
        }).ToArray();
    }

    private YamlMappingNode NativeJob => _workflow["jobs"].AsMapping()["native-evidence"].AsMapping();

    private static YamlMappingNode FindStep(YamlSequenceNode steps, string name) =>
        steps.Select(step => step.AsMapping()).Single(step =>
            step.Children.TryGetValue(new YamlScalarNode("name"), out var stepName) && stepName.AsScalar() == name);

    private static int IndexOf(YamlSequenceNode steps, YamlMappingNode target) =>
        steps.Children.ToList().FindIndex(step => ReferenceEquals(step, target));

    private static string FindDotnetInvocation(string run, string option, string? value = null)
    {
        var argument = value is null ? Regex.Escape(option) : $@"{Regex.Escape(option)}\s+{Regex.Escape(value)}";
        return run.Split('\n').Single(line =>
            Regex.IsMatch(line, $@"^\s*dotnet(?=\s).*\s{argument}(?:\s|$)"));
    }

    private static void AssertCommandOption(string command, string option, string value) =>
        Assert.Matches($@"(?:^|\s){Regex.Escape(option)}\s+{Regex.Escape(value)}(?=\s|$)", command);
}

internal static class WorkflowYamlNodeExtensions
{
    public static YamlMappingNode AsMapping(this YamlNode node) => (YamlMappingNode)node;
    public static YamlSequenceNode AsSequence(this YamlNode node) => (YamlSequenceNode)node;
    public static string AsScalar(this YamlNode node) => ((YamlScalarNode)node).Value!;
}
