using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using ForgeTrust.AppSurface.Coverage.NativeInventory;
using ForgeTrust.AppSurface.Evidence.Validation;
using ForgeTrust.AppSurface.Testing;
using YamlDotNet.RepresentationModel;

namespace ForgeTrust.AppSurface.Aspire.Tests;

public sealed partial class RepositoryEvidenceWorkflowContractTests
{
    private const string TestProofAction = "./.github/actions/retain-test-proof";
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
        "FullyQualifiedName~ForgeTrust.AppSurface.Aspire.Tests.RepositoryTestProducerTests",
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

    private static readonly string RepositoryRoot = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);

    // Each xUnit case owns its mutable YAML nodes. Parse only the workflows the case reads.
    private YamlMappingNode? _nativeWorkflow;
    private YamlMappingNode? _buildWorkflow;
    private YamlMappingNode? _packageWorkflow;

    private YamlMappingNode NativeWorkflow => _nativeWorkflow ??= LoadWorkflow(RepositoryRoot, "native-evidence-validation.yml");
    private YamlMappingNode BuildWorkflow => _buildWorkflow ??= LoadWorkflow(RepositoryRoot, "build.yml");
    private YamlMappingNode PackageWorkflow => _packageWorkflow ??= LoadWorkflow(RepositoryRoot, "package-gate.yml");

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
        var repository = RepositoryRoot;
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
        var repository = RepositoryRoot;
        var appHost = XDocument.Load(TestPathUtils.PathUnder(repository, "examples", example, project));
        var version = (string)appHost.Descendants("Sdk").Single(sdk => (string?)sdk.Attribute("Name") == "Aspire.AppHost.Sdk").Attribute("Version")!;
        var installer = TestPathUtils.PathUnder(repository, ".github", "scripts", "setup-pinned-aspire-bundle.sh");
        Assert.Contains($"exec dnx --yes aspire.cli@{version} -- setup --install-path \"$HOME/.aspire\" --non-interactive",
            File.ReadAllLines(installer));
    }

    [Fact]
    public void EveryDotnetWorkerInstallsThePinnedSdkOutsideThePreinstalledToolchain()
    {
        var repository = RepositoryRoot;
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
        var repository = RepositoryRoot;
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
        var repository = RepositoryRoot;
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
        var jobs = BuildWorkflow["jobs"].AsMapping();
        var expectedJobNames = new[]
        {
            "build",
            "coverage-cli-candidate",
            "coverage-collection",
            "coverage-evidence-plan",
            "coverage-security-platform",
            "packed-durable-consumers",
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
                "coverage-evidence-plan" => " -FailureMessage \"Coverage planning SDK selection failed\"",
                _ => "",
            };
            Assert.Equal(ExactSdkSelectorInvocation + diagnostic, step["run"].AsScalar());
        }

        var repository = RepositoryRoot;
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
        var job = BuildWorkflow["jobs"].AsMapping()["coverage-security-platform"].AsMapping();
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
        var coverage = BuildWorkflow["jobs"].AsMapping()["coverage-security-platform"].AsMapping()["steps"].AsSequence();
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
        var coverage = BuildWorkflow["jobs"].AsMapping()["coverage-security-platform"].AsMapping()["steps"].AsSequence();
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
        Assert.Equal("actions/upload-artifact@cf430e030ddbb5b0abf93d22962f4752f3646cd9", coverageUpload["uses"].AsScalar());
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
        var repository = RepositoryRoot;
        var job = BuildWorkflow["jobs"].AsMapping()["coverage-security-platform"].AsMapping();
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
        var repository = RepositoryRoot;
        var inventory = ReadSelectorInventory(repository);
        var sharedSelectors = inventory.Where(entry => entry.Scope == "shared-cli")
            .Select(entry => entry.Selector).ToArray();
        Assert.Equal(ExpectedSharedCliSelectors, sharedSelectors);
        var exclusiveSelectors = inventory.Where(entry => entry.Scope == "lifecycle-cli")
            .Select(entry => entry.Selector).ToArray();
        var composedSelectors = inventory.Where(entry => entry.Scope is "lifecycle-cli" or "shared-cli")
            .Select(entry => entry.Selector).ToArray();

        Assert.Equal(ExpectedNativeCliOnlySelectors, exclusiveSelectors);
        Assert.Equal(ExpectedNativeCliOnlySelectors.Concat(ExpectedSharedCliSelectors), composedSelectors);
        var suites = RepositoryTestProducer.Suites(RepositoryTestProducer.AllId);
        Assert.Equal(string.Join('|', composedSelectors), Assert.Single(suites, s => s.Project.StartsWith("Cli/", StringComparison.Ordinal)).Filter);
        var aspire = inventory.Where(entry => entry.Scope == "lifecycle-aspire").Select(entry => entry.Selector);
        Assert.Equal(string.Join('|', aspire), Assert.Single(suites, s => s.Project.StartsWith("Aspire/", StringComparison.Ordinal)).Filter);
    }

    [Fact]
    public void NativeLanesRetainBothSuitesWithTheirBoundedExecutionAllowances()
    {
        AssertRunnerTimeouts(NativeJob, ("ubuntu-latest", "25"), ("windows-latest", "45"), ("macos-latest", "45"));
        Assert.Equal("${{ matrix.os == 'ubuntu-latest' && inputs.solution_coverage && 'solution' || matrix.os != 'ubuntu-latest' && inputs.native_coverage && 'remaining' || 'all' }}",
            NativeJob["env"].AsMapping()["NATIVE_LIFECYCLE"].AsScalar());
        var steps = NativeJob["steps"].AsSequence();
        var lifecycleSteps = new[] { "Plan changed-path evidence", "Run selected evidence producers", "Verify retained evidence manifest" };
        foreach (var command in lifecycleSteps.Select(name => FindStep(steps, name)["run"].AsScalar()))
        {
            Assert.Contains("--lifecycle", command);
            Assert.Contains("$env:NATIVE_LIFECYCLE", command);
        }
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
    }

    [Fact]
    public void NativeLaneSummaryReportsTheTestedHeadAndPullRequestComparison()
    {
        var steps = NativeJob["steps"].AsSequence();
        var collect = FindStep(steps, "Collect event-bound changed paths");
        Assert.Equal("diff", collect["id"].AsScalar());
        var command = collect["run"].AsScalar();
        Assert.Contains("source-state.json", command);
        Assert.Contains("source_commit=$($sourceState.headCommit)", command);
        Assert.Contains("if ($env:GITHUB_EVENT_NAME -eq 'pull_request')", command);
        Assert.Contains("pr_target=$($sourceState.comparisonCommit)", command);
        Assert.Contains("merge_base=$($sourceState.baseCommit)", command);

        var summary = FindStep(steps, "Write lane summary");
        var environment = summary["env"].AsMapping();
        Assert.Equal("${{ steps.diff.outputs.pr_target }}", environment["PR_TARGET"].AsScalar());
        Assert.Equal("${{ steps.diff.outputs.merge_base }}", environment["MERGE_BASE"].AsScalar());
        var script = summary["run"].AsScalar();
        Assert.Contains("Source commit: ${{ steps.diff.outputs.source_commit || 'unavailable' }}", script);
        Assert.Contains("if ($env:PR_TARGET)", script);
        Assert.Contains("PR target: $env:PR_TARGET", script);
        Assert.Contains("Merge base: $env:MERGE_BASE", script);
    }

    [Fact]
    public void LockedValidatorBuildIsSharedAcrossWorkflowSites()
    {
        var buildJobs = BuildWorkflow["jobs"].AsMapping();
        var coverageCollectionSteps = buildJobs["coverage-collection"].AsMapping()["steps"].AsSequence();
        var coverageBuild = FindStep(coverageCollectionSteps, "Build validation tool");
        var buildSites = new[]
        {
            FindStep(buildJobs["coverage-evidence-plan"].AsMapping()["steps"].AsSequence(), "Build validation tool"),
            coverageBuild,
            FindStep(buildJobs["config-package-contract"].AsMapping()["steps"].AsSequence(), "Build validation tool"),
            FindStep(buildJobs["keycloak-theme-evidence"].AsMapping()["steps"].AsSequence(), "Build validation tool"),
            FindStep(buildJobs["build"].AsMapping()["steps"].AsSequence(), "Build validation tool"),
            FindStep(NativeJob["steps"].AsSequence(), "Restore and build native validation"),
            FindStep(PackageWorkflow["jobs"].AsMapping()["package-gate"].AsMapping()["steps"].AsSequence(), "Build repository validation tool"),
        };

        Assert.All(buildSites, step =>
        {
            Assert.Equal("pwsh", step["shell"].AsScalar());
            Assert.Equal(BuildLockedValidatorInvocation, step["run"].AsScalar());
        });
        Assert.DoesNotContain(new YamlScalarNode("if"), coverageBuild.Children.Keys);

        var repository = RepositoryRoot;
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

        Assert.DoesNotContain("dotnet test", source, StringComparison.OrdinalIgnoreCase);
        var testCommand = RepositoryTestProducer.Suites(RepositoryTestProducer.AllId)[0].Filter;
        Assert.Contains("RepositoryGitChangesTests", testCommand);
        Assert.Contains("RepositoryEvidenceWorkflowContractTests", testCommand);
        Assert.Contains("LocalEvidenceWorkflowTests", testCommand);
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
        var triggers = NativeWorkflow["on"].AsMapping();
        Assert.Equal(["workflow_call", "workflow_dispatch"], triggers.Children.Keys.Select(key => key.AsScalar()));
        var jobs = BuildWorkflow["jobs"].AsMapping();
        var caller = jobs["native-acceptance"].AsMapping();
        Assert.Equal("./.github/workflows/native-evidence-validation.yml", caller["uses"].AsScalar());
        Assert.Equal("coverage-evidence-plan", caller["needs"].AsScalar());
        foreach (var field in new[] { "solution_coverage", "native_coverage" })
            Assert.Equal("${{ needs.coverage-evidence-plan.outputs.requires_" + field + " == 'true' }}", caller["with"].AsMapping()[field].AsScalar());
        var gate = jobs["evidence-manifest-gate"].AsMapping();
        Assert.Equal("Evidence manifest gate", gate["name"].AsScalar());
        Assert.Equal(["native-acceptance", "coverage-manifest-gate"], gate["needs"].AsSequence().Select(job => job.AsScalar()));
        Assert.Equal("${{ always() }}", gate["if"].AsScalar());
        var check = FindStep(gate["steps"].AsSequence(), "Require both parts of the lifecycle selection");
        Assert.Equal("${{ needs.native-acceptance.result }}", check["env"].AsMapping()["NATIVE_RESULT"].AsScalar());
        Assert.Equal("${{ needs.coverage-manifest-gate.result }}", check["env"].AsMapping()["COVERAGE_RESULT"].AsScalar());

        var workflowPath = TestPathUtils.PathUnder(
            RepositoryRoot, ".github", "workflows", "native-evidence-validation.yml");
        var workflow = File.ReadAllText(workflowPath);
        Assert.DoesNotContain("continue-on-error", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("paths-ignore", workflow, StringComparison.Ordinal);
    }

    [Fact]
    public void NativeWorkflowUsesTheSharedExactSdkSelectorBeforeLockedBuild()
    {
        Assert.Equal("10.0.405", NativeWorkflow["env"].AsMapping()["COVERAGE_SDK_VERSION"].AsScalar());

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
        var jobs = BuildWorkflow["jobs"].AsMapping();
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
        Assert.Equal("${{ github.event.before }}", preflightPlan["env"].AsMapping()["GITHUB_PUSH_BEFORE"].AsScalar());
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
        Assert.Contains("$v3DiffBase = [string]$source.baseCommit", preflightRun);
        Assert.Contains("$v3DiffBase -cne $env:GITHUB_PUSH_BEFORE", preflightRun);
        Assert.Contains("$source.headCommit -cne $env:GITHUB_SHA", preflightRun);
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
        var jobs = BuildWorkflow["jobs"].AsMapping();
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
        var steps = BuildWorkflow["jobs"].AsMapping()["coverage-security-platform"].AsMapping()["steps"].AsSequence();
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
        Assert.Equal("false", collector["env"].AsMapping()["TailwindEnabled"].AsScalar());
        Assert.Contains("'--no-restore', '--build', '--parallelism', '2', '--test-host-parallelism', '2'", command);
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
        var securitySteps = BuildWorkflow["jobs"].AsMapping()["coverage-security-platform"].AsMapping()["steps"].AsSequence();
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
        Assert.Equal("actions/upload-artifact@cf430e030ddbb5b0abf93d22962f4752f3646cd9", diagnosticsUpload["uses"].AsScalar());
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
        var jobs = BuildWorkflow["jobs"].AsMapping();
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
        var repository = RepositoryRoot;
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
        var collectionSteps = BuildWorkflow["jobs"].AsMapping()["coverage-collection"].AsMapping()["steps"].AsSequence();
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
        var jobs = BuildWorkflow["jobs"].AsMapping();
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
        var jobs = BuildWorkflow["jobs"].AsMapping();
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
    public void PathPolicyBuildsTheExactPullRequestHeadBeforeCoverage()
    {
        var jobs = BuildWorkflow["jobs"].AsMapping();
        foreach (var removedJob in new[] { "path-policy-route", "path-policy-head", "path-policy-base" })
            Assert.DoesNotContain(new YamlScalarNode(removedJob), jobs.Children.Keys);

        var collection = jobs["coverage-collection"].AsMapping();
        Assert.DoesNotContain(new YamlScalarNode("strategy"), collection.Children.Keys);
        Assert.DoesNotContain(new YamlScalarNode("continue-on-error"), collection.Children.Keys);
        var outputs = collection["outputs"].AsMapping();
        Assert.Equal("${{ steps.path-policy-check.outcome }}", outputs["path_policy_outcome"].AsScalar());
        Assert.Equal("${{ steps.path-policy-check.outputs.commit }}", outputs["path_policy_commit"].AsScalar());

        var steps = collection["steps"].AsSequence();
        var checkout = FindStep(steps, "Checkout code");
        Assert.Equal("actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1", checkout["uses"].AsScalar());
        var checkoutOptions = checkout["with"].AsMapping();
        Assert.Equal(EventHeadExpression, checkoutOptions["ref"].AsScalar());
        Assert.Equal("0", checkoutOptions["fetch-depth"].AsScalar());
        Assert.Equal("false", checkoutOptions["persist-credentials"].AsScalar());

        var baseline = FindStep(steps, "Fetch the historical Config fixture baseline");
        Assert.Equal("bash", baseline["shell"].AsScalar());
        Assert.Equal("${{ github.event_name == 'pull_request' }}", baseline["if"].AsScalar());
        Assert.Contains("baseline=$(<tests/config-key-compatibility/baseline-commit.txt)", baseline["run"].AsScalar());
        Assert.Contains("git fetch --no-tags origin \"$baseline\"", baseline["run"].AsScalar());
        Assert.DoesNotContain(new YamlScalarNode("continue-on-error"), baseline.Children.Keys);
        var setup = FindStep(steps, "Setup .NET SDK");
        Assert.Equal("actions/setup-dotnet@0f4a354dd5547a28c70b7853dbd95d5b67886e73", setup["uses"].AsScalar());
        Assert.Equal("${{ env.COVERAGE_SDK_VERSION }}", setup["with"].AsMapping()["dotnet-version"].AsScalar());
        var sdk = FindStep(steps, "Select exact coverage SDK");
        var restore = FindStep(steps, "Restore .NET packages (locked, cache-aware)");
        var bundle = FindStep(steps, "Prepare pinned Aspire CLI bundle");
        var validator = FindStep(steps, "Build validation tool");
        var check = FindStep(steps, "Check pull request path policy");
        var collect = FindStep(steps, "Collect solution coverage");
        foreach (var required in new[] { checkout, setup, sdk, restore, bundle, validator })
        {
            Assert.DoesNotContain(new YamlScalarNode("if"), required.Children.Keys);
            Assert.DoesNotContain(new YamlScalarNode("continue-on-error"), required.Children.Keys);
        }
        Assert.Contains("dotnet restore ForgeTrust.AppSurface.slnx --locked-mode", restore["run"].AsScalar());
        Assert.Equal(AspireBundleInstallerCommand, bundle["run"].AsScalar());
        Assert.True(IndexOf(steps, checkout) < IndexOf(steps, baseline));
        Assert.True(IndexOf(steps, setup) < IndexOf(steps, sdk));
        Assert.True(IndexOf(steps, sdk) < IndexOf(steps, restore));
        Assert.True(IndexOf(steps, restore) < IndexOf(steps, bundle));
        Assert.True(IndexOf(steps, baseline) < IndexOf(steps, check));
        Assert.True(IndexOf(steps, bundle) < IndexOf(steps, validator));
        Assert.True(IndexOf(steps, validator) < IndexOf(steps, check));
        Assert.True(IndexOf(steps, check) < IndexOf(steps, collect));
        Assert.Equal("path-policy-check", check["id"].AsScalar());
        Assert.Equal("${{ github.event_name == 'pull_request' }}", check["if"].AsScalar());
        Assert.Equal("bash", check["shell"].AsScalar());
        Assert.DoesNotContain(new YamlScalarNode("continue-on-error"), check.Children.Keys);
        var script = check["run"].AsScalar();
        Assert.Contains("set -euo pipefail", script);
        const string invocation = "dotnet \"$VALIDATOR_DLL\" path-policy --repository \"$GITHUB_WORKSPACE\" --event-file \"$GITHUB_EVENT_PATH\" --event-name pull_request --build-solution";
        Assert.Contains(invocation, script);
        Assert.Equal(1, script.Split(invocation, StringSplitOptions.None).Length - 1);
        Assert.Contains("wall duration", script);
        Assert.Contains("commit=$(git rev-parse HEAD)", script);
        Assert.Contains("echo \"commit=$commit\" >> \"$GITHUB_OUTPUT\"", script);
        Assert.True(script.IndexOf(invocation, StringComparison.Ordinal) < script.IndexOf("commit=$(git rev-parse HEAD)", StringComparison.Ordinal));

        Assert.Equal("${{ steps.path-policy-check.outputs.commit }}", collect["env"].AsMapping()["BUILT_RELEASE_COMMIT"].AsScalar());
        var collectScript = collect["run"].AsScalar();
        Assert.Contains("if [[ \"$GITHUB_EVENT_NAME\" == \"pull_request\" ]]; then", collectScript);
        Assert.Contains(": \"${BUILT_RELEASE_COMMIT:?Pull request coverage requires the successful path-policy Release build.}\"", collectScript);
        Assert.Contains("args+=(--built-release-commit \"$BUILT_RELEASE_COMMIT\")", collectScript);
    }

    [Fact]
    public void PathPolicyVerdictRequiresASuccessfulCheckForThePullRequestHead()
    {
        var jobs = BuildWorkflow["jobs"].AsMapping();
        var job = jobs["path-policy"].AsMapping();
        Assert.Equal("Pull request filesystem path policy", job["name"].AsScalar());
        Assert.Equal("${{ always() && github.event_name == 'pull_request' }}", job["if"].AsScalar());
        Assert.Equal(["coverage-collection"], job["needs"].AsSequence().Select(node => node.AsScalar()));
        var permissions = job["permissions"].AsMapping();
        Assert.Single(permissions.Children);
        Assert.Equal("read", permissions["contents"].AsScalar());
        Assert.DoesNotContain("secrets.", job.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(new YamlScalarNode("continue-on-error"), job.Children.Keys);
        var steps = job["steps"].AsSequence();
        Assert.Single(steps.Children);
        var verdict = FindStep(steps, "Verify pull request path policy verdict");
        Assert.DoesNotContain(new YamlScalarNode("continue-on-error"), verdict.Children.Keys);
        Assert.DoesNotContain(new YamlScalarNode("if"), verdict.Children.Keys);
        var inputs = verdict["env"].AsMapping();
        Assert.Equal(3, inputs.Children.Count);
        Assert.Equal("${{ needs.coverage-collection.outputs.path_policy_outcome }}", inputs["PATH_POLICY_OUTCOME"].AsScalar());
        Assert.Equal("${{ needs.coverage-collection.outputs.path_policy_commit }}", inputs["PATH_POLICY_COMMIT"].AsScalar());
        Assert.Equal("${{ github.event.pull_request.head.sha }}", inputs["PR_HEAD_COMMIT"].AsScalar());
        var script = verdict["run"].AsScalar();
        Assert.Contains("\"$PATH_POLICY_OUTCOME\" != success", script);
        Assert.Contains("\"$PATH_POLICY_COMMIT\" != \"$PR_HEAD_COMMIT\"", script);
        Assert.Contains("exit 1", script);
    }

    [Fact]
    public void InstalledCoverageCandidateAndConsumersUseTheSameEventHead()
    {
        var expected = EventHeadExpression;
        var repository = RepositoryRoot;
        var installerPath = TestPathUtils.PathUnder(repository, ".github", "scripts", "install-coverage-candidate.ps1");
        Assert.True(File.Exists(installerPath));
        var installer = File.ReadAllText(installerPath);
        Assert.Contains("$manifest.commit -ne $env:COVERAGE_SOURCE_COMMIT", installer, StringComparison.Ordinal);
        Assert.Contains("$manifest.commit -ne $commit", installer, StringComparison.Ordinal);
        Assert.Contains("$manifest.tree -ne $tree", installer, StringComparison.Ordinal);
        var jobs = BuildWorkflow["jobs"].AsMapping();
        var environment = BuildWorkflow["env"].AsMapping();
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
        var repository = RepositoryRoot;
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
        var repository = RepositoryRoot;
        Assert.True(File.Exists(TestPathUtils.PathUnder(repository, "tests", "coverage-candidate", "install-coverage-candidate.tests.ps1")));
        Assert.True(File.Exists(TestPathUtils.PathUnder(repository, "tests", "coverage-native-failure", "contracts.ps1")));
        Assert.True(File.Exists(TestPathUtils.PathUnder(repository, "tests", "coverage-v3-fanin", "verifier.tests.sh")));

        var steps = BuildWorkflow["jobs"].AsMapping()["coverage-cli-candidate"].AsMapping()["steps"].AsSequence();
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
        var producer = pack["run"].AsScalar();
        Assert.Contains("provider_sha512=\"$(sha512sum \"$provider_dll\"", producer);
        Assert.Contains("dotnet pack \"$provider_root/$provider_id.csproj\" --configuration Release --no-build --no-restore", producer);
        Assert.Contains("provider_sha256=\"$(sha256sum \"$provider_package\"", producer);
        Assert.Contains("providerSha256:$provider,providerAssemblySha512:$assembly", producer);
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
        var steps = BuildWorkflow["jobs"].AsMapping()["keycloak-theme-evidence"].AsMapping()["steps"].AsSequence();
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
        var repository = RepositoryRoot;
        Assert.True(File.Exists(TestPathUtils.PathUnder(repository, "tests", "keycloak-identity-feasibility", "verify-packed-worker-single-file.py")));
        Assert.True(File.Exists(TestPathUtils.PathUnder(repository, "tests", "keycloak-identity-feasibility", "verify-worker-consumer.py")));

        var steps = BuildWorkflow["jobs"].AsMapping()["keycloak-theme-evidence"].AsMapping()["steps"].AsSequence();
        var sdk = FindStep(steps, "Setup .NET SDK");
        var lifecycleProof = FindStep(steps, "Verify theme lifecycle contracts");
        var packedWorkerProof = FindStep(steps, "Verify packed single-file worker resolution and offline upgrade");
        var themeProof = FindStep(steps, "Prove the pinned sample theme image and disposable realm");

        Assert.Equal("bash", packedWorkerProof["shell"].AsScalar());
        Assert.Equal("python3 -B tests/keycloak-identity-feasibility/verify-packed-worker-single-file.py --dotnet \"$(command -v dotnet)\"",
            packedWorkerProof["run"].AsScalar());
        Assert.False(packedWorkerProof.Children.ContainsKey(new YamlScalarNode("if")));
        Assert.False(packedWorkerProof.Children.ContainsKey(new YamlScalarNode("continue-on-error")));
        Assert.True(IndexOf(steps, sdk) < IndexOf(steps, lifecycleProof));
        Assert.Contains("validate-tests --suite keycloak-theme", lifecycleProof["run"].AsScalar());
        Assert.Contains("github.event_name == 'pull_request'", lifecycleProof["if"].AsScalar());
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
        var lifecycle = RepositoryTestProducer.Suites(RepositoryTestProducer.AllId)[0].Filter;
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
    public void NativeSummaryUsesOnlyTheFinalVerifierReportAndPreservesItsExitCode()
    {
        var steps = NativeJob["steps"].AsSequence();
        var verify = FindStep(steps, "Verify retained evidence manifest");
        Assert.Equal("verify", verify["id"].AsScalar());
        Assert.Contains("--github-output $env:GITHUB_OUTPUT", verify["run"].AsScalar());
        Assert.Contains("if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }", verify["run"].AsScalar());
        Assert.DoesNotContain("steps.run.outcome", verify["if"].AsScalar());

        var summary = FindStep(steps, "Write lane summary");
        Assert.Equal("${{ always() }}", summary["if"].AsScalar());
        var environment = summary["env"].AsMapping();
        Assert.Equal("${{ steps.run.outcome == 'success' && steps.verify.outcome == 'success' && steps.verify.outputs.verified_report || '' }}",
            environment["VERIFIED_REPORT"].AsScalar());
        Assert.Equal("${{ steps.verify.outcome == 'failure' && steps.verify.outputs.rejected_report || '' }}",
            environment["REJECTED_REPORT"].AsScalar());
        var command = summary["run"].AsScalar();
        Assert.Contains("$lines.Add($env:VERIFIED_REPORT)", command);
        Assert.Contains("$lines.Add($env:REJECTED_REPORT)", command);
        Assert.Contains("Native evidence report unavailable", command);
        Assert.Contains("Coverage and package checks report separately", command);
        Assert.DoesNotContain("Get-Content", command);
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
        var jobs = BuildWorkflow["jobs"].AsMapping();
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
        Assert.Equal("ubuntu-24.04", collection["runs-on"].AsScalar());
        Assert.False(collection.Children.ContainsKey(new YamlScalarNode("strategy")));
        Assert.Contains("export APPSURFACE_PACKED_JOURNEY_BUILT_COMMIT=\"$COVERAGE_SOURCE_COMMIT\"", collect["run"].AsScalar());
        Assert.Contains("export APPSURFACE_DOCTOR_CANDIDATE_FEED=\"$RUNNER_TEMP/$COVERAGE_CLI_CANDIDATE_FEED_NAME\"", collect["run"].AsScalar());
        Assert.Contains("export APPSURFACE_TAMPER_TEST_PACKAGE=\"$RUNNER_TEMP/$COVERAGE_CLI_CANDIDATE_FEED_NAME/ForgeTrust.AppSurface.Cli.$COVERAGE_CLI_CANDIDATE_VERSION.nupkg\"", collect["run"].AsScalar());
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
            BuildWorkflow["env"].AsMapping()["COVERAGE_COLLECTION_DIRECTORY_NAME"].AsScalar());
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
        var repository = RepositoryRoot;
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
        Assert.Contains("checkpoint1-${C1_SELECTOR}-evidence", discovery);
        Assert.Contains("checkpoint1-${C1_SELECTOR}-inputs", discovery);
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
        var repository = RepositoryRoot;
        var qualification = LoadWorkflow(repository, "observation-worker.yml");
        Assert.Contains(new YamlScalarNode("workflow_call"), qualification["on"].AsMapping().Children.Keys);
        var input = qualification["on"].AsMapping()["workflow_call"].AsMapping()["inputs"]
            .AsMapping()["requires_solution_coverage"].AsMapping();
        Assert.Equal("true", input["required"].AsScalar());
        Assert.Equal("boolean", input["type"].AsScalar());
        Assert.Equal(EventHeadExpression, qualification["env"].AsMapping()["C1_SOURCE"].AsScalar());
        var workerJob = qualification["jobs"].AsMapping()["worker-selector"].AsMapping();
        var strategy = workerJob["strategy"].AsMapping();
        Assert.Equal("false", strategy["fail-fast"].AsScalar());
        var matrix = strategy["matrix"].AsMapping();
        Assert.Single(matrix.Children);
        Assert.Equal(
            ["None", "N04", "N05", "N06", "N07", "N08", "N09", "N10", "N11", "N12", "N13", "N14", "N15", "N16"],
            matrix["selector"].AsSequence().Select(node => node.AsScalar()));
        Assert.Equal("${{ matrix.selector }}", workerJob["env"].AsMapping()["C1_SELECTOR"].AsScalar());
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
        Assert.Equal("issue779-checkpoint1-selector-${{ matrix.selector }}-${{ github.run_id }}-${{ github.run_attempt }}",
            pristine["with"].AsMapping()["name"].AsScalar());
        const string collectCoverage = "${{ success() && inputs.requires_solution_coverage && matrix.selector == 'None' }}";
        Assert.Equal(collectCoverage, replay["if"].AsScalar());
        Assert.Equal(collectCoverage, upload["if"].AsScalar());

        var jobs = BuildWorkflow["jobs"].AsMapping();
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
        var repository = RepositoryRoot;
        var collection = BuildWorkflow["jobs"].AsMapping()["coverage-collection"].AsMapping();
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
        Assert.DoesNotContain(new YamlScalarNode("COVERAGE_CLI_CANDIDATE_VERSION"), BuildWorkflow["env"].AsMapping().Children.Keys);
        var jobs = BuildWorkflow["jobs"].AsMapping();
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
                else if (action == TestProofAction || action.StartsWith("actions/upload-artifact@", StringComparison.Ordinal))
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
        var repository = RepositoryRoot;
        var qualification = File.ReadAllText(TestPathUtils.PathUnder(repository,
            ".github", "scripts", "verify-coverage-v3-fanin.sh"));
        Assert.DoesNotContain("GITHUB_RUN_ATTEMPT", qualification, StringComparison.Ordinal);
        Assert.Equal(2, qualification.Split("--arg attempt \"$COVERAGE_RUN_ATTEMPT\"", StringSplitOptions.None).Length - 1);
    }

    [Fact]
    public void CollectionJobOutlastsItsCommandDeadlineSoDiagnosticsCanUpload()
    {
        var collection = BuildWorkflow["jobs"].AsMapping()["coverage-collection"].AsMapping();
        var jobLimit = TimeSpan.FromMinutes(int.Parse(collection["timeout-minutes"].AsScalar(), CultureInfo.InvariantCulture));

        Assert.Equal(TimeSpan.FromMinutes(115), jobLimit);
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
        var repository = RepositoryRoot;
        var jobs = LoadWorkflow(repository, workflow)["jobs"].AsMapping();

        Assert.Equal("ubuntu-24.04", jobs[job].AsMapping()["runs-on"].AsScalar());
    }

    [Fact]
    public void DocsExportOverlapsBuildButDeploymentWaitsForAllPreviouslyRequiredAcceptance()
    {
        var jobs = BuildWorkflow["jobs"].AsMapping();
        Assert.DoesNotContain(new YamlScalarNode("needs"), jobs["export-appsurface-docs"].AsMapping().Children.Keys);
        var deploy = jobs["deploy-appsurface-docs"].AsMapping();
        Assert.Equal(["export-appsurface-docs", "build", "coverage-manifest-gate"],
            deploy["needs"].AsSequence().Select(node => node.AsScalar()));
        Assert.Contains("!cancelled()", deploy["if"].AsScalar(), StringComparison.Ordinal);
        Assert.Equal("${{ always() && github.event_name == 'pull_request' }}", jobs["path-policy"].AsMapping()["if"].AsScalar());
        Assert.Contains("path-policy", jobs["coverage-manifest-gate"].AsMapping()["needs"].AsSequence().Select(node => node.AsScalar()));
    }

    /// <summary>
    /// Checks each pnpm setup against the checkout it builds. Ordinary workflows use the current Web manifest.
    /// The untimed replay must check out the recorded fixture and use the pnpm version from its receipt.
    /// All fixed Node.js majors must agree. The paired study workflows take their versions as inputs.
    /// </summary>
    [Fact]
    public void WorkflowWebToolchainPinsMatchThePackageManagerDeclaration()
    {
        var repository = RepositoryRoot;
        using var package = JsonDocument.Parse(File.ReadAllText(TestPathUtils.PathUnder(repository, "Web", "package.json")));
        var packageManager = package.RootElement.GetProperty("packageManager").GetString()!;
        Assert.StartsWith("pnpm@", packageManager, StringComparison.Ordinal);
        var pnpmVersion = packageManager["pnpm@".Length..];
        var pnpmPins = new List<string>();
        var replayPnpmPins = new List<string>();
        var nodePins = new List<string>();
        const string replayFile = "evidence-profile-replay.yml";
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
                    {
                        var version = with["version"].AsScalar();
                        if (Path.GetFileName(file) == replayFile)
                            replayPnpmPins.Add(version);
                        else
                            pnpmPins.Add(location + " pnpm " + version);
                    }
                    else if (uses.AsScalar().StartsWith("actions/setup-node@", StringComparison.Ordinal))
                        nodePins.Add(location + " node " + with["node-version"].AsScalar());
                }
            }
        }

        Assert.NotEmpty(pnpmPins);
        Assert.All(pnpmPins, pin => Assert.EndsWith(" pnpm " + pnpmVersion, pin, StringComparison.Ordinal));
        using var receipt = JsonDocument.Parse(File.ReadAllText(TestPathUtils.PathUnder(
            repository, ".github", "studies", "issue-780", "untimed-replay-parity.json")));
        var replay = LoadWorkflow(repository, replayFile);
        var replaySteps = replay["jobs"].AsMapping()["package-gate"].AsMapping()["steps"].AsSequence();
        Assert.Equal("${{ env.FIXTURE_HEAD }}", FindStep(replaySteps, "Checkout code")["with"].AsMapping()["ref"].AsScalar());
        Assert.Equal(receipt.RootElement.GetProperty("fixtureHead").GetString(), replay["env"].AsMapping()["FIXTURE_HEAD"].AsScalar());
        var toolchain = receipt.RootElement.GetProperty("runnerFacts").GetProperty("replay").GetProperty("toolchain");
        Assert.Equal(toolchain.GetProperty("pnpm").GetString(), Assert.Single(replayPnpmPins));
        Assert.NotEmpty(nodePins);
        Assert.Single(nodePins.Select(pin => pin[(pin.LastIndexOf(" node ", StringComparison.Ordinal) + 6)..]).Distinct(StringComparer.Ordinal));
    }

    [Fact]
    public void PackageGatePlansBeforeNodeAndUsesOnlyScopedPackageProducer()
    {
        var job = PackageWorkflow["jobs"].AsMapping()["package-gate"].AsMapping();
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

    private static YamlMappingNode LoadWorkflow(string repository, string name) =>
        LoadYaml(TestPathUtils.PathUnder(repository, ".github", "workflows", name));

    private static YamlMappingNode LoadYaml(string path)
    {
        using var reader = File.OpenText(path);
        var yaml = new YamlStream();
        yaml.Load(reader);
        return (YamlMappingNode)yaml.Documents.Single().RootNode;
    }

    private static (string Scope, string Selector)[] ReadSelectorInventory(string repository)
    {
        var path = TestPathUtils.PathUnder(repository, ".github", "workflows", "native-coverage-test-selectors.txt");
        return File.ReadAllLines(path).Select(line =>
        {
            var entry = line.Split('\t', 2);
            Assert.Equal(2, entry.Length);
            Assert.Contains(entry[0], new[] { "native", "shared-cli", "lifecycle-cli", "lifecycle-aspire" });
            Assert.StartsWith("FullyQualifiedName~", entry[1], StringComparison.Ordinal);
            return (entry[0], entry[1]);
        }).ToArray();
    }

    private YamlMappingNode NativeJob => NativeWorkflow["jobs"].AsMapping()["native-evidence"].AsMapping();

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
