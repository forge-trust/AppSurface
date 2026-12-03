using System.Diagnostics;
using System.Text.Json;
using ForgeTrust.AppSurface.Testing;
using YamlDotNet.RepresentationModel;

namespace ForgeTrust.AppSurface.Cli.Tests;

public sealed class CoverageSolutionScriptTests
{
    [Fact]
    public void Script_ShouldDelegateDefaultLaneToSourceCliWithManagedEvidence()
    {
        var script = string.Concat(ReadScript(), "\n", ReadRepositoryFile("scripts", "coverage-gate-fanin.sh"));

        Assert.Contains("CLI_PROJECT=\"$ROOT_DIR/Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj\"", script, StringComparison.Ordinal);
        Assert.Contains("coverage", script, StringComparison.Ordinal);
        Assert.Contains("run", script, StringComparison.Ordinal);
        Assert.DoesNotContain("COVERAGE_RUNNER_PROJECT", script, StringComparison.Ordinal);
        Assert.DoesNotContain("\n  --include ", script, StringComparison.Ordinal);
        Assert.DoesNotContain("\n  --exclude ", script, StringComparison.Ordinal);
        Assert.Contains("--exclusive-test-project ForgeTrust.AppSurface.Config.Tests.csproj", script, StringComparison.Ordinal);
        Assert.Contains("--exclusive-test-project AuthAspNetCoreDevAuthExample.Tests.csproj", script, StringComparison.Ordinal);
        Assert.Contains("--exclusive-test-project AuthWebRazorWireProofExample.Tests.csproj", script, StringComparison.Ordinal);
        Assert.Contains("--exclusive-test-project ForgeTrust.AppSurface.Durable.PostgreSql.Tests.csproj", script, StringComparison.Ordinal);
        Assert.Contains("--exclusive-test-project ForgeTrust.RazorWire.Cli.Tests.csproj", script, StringComparison.Ordinal);
        Assert.Contains("--exclusive-test-project ForgeTrust.AppSurface.Web.Tailwind.Tests.csproj", script, StringComparison.Ordinal);
        Assert.Contains("--test-results junit", script, StringComparison.Ordinal);
        Assert.Contains("--slow-test-diagnostics", script, StringComparison.Ordinal);
        Assert.DoesNotContain("--logger \"GitHubActions;report-warnings=false\"", script, StringComparison.Ordinal);
        Assert.Contains("COVERAGE_GATE_DIFF_BASE", script, StringComparison.Ordinal);
        Assert.Contains("-- coverage gate", script, StringComparison.Ordinal);
        Assert.Contains("--min-line 95", script, StringComparison.Ordinal);
        Assert.Contains("--min-branch 85", script, StringComparison.Ordinal);
        Assert.Contains("--diff-base \"$COVERAGE_GATE_DIFF_BASE\"", script, StringComparison.Ordinal);
        Assert.Contains("--min-patch-line 95", script, StringComparison.Ordinal);
        Assert.Contains("--min-patch-branch 85", script, StringComparison.Ordinal);
        Assert.Contains("--patch-line-mode codecov", script, StringComparison.Ordinal);
        Assert.Contains("COVERAGE_REQUIRE_NON_SANDBOX:-true", script, StringComparison.Ordinal);
        Assert.Contains("coverage_command=(\"$COVERAGE_CLI_PATH\")", script, StringComparison.Ordinal);
        Assert.Contains("--operation fanin", script, StringComparison.Ordinal);
        Assert.Contains("--run-id \"$COVERAGE_RUN_ID\"", script, StringComparison.Ordinal);
        Assert.DoesNotContain("coverage_fanin.py", script, StringComparison.Ordinal);
        Assert.DoesNotContain("python", script, StringComparison.Ordinal);
        Assert.Contains("if [[ -n \"$COVERAGE_GATE_DIFF_BASE\" ]]; then", script, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildWorkflowBindsInstalledCandidateAndThreeNativeInputsToCurrentSourceAndRun()
    {
        var workflow = ReadWorkflow();
        Assert.DoesNotContain("coverage_fanin.py", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("test_coverage_fanin.py", workflow, StringComparison.Ordinal);
        var yaml = new YamlStream();
        using var reader = new StringReader(workflow);
        yaml.Load(reader);
        var jobs = (YamlMappingNode)((YamlMappingNode)yaml.Documents.Single().RootNode)["jobs"];
        var candidateSteps = ((YamlSequenceNode)((YamlMappingNode)jobs["coverage-cli-candidate"])["steps"])
            .OfType<YamlMappingNode>();
        var upload = Assert.Single(candidateSteps, step => step.Children.TryGetValue("uses", out var action)
            && action.ToString().StartsWith("actions/upload-artifact@", StringComparison.Ordinal));
        Assert.Equal("coverage-cli-candidate-${{ github.run_attempt }}", ((YamlMappingNode)upload["with"])["name"].ToString());
        foreach (var name in new[] { "build", "coverage-security-platform", "coverage-collection" })
        {
            var steps = ((YamlSequenceNode)((YamlMappingNode)jobs[name])["steps"]).OfType<YamlMappingNode>();
            var download = Assert.Single(steps, step => step.Children.TryGetValue("with", out var inputs)
                && inputs is YamlMappingNode values && values.Children.TryGetValue("name", out var artifact)
                && artifact.ToString().StartsWith("coverage-cli-candidate", StringComparison.Ordinal));
            Assert.Equal("coverage-cli-candidate-${{ github.run_attempt }}", ((YamlMappingNode)download["with"])["name"].ToString());
        }
        Assert.Contains("Candidate CLI package source, SDK, or pinned version does not match this lane.", workflow, StringComparison.Ordinal);
        Assert.Contains("COVERAGE_RUN_SCOPE: ${{ github.repository }}", workflow, StringComparison.Ordinal);
        Assert.Contains("COVERAGE_RUN_ID: ${{ github.run_id }}", workflow, StringComparison.Ordinal);
        Assert.Contains("COVERAGE_RUN_ATTEMPT: ${{ github.run_attempt }}", workflow, StringComparison.Ordinal);
        Assert.Contains("COVERAGE_DOGFOOD_OUTPUT", workflow, StringComparison.Ordinal);
        Assert.Contains("/composed/coverage.cobertura.xml", workflow, StringComparison.Ordinal);
        Assert.Contains("steps.solution-coverage.outcome == 'success'", workflow, StringComparison.Ordinal);
    }

    [Fact]
    public void BothCoverageLanesRequireAnIsolatedFeedAndCheckTheInstalledArchiveBeforeExecution()
    {
        var yaml = new YamlStream();
        using var reader = new StringReader(ReadWorkflow());
        yaml.Load(reader);
        var jobs = (YamlMappingNode)((YamlMappingNode)yaml.Documents.Single().RootNode)["jobs"];
        foreach (var name in new[] { "build", "coverage-security-platform", "coverage-collection" })
        {
            var job = (YamlMappingNode)jobs[name];
            var steps = ((YamlSequenceNode)job["steps"]).OfType<YamlMappingNode>();
            var install = Assert.Single(steps, step => step.Children.TryGetValue("name", out var title)
                && title is YamlScalarNode { Value: "Verify and install candidate CLI" });
            var command = Assert.IsType<YamlScalarNode>(install["run"]).Value!;
            Assert.DoesNotContain("--add-source", command, StringComparison.Ordinal);
            Assert.Contains("<packageSources><clear />", command, StringComparison.Ordinal);
            Assert.Contains("--configfile $toolConfig", command, StringComparison.Ordinal);
            var check = command.IndexOf("Get-FileHash -LiteralPath $installedArchives[0].FullName", StringComparison.Ordinal);
            var publish = command.IndexOf("COVERAGE_CLI_PATH=$command", StringComparison.Ordinal);
            Assert.True(check >= 0 && publish > check);
        }
    }

    [Theory]
    [MemberData(nameof(RetiredWrapperInputs))]
    public async Task Script_ShouldRejectRetiredInputsBeforeStartingDotnetOrCreatingOutput(
        string input,
        string[] arguments,
        string? environmentName,
        string? environmentValue,
        string expectedReplacement)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var result = await RunScriptAsync(arguments, environmentName, environmentValue);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains(input, result.StandardError, StringComparison.Ordinal);
        Assert.Contains(expectedReplacement, result.StandardError, StringComparison.Ordinal);
        Assert.False(result.DotnetInvoked, "A rejected wrapper form must not invoke dotnet.");
        Assert.False(result.CoverageOutputCreated, "A rejected wrapper form must not create coverage output.");
    }

    [Fact]
    public void BuildWorkflow_ShouldUseSharedEvidencePolicyForDefaultLane()
    {
        var workflow = ReadWorkflow();

        var yaml = new YamlStream();
        using var reader = new StringReader(workflow);
        yaml.Load(reader);
        var root = (YamlMappingNode)yaml.Documents.Single().RootNode;
        var jobs = (YamlMappingNode)root.Children[new YamlScalarNode("jobs")];
        var build = (YamlMappingNode)jobs.Children[new YamlScalarNode("build")];
        Assert.Equal("60", ((YamlScalarNode)build.Children[new YamlScalarNode("timeout-minutes")]).Value);
        Assert.Contains("ForgeTrust.AppSurface.Evidence.Validation.dll", workflow, StringComparison.Ordinal);
        Assert.Contains("--operation plan --scope coverage --policy .github/evidence.policy.json", workflow, StringComparison.Ordinal);
        Assert.Contains("--operation run --scope coverage", workflow, StringComparison.Ordinal);
        Assert.Contains("--operation verify --scope coverage", workflow, StringComparison.Ordinal);
        Assert.Contains("Verify Cloud Run execution fixture comparisons", workflow, StringComparison.Ordinal);
        Assert.Contains("COVERAGE_DIFF_BASE: ${{ needs.coverage-evidence-plan.outputs.diff_base }}", workflow, StringComparison.Ordinal);
        Assert.Contains("--manifest \"$evidence_root/evidence-manifest.json\" --artifact-root \"$evidence_root/artifacts\"", workflow, StringComparison.Ordinal);
        Assert.Contains("Publish bounded test-result and slow-test diagnostics summary", workflow, StringComparison.Ordinal);
        Assert.Contains("test-result-diagnostics", workflow, StringComparison.Ordinal);
        Assert.Contains("TestResults/coverage-evidence/**", workflow, StringComparison.Ordinal);
        Assert.Contains("${{ runner.temp }}/solution-coverage-collection/coverage/junit-*.xml", workflow, StringComparison.Ordinal);
        Assert.Contains("$RUNNER_TEMP/solution-coverage-collection/coverage/slow-test-diagnostics.md", workflow, StringComparison.Ordinal);
        Assert.Contains("Test-result and slow-test diagnostics were truncated in this summary", workflow, StringComparison.Ordinal);
        Assert.Contains("Download the \\`coverage-collection-diagnostics\\` artifact for the complete report.", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("render-junit-test-summary.py", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("TEST_RESULT_SUMMARY", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("coverage run \\", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("Gate PR coverage with AppSurface CLI", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("Gate baseline coverage with AppSurface CLI", workflow, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildWorkflow_ShouldRequirePackedDurableConsumersBeforeCoverageWithoutSharingItsJobBudget()
    {
        var yaml = new YamlStream();
        using var reader = new StringReader(ReadWorkflow());
        yaml.Load(reader);
        var root = (YamlMappingNode)yaml.Documents.Single().RootNode;
        var jobs = (YamlMappingNode)root.Children[new YamlScalarNode("jobs")];
        var build = (YamlMappingNode)jobs.Children[new YamlScalarNode("build")];
        var dependencies = (YamlSequenceNode)build.Children[new YamlScalarNode("needs")];
        Assert.Equal(
            new[] { "coverage-evidence-plan", "coverage-cli-candidate", "coverage-security-platform", "packed-durable-consumers", "coverage-collection" },
            dependencies.Children.Cast<YamlScalarNode>().Select(node => node.Value));
        Assert.Equal("60", ((YamlScalarNode)build.Children[new YamlScalarNode("timeout-minutes")]).Value);
        var buildCondition = ((YamlScalarNode)build.Children[new YamlScalarNode("if")]).Value!;
        Assert.Equal(
            "${{ !cancelled() && needs.coverage-evidence-plan.result == 'success' && needs.packed-durable-consumers.result == 'success' && needs.coverage-collection.result == 'success' && ((needs.coverage-evidence-plan.outputs.requires_coverage == 'true' && needs.coverage-cli-candidate.result == 'success') || (needs.coverage-evidence-plan.outputs.requires_coverage != 'true' && needs.coverage-cli-candidate.result == 'skipped')) && ((needs.coverage-evidence-plan.outputs.requires_native_coverage == 'true' && needs.coverage-security-platform.result == 'success') || (needs.coverage-evidence-plan.outputs.requires_native_coverage != 'true' && needs.coverage-security-platform.result == 'skipped')) }}",
            buildCondition);

        var packed = (YamlMappingNode)jobs.Children[new YamlScalarNode("packed-durable-consumers")];
        Assert.Equal("ubuntu-latest", ((YamlScalarNode)packed.Children[new YamlScalarNode("runs-on")]).Value);
        Assert.Equal("15", ((YamlScalarNode)packed.Children[new YamlScalarNode("timeout-minutes")]).Value);
        Assert.False(packed.Children.ContainsKey(new YamlScalarNode("continue-on-error")));
        Assert.False(packed.Children.ContainsKey(new YamlScalarNode("if")));
        var steps = (YamlSequenceNode)packed.Children[new YamlScalarNode("steps")];
        var sdk = Assert.Single(steps.Children.OfType<YamlMappingNode>(), step =>
            ((YamlScalarNode)step.Children[new YamlScalarNode("name")]).Value == "Setup .NET SDK");
        Assert.Equal("${{ env.COVERAGE_SDK_VERSION }}", ((YamlScalarNode)((YamlMappingNode)sdk.Children[new YamlScalarNode("with")]).Children[new YamlScalarNode("dotnet-version")]).Value);
        var selection = Assert.Single(steps.Children.OfType<YamlMappingNode>(), step =>
            ((YamlScalarNode)step.Children[new YamlScalarNode("name")]).Value == "Select exact coverage SDK");
        Assert.Contains("rollForward = \"disable\"", ((YamlScalarNode)selection.Children[new YamlScalarNode("run")]).Value!, StringComparison.Ordinal);
        var restore = Assert.Single(steps.Children.OfType<YamlMappingNode>(), step =>
            ((YamlScalarNode)step.Children[new YamlScalarNode("name")]).Value == "Restore .NET packages (locked)");
        Assert.Equal("dotnet restore ForgeTrust.AppSurface.slnx --locked-mode", ((YamlScalarNode)restore.Children[new YamlScalarNode("run")]).Value);
        var proof = Assert.Single(steps.Children.OfType<YamlMappingNode>(), step =>
            ((YamlScalarNode)step.Children[new YamlScalarNode("name")]).Value == "Verify packed Durable consumers");
        Assert.Equal("./Durable/verify-packed-consumers.sh", ((YamlScalarNode)proof.Children[new YamlScalarNode("run")]).Value);
        Assert.False(proof.Children.ContainsKey(new YamlScalarNode("continue-on-error")));
        Assert.False(proof.Children.ContainsKey(new YamlScalarNode("if")));
        Assert.True(steps.Children.IndexOf(restore) < steps.Children.IndexOf(proof));
        var buildSteps = (YamlSequenceNode)build.Children[new YamlScalarNode("steps")];
        Assert.DoesNotContain(buildSteps.Children.OfType<YamlMappingNode>(), step =>
            ((YamlScalarNode)step.Children[new YamlScalarNode("name")]).Value == "Verify packed Durable consumers");
    }

    [Fact]
    public void BuildWorkflow_ShouldUploadVerifiedFaninOnlyAfterTheCoverageGateSucceeds()
    {
        var yaml = new YamlStream();
        using var reader = new StringReader(ReadWorkflow());
        yaml.Load(reader);

        var root = (YamlMappingNode)yaml.Documents.Single().RootNode;
        var jobs = (YamlMappingNode)root.Children[new YamlScalarNode("jobs")];
        var build = (YamlMappingNode)jobs.Children[new YamlScalarNode("build")];
        var steps = (YamlSequenceNode)build.Children[new YamlScalarNode("steps")];
        var coverage = Assert.Single(steps.Children.OfType<YamlMappingNode>(), step =>
            ((YamlScalarNode)step.Children[new YamlScalarNode("name")]).Value == "Run solution coverage and gate");
        Assert.Equal("solution-coverage", ((YamlScalarNode)coverage.Children[new YamlScalarNode("id")]).Value);
        var coverageCommand = ((YamlScalarNode)coverage.Children[new YamlScalarNode("run")]).Value!;
        Assert.Contains("--operation run --scope coverage", coverageCommand, StringComparison.Ordinal);
        Assert.Contains("--operation verify --scope coverage", coverageCommand, StringComparison.Ordinal);
        Assert.Contains("--native-coverage-directory \"$RUNNER_TEMP/coverage-native-inputs\"", coverageCommand, StringComparison.Ordinal);
        Assert.False(coverage.Children.ContainsKey(new YamlScalarNode("continue-on-error")));
        var environment = (YamlMappingNode)coverage.Children[new YamlScalarNode("env")];
        Assert.Equal("${{ needs.coverage-evidence-plan.outputs.diff_base }}", ((YamlScalarNode)environment.Children[new YamlScalarNode("COVERAGE_DIFF_BASE")]).Value);

        var upload = Assert.Single(steps.Children.OfType<YamlMappingNode>(), step =>
            ((YamlScalarNode)step.Children[new YamlScalarNode("name")]).Value == "Upload coverage reports to Codecov");
        Assert.True(steps.Children.IndexOf(coverage) < steps.Children.IndexOf(upload));
        Assert.Equal(
            "${{ success() && needs.coverage-evidence-plan.outputs.requires_coverage == 'true' && steps.solution-coverage.outcome == 'success' && env.CODECOV_TOKEN_PRESENT == 'true' }}",
            ((YamlScalarNode)upload.Children[new YamlScalarNode("if")]).Value);
        var uploadWith = (YamlMappingNode)upload.Children[new YamlScalarNode("with")];
        Assert.Equal("${{ github.event_name == 'pull_request' && needs.coverage-evidence-plan.outputs.requires_native_coverage == 'true' && 'TestResults/coverage-evidence/coverage-fanin/composed/coverage.cobertura.xml' || 'TestResults/coverage-evidence/coverage/coverage.cobertura.xml' }}",
            ((YamlScalarNode)uploadWith.Children[new YamlScalarNode("files")]).Value);
        Assert.Equal("true", ((YamlScalarNode)uploadWith.Children[new YamlScalarNode("disable_search")]).Value);

        var collection = (YamlMappingNode)jobs.Children[new YamlScalarNode("coverage-collection")];
        Assert.Contains("coverage-cli-candidate",
            ((YamlSequenceNode)collection.Children[new YamlScalarNode("needs")]).Children
                .Cast<YamlScalarNode>().Select(node => node.Value));
        var collectionSteps = (YamlSequenceNode)collection.Children[new YamlScalarNode("steps")];
        var collectionEnvironment = (YamlMappingNode)collection.Children[new YamlScalarNode("env")];
        Assert.Equal("${{ secrets.CODECOV_TOKEN != '' }}", ((YamlScalarNode)collectionEnvironment.Children[new YamlScalarNode("CODECOV_TOKEN_PRESENT")]).Value);
        var testResults = Assert.Single(collectionSteps.Children.OfType<YamlMappingNode>(), step =>
            ((YamlScalarNode)step.Children[new YamlScalarNode("name")]).Value == "Upload test results to Codecov");
        var collectCoverage = Assert.Single(collectionSteps.Children.OfType<YamlMappingNode>(), step =>
            ((YamlScalarNode)step.Children[new YamlScalarNode("name")]).Value == "Collect solution coverage");
        var collectCommand = ((YamlScalarNode)collectCoverage.Children[new YamlScalarNode("run")]).Value!;
        Assert.Contains("--coverage-cli \"$COVERAGE_CLI_PATH\"", collectCommand, StringComparison.Ordinal);
        Assert.Contains("--operation collect-coverage", collectCommand, StringComparison.Ordinal);
        Assert.DoesNotContain(steps.Children.OfType<YamlMappingNode>(), step =>
            ((YamlScalarNode)step.Children[new YamlScalarNode("name")]).Value == "Upload test results to Codecov");
        var testResultsWith = (YamlMappingNode)testResults.Children[new YamlScalarNode("with")];
        Assert.Equal("${{ runner.temp }}/solution-coverage-collection/coverage/junit-*.xml", ((YamlScalarNode)testResultsWith.Children[new YamlScalarNode("files")]).Value);
        Assert.Equal("test_results", ((YamlScalarNode)testResultsWith.Children[new YamlScalarNode("report_type")]).Value);
        var summary = Assert.Single(collectionSteps.Children.OfType<YamlMappingNode>(), step =>
            ((YamlScalarNode)step.Children[new YamlScalarNode("name")]).Value == "Publish bounded test-result and slow-test diagnostics summary");
        Assert.Equal("${{ always() && !cancelled() && needs.coverage-evidence-plan.outputs.requires_coverage == 'true' }}",
            ((YamlScalarNode)summary.Children[new YamlScalarNode("if")]).Value);
        Assert.DoesNotContain(steps.Children.OfType<YamlMappingNode>(), step =>
            ((YamlScalarNode)step.Children[new YamlScalarNode("name")]).Value == "Publish bounded test-result and slow-test diagnostics summary");
        Assert.Equal(
            "${{ always() && !cancelled() && needs.coverage-evidence-plan.outputs.requires_coverage == 'true' && env.CODECOV_TOKEN_PRESENT == 'true' }}",
            ((YamlScalarNode)testResults.Children[new YamlScalarNode("if")]).Value);
    }

    [Fact]
    public void BuildWorkflow_ShouldCaptureCoverageSecurityHangDiagnosticsBeforeTheJobTimeout()
    {
        var workflow = ReadWorkflow();
        var yaml = new YamlStream();
        using var reader = new StringReader(workflow);
        yaml.Load(reader);

        var root = (YamlMappingNode)yaml.Documents.Single().RootNode;
        var jobs = (YamlMappingNode)root.Children[new YamlScalarNode("jobs")];
        var coverageJob = (YamlMappingNode)jobs.Children[new YamlScalarNode("coverage-security-platform")];
        Assert.Equal("Coverage security contracts (${{ matrix.os }})", ((YamlScalarNode)coverageJob.Children[new YamlScalarNode("name")]).Value);
        Assert.Equal("${{ matrix.os }}", ((YamlScalarNode)coverageJob.Children[new YamlScalarNode("runs-on")]).Value);
        Assert.Equal("${{ (matrix.os == 'macos-latest' || matrix.os == 'windows-latest') && 40 || 20 }}",
            ((YamlScalarNode)coverageJob.Children[new YamlScalarNode("timeout-minutes")]).Value);

        var steps = (YamlSequenceNode)coverageJob.Children[new YamlScalarNode("steps")];
        var runCoverage = Assert.Single(steps.Children.OfType<YamlMappingNode>(), step =>
            ((YamlScalarNode)step.Children[new YamlScalarNode("name")]).Value == "Run coverage security contracts");
        var runCommand = ((YamlScalarNode)runCoverage.Children[new YamlScalarNode("run")]).Value!;
        Assert.Equal("pwsh", ((YamlScalarNode)runCoverage.Children[new YamlScalarNode("shell")]).Value);
        Assert.Equal(1, CountOccurrences(runCommand, "& $env:COVERAGE_CLI_PATH @arguments"));
        Assert.Contains("$arguments = @('coverage', 'run')", runCommand, StringComparison.Ordinal);
        Assert.Contains("$projects = @(Get-Content -LiteralPath '.github/workflows/native-coverage-test-projects.txt')", runCommand, StringComparison.Ordinal);
        Assert.Contains("foreach ($project in $projects)", runCommand, StringComparison.Ordinal);
        Assert.Contains("$arguments += @('--test-project', $project)", runCommand, StringComparison.Ordinal);
        Assert.Contains("'--configuration', 'Release', '--no-restore'", runCommand, StringComparison.Ordinal);
        Assert.Contains("'--test-argument', '/p:TailwindEnabled=false'", runCommand, StringComparison.Ordinal);
        Assert.Contains("$filter = & dotnet $dogfood --print-test-filter native", runCommand, StringComparison.Ordinal);
        Assert.Contains("'--test-argument', '--filter', '--test-argument', $filter", runCommand, StringComparison.Ordinal);
        Assert.Contains("'--logger', 'console;verbosity=detailed'", runCommand, StringComparison.Ordinal);
        Assert.Contains("'--test-results', 'junit', '--artifact-retention', 'full'", runCommand, StringComparison.Ordinal);
        Assert.Contains("'--test-argument', '--blame-hang', '--test-argument', '--blame-hang-timeout', '--test-argument', '2m'", runCommand, StringComparison.Ordinal);
        Assert.Contains("'--test-argument', '--blame-hang-dump-type', '--test-argument', 'mini'", runCommand, StringComparison.Ordinal);
        Assert.Contains("if ($LASTEXITCODE -ne 0) { throw \"Native coverage collection failed\" }", runCommand, StringComparison.Ordinal);

        // The installed collector supplies these settings after the forwarded test arguments.
        var coverageCommand = ReadRepositoryFile("Cli", "ForgeTrust.AppSurface.Cli", "CoverageRun.cs");
        var coverageDriver = ReadRepositoryFile("Cli", "ForgeTrust.AppSurface.Cli", "CoverageRunDrivers.cs");
        Assert.Contains("public string CoverageDriverName { get; set; } = \"collector\"", coverageCommand, StringComparison.Ordinal);
        Assert.Contains("ExcludeFilter ?? \"[*.Tests]*,[*.IntegrationTests]*\"", coverageCommand, StringComparison.Ordinal);
        Assert.Contains("\"--collect:XPlat Code Coverage\"", coverageDriver, StringComparison.Ordinal);
        Assert.Contains("arguments.Add(\"DataCollectionRunSettings.DataCollectors.DataCollector.Configuration.Format=cobertura\")", coverageDriver, StringComparison.Ordinal);
        Assert.Contains("DataCollectionRunSettings.DataCollectors.DataCollector.Configuration.Exclude={request.ExcludeFilter}", coverageDriver, StringComparison.Ordinal);

        var prepareDiagnostics = Assert.Single(steps.Children.OfType<YamlMappingNode>(), step =>
            ((YamlScalarNode)step.Children[new YamlScalarNode("name")]).Value == "Create packed reuse diagnostics directory");
        Assert.True(steps.Children.IndexOf(prepareDiagnostics) < steps.Children.IndexOf(runCoverage));
        Assert.Equal("packed-reuse-diagnostics", ((YamlScalarNode)prepareDiagnostics.Children[new YamlScalarNode("id")]).Value);
        var prepareCommand = ((YamlScalarNode)prepareDiagnostics.Children[new YamlScalarNode("run")]).Value!;
        Assert.Contains("& ./.github/scripts/new-packed-reuse-root.ps1", prepareCommand, StringComparison.Ordinal);
        Assert.Contains("Add-Content -LiteralPath $env:GITHUB_OUTPUT -Value \"path=$root\"", prepareCommand, StringComparison.Ordinal);
        var collectorEnvironment = (YamlMappingNode)runCoverage.Children[new YamlScalarNode("env")];
        const string diagnosticsPath = "${{ steps.packed-reuse-diagnostics.outputs.path }}";
        Assert.Equal(diagnosticsPath,
            ((YamlScalarNode)collectorEnvironment.Children[new YamlScalarNode("APPSURFACE_PACKED_JOURNEY_DIAGNOSTICS")]).Value);

        var uploadDiagnostics = Assert.Single(steps.Children.OfType<YamlMappingNode>(), step =>
            ((YamlScalarNode)step.Children[new YamlScalarNode("name")]).Value == "Upload coverage security diagnostics");
        Assert.Equal("${{ always() }}", ((YamlScalarNode)uploadDiagnostics.Children[new YamlScalarNode("if")]).Value);
        Assert.Equal("actions/upload-artifact@043fb46d1a93c77aae656e7c1c64a875d1fc6a0a", ((YamlScalarNode)uploadDiagnostics.Children[new YamlScalarNode("uses")]).Value);
        var uploadWith = (YamlMappingNode)uploadDiagnostics.Children[new YamlScalarNode("with")];
        Assert.Equal("coverage-security-diagnostics-${{ matrix.os }}", ((YamlScalarNode)uploadWith.Children[new YamlScalarNode("name")]).Value);
        Assert.Equal(new[]
        {
            "${{ runner.temp }}/coverage-native-results",
            "${{ runner.temp }}/packed-reuse-journey-feed/pack-logs/pack-*.log"
        }, ((YamlScalarNode)uploadWith.Children[new YamlScalarNode("path")]).Value!
            .Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.Equal("warn", ((YamlScalarNode)uploadWith.Children[new YamlScalarNode("if-no-files-found")]).Value);
        Assert.Equal("7", ((YamlScalarNode)uploadWith.Children[new YamlScalarNode("retention-days")]).Value);
        var uploadPacked = Assert.Single(steps.Children.OfType<YamlMappingNode>(), step =>
            ((YamlScalarNode)step.Children[new YamlScalarNode("name")]).Value == "Upload packed reuse journey diagnostics");
        Assert.Equal("${{ always() && steps.packed-reuse-diagnostics.outputs.path != '' }}",
            ((YamlScalarNode)uploadPacked.Children[new YamlScalarNode("if")]).Value);
        var packedWith = (YamlMappingNode)uploadPacked.Children[new YamlScalarNode("with")];
        Assert.Equal(new[]
        {
            diagnosticsPath + "/**/pack-*.log",
            diagnosticsPath + "/**/source.log",
            diagnosticsPath + "/**/proof/proof.json",
            diagnosticsPath + "/**/proof/*.log",
            diagnosticsPath + "/**/proof/packed-progress.jsonl",
            diagnosticsPath + "/**/fixture-progress.jsonl"
        }, ((YamlScalarNode)packedWith.Children[new YamlScalarNode("path")]).Value!
            .Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.Equal("7", ((YamlScalarNode)packedWith.Children[new YamlScalarNode("retention-days")]).Value);
        Assert.Contains(
            """
                  - name: Prepare generated docs stylesheet for coverage security tests
                    shell: pwsh
                    run: |
                      $docsStylesheet = "Web/ForgeTrust.AppSurface.Docs/wwwroot/css/site.gen.css"
                      New-Item -ItemType Directory -Force -Path (Split-Path -Parent $docsStylesheet)
                      Set-Content -NoNewline -Path $docsStylesheet -Value ""
            """,
            workflow,
            StringComparison.Ordinal);
        Assert.Matches(
            "(?s)'--configuration', 'Release', '--no-restore'.*'--test-argument', '/p:TailwindEnabled=false'.*'--test-argument', '--filter'",
            workflow);
        Assert.DoesNotContain("TailwindRuntimeBinaryResolutionEnabled", workflow, StringComparison.Ordinal);
    }

    [Fact]
    public void CoverageEfficiencyWorkflow_ShouldCaptureCompleteReadOnlyEvidenceWithoutChangingPrValidation()
    {
        var workflow = ReadRepositoryFile(".github", "workflows", "coverage-efficiency.yml").ReplaceLineEndings("\n");
        var yaml = new YamlStream();
        using var reader = new StringReader(workflow);
        yaml.Load(reader);

        Assert.Contains("name: Coverage Efficiency Evidence", workflow, StringComparison.Ordinal);
        Assert.Single(yaml.Documents);
        var root = (YamlMappingNode)yaml.Documents.Single().RootNode;
        var jobs = (YamlMappingNode)root.Children[new YamlScalarNode("jobs")];
        var captureEvidence = (YamlMappingNode)jobs.Children[new YamlScalarNode("capture-evidence")];
        Assert.Equal(
            "github.ref == format('refs/heads/{0}', github.event.repository.default_branch)",
            ((YamlScalarNode)captureEvidence.Children[new YamlScalarNode("if")]).Value);
        Assert.Contains("workflow_dispatch:", workflow, StringComparison.Ordinal);
        Assert.Contains("cache-state:", workflow, StringComparison.Ordinal);
        Assert.Contains("inputs['cache-state']", workflow, StringComparison.Ordinal);
        Assert.Contains("type: choice", workflow, StringComparison.Ordinal);
        Assert.Contains("- cold", workflow, StringComparison.Ordinal);
        Assert.Contains("- warm", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("pull_request:", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("push:", workflow, StringComparison.Ordinal);
        Assert.Contains("permissions:\n  contents: read", workflow, StringComparison.Ordinal);
        Assert.Contains("persist-credentials: false", workflow, StringComparison.Ordinal);
        Assert.Contains("Require a trusted evidence ref", workflow, StringComparison.Ordinal);
        Assert.Contains("refs/heads/$DEFAULT_BRANCH", workflow, StringComparison.Ordinal);
        Assert.Contains("BUILD_CONFIGURATION: Release", workflow, StringComparison.Ordinal);
        Assert.Contains("BUILD_NO_RESTORE: true", workflow, StringComparison.Ordinal);
        Assert.Contains("COVERAGE_PARALLELISM: 2", workflow, StringComparison.Ordinal);
        Assert.Contains("COVERAGE_GATE_DIFF_BASE: ''", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("COVERAGE_REQUIRE_NON_SANDBOX: false", workflow, StringComparison.Ordinal);
        Assert.Contains("Setup .NET SDK", workflow, StringComparison.Ordinal);
        Assert.Contains("cache: false", workflow, StringComparison.Ordinal);
        Assert.Contains("Restore NuGet packages for declared comparison state", workflow, StringComparison.Ordinal);
        Assert.Contains("path: ${{ github.workspace }}/.nuget/packages", workflow, StringComparison.Ordinal);
        Assert.Contains("key: dotnet-cache-${{ runner.os }}-${{ hashFiles('**/packages.lock.json', '**/packages.*.lock.json') }}", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("NPM_CONFIG_STORE_DIR: ${{ runner.temp }}/coverage-efficiency-pnpm-store", workflow, StringComparison.Ordinal);
        Assert.Contains("Configure pnpm evidence store", workflow, StringComparison.Ordinal);
        Assert.Contains("NPM_CONFIG_STORE_DIR=$RUNNER_TEMP/coverage-efficiency-pnpm-store", workflow, StringComparison.Ordinal);
        Assert.Contains("package-manager-cache: false", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("cache: pnpm", workflow, StringComparison.Ordinal);
        var steps = (YamlSequenceNode)captureEvidence.Children[new YamlScalarNode("steps")];
        foreach (var stepName in new[]
        {
            "Restore NuGet packages for declared comparison state",
            "Restore pnpm store for declared comparison state",
        })
        {
            var restoreStep = Assert.Single(steps.Children.OfType<YamlMappingNode>(), step =>
                ((YamlScalarNode)step.Children[new YamlScalarNode("name")]).Value == stepName);
            Assert.Matches(
                "^actions/cache/restore@[0-9a-f]{40}$",
                ((YamlScalarNode)restoreStep.Children[new YamlScalarNode("uses")]).Value!);
        }
        Assert.Contains("Compute pnpm cache key", workflow, StringComparison.Ordinal);
        Assert.Contains("PNPM_LOCK_HASH: ${{ hashFiles('Web/pnpm-lock.yaml') }}", workflow, StringComparison.Ordinal);
        Assert.Contains("node-cache-${RUNNER_OS}-$(node -p 'process.arch')-pnpm-${PNPM_LOCK_HASH}", workflow, StringComparison.Ordinal);
        Assert.Contains("key: ${{ steps.pnpm-cache-key.outputs.key }}", workflow, StringComparison.Ordinal);
        Assert.Contains("runner_temp_path=\"$(realpath -m \"$RUNNER_TEMP\")\"", workflow, StringComparison.Ordinal);
        Assert.Contains("pnpm_store_root=\"$(realpath -m \"$NPM_CONFIG_STORE_DIR\")\"", workflow, StringComparison.Ordinal);
        Assert.Contains("resolved_pnpm_store_path=\"$(realpath -m \"$(pnpm store path)\")\"", workflow, StringComparison.Ordinal);
        Assert.Contains("Refusing to clear a pnpm store redirected outside", workflow, StringComparison.Ordinal);
        Assert.Contains("rm -rf -- \"$pnpm_store_root\"", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("rm -rf -- \"$pnpm_store_path\"", workflow, StringComparison.Ordinal);
        Assert.Contains("time.monotonic_ns()", workflow, StringComparison.Ordinal);
        Assert.Contains("docker version > \"$evidence_root/docker-version.txt\"", workflow, StringComparison.Ordinal);
        Assert.Contains("PostgreSqlTestContainerImage.cs", workflow, StringComparison.Ordinal);
        Assert.Contains("Directory.Packages.props", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("postgresql_image=\"postgres:", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("playwright_package_version=\"1.60.0\"", workflow, StringComparison.Ordinal);
        Assert.Contains("docker image inspect \"$postgresql_image\"", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("docker-version.txt\" 2>&1 || true", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("postgresql-image.json\" 2>&1 || true", workflow, StringComparison.Ordinal);
        Assert.Contains("coverage-exit-code=$coverage_exit_code", workflow, StringComparison.Ordinal);
        Assert.Contains("runtime-capture-exit-code=$runtime_capture_exit_code", workflow, StringComparison.Ordinal);
        Assert.Contains("CACHE_STATE: ${{ inputs['cache-state'] }}", workflow, StringComparison.Ordinal);
        Assert.Contains("--arg cache_state \"$CACHE_STATE\"", workflow, StringComparison.Ordinal);
        Assert.Contains("echo \"| Cache state | \\`$CACHE_STATE\\` |\"", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("--arg cache_state \"${{ inputs['cache-state'] }}\"", workflow, StringComparison.Ordinal);
        Assert.Contains("coverage_exit_code_value=\"${COVERAGE_EXIT_CODE:--1}\"", workflow, StringComparison.Ordinal);
        Assert.Contains("runtime_capture_exit_code_value=\"${RUNTIME_CAPTURE_EXIT_CODE:--1}\"", workflow, StringComparison.Ordinal);
        Assert.Contains("resolved-serial-set.error.log", workflow, StringComparison.Ordinal);
        Assert.Contains("Actual serial-set derivation failed", workflow, StringComparison.Ordinal);
        Assert.Contains("run: exit \"${COVERAGE_EXIT_CODE:--1}\"", workflow, StringComparison.Ordinal);
        Assert.Contains("run: exit \"${RUNTIME_CAPTURE_EXIT_CODE:--1}\"", workflow, StringComparison.Ordinal);
        Assert.Contains("chromium-executable-unavailable", workflow, StringComparison.Ordinal);
        Assert.Contains("-name chrome -o -name chrome-headless-shell", workflow, StringComparison.Ordinal);
        Assert.Contains("Missing managed JUnit log", workflow, StringComparison.Ordinal);
        Assert.Contains("Missing managed JUnit log path.", workflow, StringComparison.Ordinal);
        Assert.Contains("Missing project test log path.", workflow, StringComparison.Ordinal);
        Assert.Contains("(.coverageCleanupLog // \"-\")", workflow, StringComparison.Ordinal);
        Assert.Contains("Timings evidence could not be read for per-project validation.", workflow, StringComparison.Ordinal);
        Assert.Contains("Fail incomplete runtime evidence capture", workflow, StringComparison.Ordinal);
        Assert.Contains("environment-manifest.json", workflow, StringComparison.Ordinal);
        Assert.Contains("dotnetSdkVersion", workflow, StringComparison.Ordinal);
        Assert.Contains("dockerServerVersion", workflow, StringComparison.Ordinal);
        Assert.Contains("postgresqlImage", workflow, StringComparison.Ordinal);
        Assert.Contains("playwrightPackageVersion", workflow, StringComparison.Ordinal);
        Assert.Contains("evidence-completeness.json", workflow, StringComparison.Ordinal);
        Assert.Contains("timings.json", workflow, StringComparison.Ordinal);
        Assert.Contains("resolved-serial-set.json", workflow, StringComparison.Ordinal);
        Assert.Contains("precedingParallelBatch", workflow, StringComparison.Ordinal);
        Assert.Contains("barrierCriticalPathRationale", workflow, StringComparison.Ordinal);
        Assert.Contains("junit-coverage-*.xml", workflow, StringComparison.Ordinal);
        Assert.Contains("slow-test-diagnostics.json", workflow, StringComparison.Ordinal);
        Assert.Contains("coverage-normalization.log", workflow, StringComparison.Ordinal);
        Assert.Contains("max_artifact_file_bytes", workflow, StringComparison.Ordinal);
        Assert.Contains("Refusing symlinked evidence source", workflow, StringComparison.Ordinal);
        Assert.Contains("find \"$coverage_root\" -maxdepth 1 -type f -name 'junit-coverage-*.xml'", workflow, StringComparison.Ordinal);
        Assert.Contains("find \"$coverage_root/projects\" -type f", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("shopt -s globstar", workflow, StringComparison.Ordinal);
        Assert.Contains("coverage-efficiency-evidence", workflow, StringComparison.Ordinal);
        Assert.Contains("path: ${{ runner.temp }}/coverage-efficiency-evidence", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("path: TestResults/coverage-merged", workflow, StringComparison.Ordinal);
        Assert.Contains("if-no-files-found: error", workflow, StringComparison.Ordinal);
        Assert.Contains("retention-days: 14", workflow, StringComparison.Ordinal);
        Assert.Contains("coverageStep", workflow, StringComparison.Ordinal);
        Assert.Contains("durationSeconds", workflow, StringComparison.Ordinal);
        Assert.Contains("Fail unsuccessful coverage capture", workflow, StringComparison.Ordinal);
    }

    [Fact]
    public void CoverageEfficiencyEvidenceTemplates_ShouldDocumentScopeInventoryAndCeilingContract()
    {
        var scope = ReadRepositoryFile("artifacts", "issue-728-test-efficiency", "scope-and-baseline.md");
        var inventory = ReadRepositoryFile("artifacts", "issue-728-test-efficiency", "candidate-inventory.md");
        var results = ReadRepositoryFile("artifacts", "issue-728-test-efficiency", "results.md");

        Assert.Contains("High-resolution monotonic duration", scope, StringComparison.Ordinal);
        Assert.Contains("actual serial set is authoritative", scope, StringComparison.Ordinal);
        Assert.Contains("401 seconds", scope, StringComparison.Ordinal);
        Assert.Contains("relative spread", scope, StringComparison.Ordinal);
        Assert.Contains("manual workflow runs", scope, StringComparison.Ordinal);
        Assert.Contains("with the wrapper's non-sandbox guard enabled", scope, StringComparison.Ordinal);
        Assert.Contains("screening-only, never CI or issue-claim evidence", scope, StringComparison.Ordinal);
        Assert.Contains("Testcontainers and externally configured paths separately", inventory, StringComparison.Ordinal);
        Assert.Contains("aggregate failures only after every cleanup attempt", inventory, StringComparison.Ordinal);
        Assert.Contains("high-resolution monotonic coverage-wrapper duration", results, StringComparison.Ordinal);
        Assert.Contains("at least 15% and at least five seconds", results, StringComparison.Ordinal);
        Assert.Contains("2027-02-11", results, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CoverageEfficiencyCapture_ShouldPreserveCoverageFailureWhenDockerEvidenceFails()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var captureScript = ExtractWorkflowRunScript("Capture coverage efficiency evidence");
        using var workspace = TemporaryDirectory.Create("appsurface-coverage-efficiency-capture-");
        var binDirectory = Path.Join(workspace.Path, "bin");
        var evidenceRoot = Path.Join(workspace.Path, "evidence");
        var outputPath = Path.Join(workspace.Path, "github-output");
        Directory.CreateDirectory(binDirectory);

        await WriteExecutableAsync(
            Path.Join(workspace.Path, "scripts", "coverage-solution.sh"),
            "#!/usr/bin/env bash\nprintf '%*s\\n' 131072 '' | tr ' ' x\nexit 47\n");
        await WriteExecutableAsync(Path.Join(binDirectory, "docker"), "#!/usr/bin/env bash\nprintf '%s\\n' 'Docker unavailable' >&2\nexit 1\n");
        await WriteExecutableAsync(Path.Join(binDirectory, "dotnet"), "#!/usr/bin/env bash\nif [[ \"$1\" == \"--version\" ]]; then echo 10.0.100; exit 0; fi\necho '.NET SDK information'\n");
        await WriteExecutableAsync(Path.Join(binDirectory, "pnpm"), "#!/usr/bin/env bash\necho 11.1.3\n");
        await WriteExecutableAsync(Path.Join(binDirectory, "node"), "#!/usr/bin/env bash\necho v24.0.0\n");

        var scriptPath = Path.Join(workspace.Path, "capture.sh");
        await File.WriteAllTextAsync(scriptPath, captureScript);
        var postgreSqlImageSource = Path.Join(
            workspace.Path,
            "Durable",
            "ForgeTrust.AppSurface.Durable.PostgreSql.Tests",
            "PostgreSqlTestContainerImage.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(postgreSqlImageSource)!);
        await File.WriteAllTextAsync(
            postgreSqlImageSource,
            "internal static class PostgreSqlTestContainerImage { internal const string Reference = \"postgres:17.5@test\"; }\n");
        await File.WriteAllTextAsync(
            Path.Join(workspace.Path, "Directory.Packages.props"),
            "<Project><ItemGroup><PackageVersion Include=\"Microsoft.Playwright\" Version=\"1.60.0\" /></ItemGroup></Project>\n");

        var startInfo = new ProcessStartInfo("bash")
        {
            WorkingDirectory = workspace.Path,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        startInfo.ArgumentList.Add(scriptPath);
        startInfo.Environment["PATH"] = string.Concat(binDirectory, Path.PathSeparator, Environment.GetEnvironmentVariable("PATH"));
        startInfo.Environment["RUNNER_TEMP"] = evidenceRoot;
        startInfo.Environment["GITHUB_OUTPUT"] = outputPath;
        startInfo.Environment["GITHUB_SERVER_URL"] = "https://github.com";
        startInfo.Environment["GITHUB_REPOSITORY"] = "forge-trust/AppSurface";
        startInfo.Environment["GITHUB_RUN_ID"] = "123";
        startInfo.Environment["GITHUB_SHA"] = "abc123";
        startInfo.Environment["GITHUB_REF"] = "refs/heads/test";
        startInfo.Environment["RUNNER_OS"] = "Linux";
        startInfo.Environment["RUNNER_ARCH"] = "X64";
        startInfo.Environment["RUNNER_NAME"] = "test-runner";
        startInfo.Environment["CACHE_STATE"] = "warm";

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start capture script.");
        var standardOutputTask = process.StandardOutput.ReadToEndAsync();
        var standardErrorTask = process.StandardError.ReadToEndAsync();
        await Task.WhenAll(process.WaitForExitAsync(), standardOutputTask, standardErrorTask);

        Assert.True(process.ExitCode == 0, await standardErrorTask);
        Assert.True((await standardOutputTask).Length >= 131072);
        Assert.Contains("coverage-exit-code=47", await File.ReadAllTextAsync(outputPath), StringComparison.Ordinal);
        Assert.Contains("runtime-capture-exit-code=1", await File.ReadAllTextAsync(outputPath), StringComparison.Ordinal);

        var manifest = await File.ReadAllTextAsync(Path.Join(evidenceRoot, "coverage-efficiency-evidence", "environment-manifest.json"));
        Assert.Contains("\"exitCode\": 47", manifest, StringComparison.Ordinal);
        Assert.Contains("\"captureExitCode\": 1", manifest, StringComparison.Ordinal);
        Assert.Contains(
            "Docker unavailable",
            await File.ReadAllTextAsync(Path.Join(evidenceRoot, "coverage-efficiency-evidence", "docker-version.txt")),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task CoverageEfficiencyAssembly_ShouldWriteCompletenessAndRejectMissingSuccessfulCoverageEvidence()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var assemblyScript = ExtractWorkflowRunScript("Assemble coverage efficiency evidence");
        using var workspace = TemporaryDirectory.Create("appsurface-coverage-efficiency-assembly-");
        var runnerTemp = Path.Join(workspace.Path, "runner-temp");
        var evidenceRoot = Path.Join(runnerTemp, "coverage-efficiency-evidence");
        Directory.CreateDirectory(evidenceRoot);

        foreach (var fileName in new[]
                 {
                     "environment-manifest.json",
                     "dotnet-info.txt",
                     "docker-version.txt",
                     "postgresql-image.json",
                     "pnpm-version.txt",
                     "node-version.txt",
                     "playwright-browser-inventory.txt",
                 })
        {
            await File.WriteAllTextAsync(TestPathUtils.PathUnder(evidenceRoot, fileName), "fixture evidence\n");
        }

        var scriptPath = Path.Join(workspace.Path, "assemble.sh");
        await File.WriteAllTextAsync(scriptPath, assemblyScript);

        var startInfo = new ProcessStartInfo("bash")
        {
            WorkingDirectory = workspace.Path,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        startInfo.ArgumentList.Add(scriptPath);
        startInfo.Environment["RUNNER_TEMP"] = runnerTemp;
        startInfo.Environment["COVERAGE_EXIT_CODE"] = "0";
        startInfo.Environment["RUNTIME_CAPTURE_EXIT_CODE"] = "0";

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start assembly script.");
        var standardOutputTask = process.StandardOutput.ReadToEndAsync();
        var standardErrorTask = process.StandardError.ReadToEndAsync();
        await Task.WhenAll(process.WaitForExitAsync(), standardOutputTask, standardErrorTask);

        Assert.NotEqual(0, process.ExitCode);
        var standardError = await standardErrorTask;

        var completenessPath = Path.Join(evidenceRoot, "evidence-completeness.json");
        Assert.True(File.Exists(completenessPath), standardError);
        var completeness = await File.ReadAllTextAsync(completenessPath);
        Assert.Contains("\"captureStatus\": \"failed\"", completeness, StringComparison.Ordinal);
        Assert.Contains("\"artifactContractComplete\": false", completeness, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CoverageEfficiencyAssembly_ShouldWriteNumericFailureDefaultsWhenCaptureOutputsAreMissing()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var assemblyScript = ExtractWorkflowRunScript("Assemble coverage efficiency evidence");
        using var workspace = TemporaryDirectory.Create("appsurface-coverage-efficiency-assembly-defaults-");
        var runnerTemp = Path.Join(workspace.Path, "runner-temp");
        var evidenceRoot = Path.Join(runnerTemp, "coverage-efficiency-evidence");
        Directory.CreateDirectory(evidenceRoot);

        foreach (var fileName in new[]
                 {
                     "environment-manifest.json",
                     "dotnet-info.txt",
                     "docker-version.txt",
                     "postgresql-image.json",
                     "pnpm-version.txt",
                     "node-version.txt",
                     "playwright-browser-inventory.txt",
                 })
        {
            await File.WriteAllTextAsync(TestPathUtils.PathUnder(evidenceRoot, fileName), "fixture evidence\n");
        }

        var scriptPath = Path.Join(workspace.Path, "assemble.sh");
        await File.WriteAllTextAsync(scriptPath, assemblyScript);

        var startInfo = new ProcessStartInfo("bash")
        {
            WorkingDirectory = workspace.Path,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        startInfo.ArgumentList.Add(scriptPath);
        startInfo.Environment["RUNNER_TEMP"] = runnerTemp;

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start assembly script.");
        var standardOutputTask = process.StandardOutput.ReadToEndAsync();
        var standardErrorTask = process.StandardError.ReadToEndAsync();
        await Task.WhenAll(process.WaitForExitAsync(), standardOutputTask, standardErrorTask);

        var standardError = await standardErrorTask;
        Assert.True(process.ExitCode == 0, standardError);

        var completeness = await File.ReadAllTextAsync(Path.Join(evidenceRoot, "evidence-completeness.json"));
        Assert.Contains("\"captureStatus\": \"failed\"", completeness, StringComparison.Ordinal);
        Assert.Contains("\"coverageExitCode\": -1", completeness, StringComparison.Ordinal);
        Assert.Contains("\"runtimeCaptureExitCode\": -1", completeness, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CoverageEfficiencyAssembly_ShouldEmitCompleteManifestForValidSuccessfulCoverageEvidence()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var assemblyScript = ExtractWorkflowRunScript("Assemble coverage efficiency evidence");
        using var workspace = TemporaryDirectory.Create("appsurface-coverage-efficiency-assembly-success-");
        var runnerTemp = Path.Join(workspace.Path, "runner-temp");
        var evidenceRoot = Path.Join(runnerTemp, "coverage-efficiency-evidence");
        Directory.CreateDirectory(evidenceRoot);

        foreach (var fileName in new[]
                 {
                     "environment-manifest.json",
                     "dotnet-info.txt",
                     "docker-version.txt",
                     "postgresql-image.json",
                     "pnpm-version.txt",
                     "node-version.txt",
                     "playwright-browser-inventory.txt",
                 })
        {
            await File.WriteAllTextAsync(TestPathUtils.PathUnder(evidenceRoot, fileName), "fixture evidence\n");
        }

        var coverageRoot = Path.Join(workspace.Path, "TestResults", "coverage-merged");
        Directory.CreateDirectory(Path.Join(coverageRoot, "projects", "first-exclusive"));
        Directory.CreateDirectory(Path.Join(coverageRoot, "projects", "second-exclusive"));
        await File.WriteAllTextAsync(
            Path.Join(coverageRoot, "timings.json"),
            """
            {
              "schedule": { "strategy": "fixture" },
              "projects": [
                {
                  "project": "SecondExclusive.Tests.csproj",
                  "originalIndex": 4,
                  "executionIndex": 4,
                  "exclusive": true,
                  "scheduleReason": "fixture",
                  "executionStatus": "completed",
                  "log": "projects/second-exclusive/dotnet-test.log",
                  "coverageCleanupLog": null,
                  "testResults": [ { "format": "junit", "path": "junit-coverage-second-exclusive.xml" } ]
                },
                {
                  "project": "ParallelBeforeFirst.Tests.csproj",
                  "originalIndex": 0,
                  "executionIndex": 0,
                  "exclusive": false,
                  "scheduleReason": "fixture"
                },
                {
                  "project": "FirstExclusive.Tests.csproj",
                  "originalIndex": 1,
                  "executionIndex": 1,
                  "exclusive": true,
                  "scheduleReason": "fixture",
                  "executionStatus": "completed",
                  "log": "projects/first-exclusive/dotnet-test.log",
                  "coverageCleanupLog": null,
                  "testResults": [ { "format": "junit", "path": "junit-coverage-first-exclusive.xml" } ]
                },
                {
                  "project": "ParallelBetweenBarriers.Tests.csproj",
                  "originalIndex": 2,
                  "executionIndex": 2,
                  "exclusive": false,
                  "scheduleReason": "fixture"
                },
                {
                  "project": "ParallelAfterFirst.Tests.csproj",
                  "originalIndex": 3,
                  "executionIndex": 3,
                  "exclusive": false,
                  "scheduleReason": "fixture"
                }
              ]
            }
            """);
        foreach (var fileName in new[]
                 {
                     "slow-test-diagnostics.md",
                     "slow-test-diagnostics.json",
                     "coverage.cobertura.xml",
                     "summary.txt",
                     "coverage-gate.json",
                     "coverage-gate.md",
                     "junit-coverage-first-exclusive.xml",
                     "junit-coverage-second-exclusive.xml",
                 })
        {
            await File.WriteAllTextAsync(TestPathUtils.PathUnder(coverageRoot, fileName), "fixture coverage output\n");
        }
        await File.WriteAllTextAsync(Path.Join(coverageRoot, "projects", "first-exclusive", "dotnet-test.log"), "fixture test log\n");
        await File.WriteAllTextAsync(Path.Join(coverageRoot, "projects", "second-exclusive", "dotnet-test.log"), "fixture test log\n");

        var scriptPath = Path.Join(workspace.Path, "assemble.sh");
        await File.WriteAllTextAsync(scriptPath, assemblyScript);

        var startInfo = new ProcessStartInfo("bash")
        {
            WorkingDirectory = workspace.Path,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        startInfo.ArgumentList.Add(scriptPath);
        startInfo.Environment["RUNNER_TEMP"] = runnerTemp;
        startInfo.Environment["COVERAGE_EXIT_CODE"] = "0";
        startInfo.Environment["RUNTIME_CAPTURE_EXIT_CODE"] = "0";

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start assembly script.");
        var standardOutputTask = process.StandardOutput.ReadToEndAsync();
        var standardErrorTask = process.StandardError.ReadToEndAsync();
        await Task.WhenAll(process.WaitForExitAsync(), standardOutputTask, standardErrorTask);

        var standardError = await standardErrorTask;
        Assert.True(process.ExitCode == 0, standardError);
        Assert.True(string.IsNullOrWhiteSpace(standardError), standardError);

        var completeness = await File.ReadAllTextAsync(Path.Join(evidenceRoot, "evidence-completeness.json"));
        Assert.Contains("\"captureStatus\": \"complete\"", completeness, StringComparison.Ordinal);
        Assert.Contains("\"artifactContractComplete\": true", completeness, StringComparison.Ordinal);
        using var serialSet = JsonDocument.Parse(
            await File.ReadAllTextAsync(Path.Join(evidenceRoot, "coverage-output", "resolved-serial-set.json")));
        var actualSerialSet = serialSet.RootElement.GetProperty("actualSerialSet");
        Assert.Equal(2, actualSerialSet.GetArrayLength());
        Assert.Equal("FirstExclusive.Tests.csproj", actualSerialSet[0].GetProperty("project").GetString());
        Assert.Equal(
            ["ParallelBeforeFirst.Tests.csproj"],
            actualSerialSet[0].GetProperty("precedingParallelBatch").EnumerateArray().Select(project => project.GetString()));
        Assert.Equal("SecondExclusive.Tests.csproj", actualSerialSet[1].GetProperty("project").GetString());
        Assert.Equal(
            ["ParallelBetweenBarriers.Tests.csproj", "ParallelAfterFirst.Tests.csproj"],
            actualSerialSet[1].GetProperty("precedingParallelBatch").EnumerateArray().Select(project => project.GetString()));
    }

    [Fact]
    public async Task CoverageEfficiencyAssembly_ShouldPreserveSerialSetDerivationDiagnostics()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var assemblyScript = ExtractWorkflowRunScript("Assemble coverage efficiency evidence");
        using var workspace = TemporaryDirectory.Create("appsurface-coverage-efficiency-assembly-diagnostics-");
        var runnerTemp = Path.Join(workspace.Path, "runner-temp");
        var evidenceRoot = Path.Join(runnerTemp, "coverage-efficiency-evidence");
        var coverageRoot = Path.Join(workspace.Path, "TestResults", "coverage-merged");
        Directory.CreateDirectory(evidenceRoot);
        Directory.CreateDirectory(coverageRoot);

        foreach (var fileName in new[]
                 {
                     "environment-manifest.json",
                     "dotnet-info.txt",
                     "docker-version.txt",
                     "postgresql-image.json",
                     "pnpm-version.txt",
                     "node-version.txt",
                     "playwright-browser-inventory.txt",
                 })
        {
            await File.WriteAllTextAsync(TestPathUtils.PathUnder(evidenceRoot, fileName), "fixture evidence\n");
        }

        await File.WriteAllTextAsync(Path.Join(coverageRoot, "timings.json"), "{");

        var scriptPath = Path.Join(workspace.Path, "assemble.sh");
        await File.WriteAllTextAsync(scriptPath, assemblyScript);

        var startInfo = new ProcessStartInfo("bash")
        {
            WorkingDirectory = workspace.Path,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        startInfo.ArgumentList.Add(scriptPath);
        startInfo.Environment["RUNNER_TEMP"] = runnerTemp;
        startInfo.Environment["COVERAGE_EXIT_CODE"] = "0";
        startInfo.Environment["RUNTIME_CAPTURE_EXIT_CODE"] = "0";

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start assembly script.");
        var standardOutputTask = process.StandardOutput.ReadToEndAsync();
        var standardErrorTask = process.StandardError.ReadToEndAsync();
        await Task.WhenAll(process.WaitForExitAsync(), standardOutputTask, standardErrorTask);

        Assert.NotEqual(0, process.ExitCode);
        var outputRoot = Path.Join(evidenceRoot, "coverage-output");
        var diagnostic = await File.ReadAllTextAsync(Path.Join(outputRoot, "resolved-serial-set.error.log"));
        Assert.Contains("parse error", diagnostic, StringComparison.OrdinalIgnoreCase);
        var completeness = await File.ReadAllTextAsync(Path.Join(evidenceRoot, "evidence-completeness.json"));
        Assert.Contains("Actual serial-set derivation failed", completeness, StringComparison.Ordinal);
    }

    [Fact]
    public void RazorWireCoverageProofSources_ShouldContainExistingProductionSources()
    {
        Assert.True(RazorWireCoverageProofSources.All.Count >= 2);

        foreach (var source in RazorWireCoverageProofSources.All)
        {
            Assert.True(File.Exists(FindRepositoryFile(source.Split('/'))), $"Expected RazorWire proof source '{source}' to exist.");
        }
    }

    [Fact]
    public void RazorWireCoverageProofSources_ShouldSelectConfiguredCoveredSourceInPreferenceOrder()
    {
        var secondSource = RazorWireCoverageProofSources.All[1];

        Assert.Equal(
            secondSource,
            RazorWireCoverageProofSources.SelectCoveredSource([secondSource.Replace('/', '\\')]));
        Assert.Equal(
            RazorWireCoverageProofSources.All[0],
            RazorWireCoverageProofSources.SelectCoveredSource([secondSource, RazorWireCoverageProofSources.All[0]]));
    }

    [Fact]
    public void RazorWireCoverageProofSources_ShouldRejectWhenNoConfiguredSourceIsCovered()
    {
        var exception = Assert.Throws<InvalidOperationException>(
            () => RazorWireCoverageProofSources.SelectCoveredSource(["Web/Unrelated/NotCovered.cs"]));

        Assert.Equal(
            $"Merged Cobertura did not contain a maintained RazorWire proof source. Expected one of: {string.Join(", ", RazorWireCoverageProofSources.All)}.",
            exception.Message);
    }

    [Fact]
    public void LegacyCoverageRunnerSources_ShouldNotExist()
    {
        var repositoryRoot = Path.GetDirectoryName(FindRepositoryFile("ForgeTrust.AppSurface.slnx"))!;

        Assert.False(File.Exists(Path.Join(repositoryRoot, "tools", "ForgeTrust.AppSurface.CoverageRunner", "ForgeTrust.AppSurface.CoverageRunner.csproj")));
        Assert.False(File.Exists(Path.Join(repositoryRoot, "tools", "ForgeTrust.AppSurface.CoverageRunner", "Program.cs")));
        Assert.False(File.Exists(Path.Join(repositoryRoot, "tools", "ForgeTrust.AppSurface.CoverageRunner.Tests", "ForgeTrust.AppSurface.CoverageRunner.Tests.csproj")));
        Assert.False(File.Exists(Path.Join(repositoryRoot, "tools", "ForgeTrust.AppSurface.CoverageRunner.Tests", "CoverageRunnerApplicationTests.cs")));
    }

    [Theory]
    [InlineData("origin/main", true)]
    [InlineData("", false)]
    public async Task Script_ShouldForwardPatchGateArgumentsOnlyWhenDiffBaseIsNonEmpty(string diffBase, bool expectsPatchGate)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var result = await RunScriptAsync([], "COVERAGE_GATE_DIFF_BASE", diffBase, dotnetExitCode: 0);

        Assert.Equal(0, result.ExitCode);
        var invocations = result.DotnetInvocations;
        Assert.Equal(2, invocations.Split('\n', StringSplitOptions.RemoveEmptyEntries).Count(argument => argument == "coverage"));
        Assert.Contains("run", invocations, StringComparison.Ordinal);
        Assert.Contains("gate", invocations, StringComparison.Ordinal);

        if (expectsPatchGate)
        {
            Assert.Contains("--diff-base\norigin/main\n--min-patch-line\n95\n--min-patch-branch\n85\n--patch-line-mode\ncodecov", invocations, StringComparison.Ordinal);
        }
        else
        {
            Assert.DoesNotContain("--diff-base", invocations, StringComparison.Ordinal);
            Assert.DoesNotContain("--min-patch-line", invocations, StringComparison.Ordinal);
            Assert.DoesNotContain("--min-patch-branch", invocations, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Script_ShouldForwardCompletedTestProgressWithoutWeakeningTheWatchdog()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var result = await RunScriptAsync([], null, null, dotnetExitCode: 0);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("--logger\nconsole;verbosity=normal\n", result.DotnetInvocations, StringComparison.Ordinal);
        Assert.DoesNotContain("--watchdog", result.DotnetInvocations, StringComparison.Ordinal);
        Assert.DoesNotContain("--no-progress-timeout", result.DotnetInvocations, StringComparison.Ordinal);
        Assert.DoesNotContain("--heartbeat-interval", result.DotnetInvocations, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Script_ShouldDefaultPatchGateToOriginMainWhenDiffBaseIsUnset()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var result = await RunScriptAsync([], null, null, dotnetExitCode: 0);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains(
            "--diff-base\norigin/main\n--min-patch-line\n95\n--min-patch-branch\n85",
            result.DotnetInvocations,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task Script_ShouldForwardNoRestoreToCoverageRunWhenRequested()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var result = await RunScriptAsync([], "BUILD_NO_RESTORE", "true", dotnetExitCode: 0);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains(
            "--slow-test-diagnostics\n--no-restore",
            result.DotnetInvocations,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("false", false)]
    [InlineData("0", true)]
    [InlineData("off", true)]
    [InlineData("no", true)]
    [InlineData("False", true)]
    [InlineData("invalid", true)]
    public async Task Script_ShouldRequireNonSandboxByDefaultWithExplicitRestrictedRunEscapeHatch(
        string? requireNonSandbox,
        bool expectsRequirement)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var result = await RunScriptAsync(
            [],
            "COVERAGE_REQUIRE_NON_SANDBOX",
            requireNonSandbox,
            dotnetExitCode: 0);

        Assert.Equal(0, result.ExitCode);
        if (expectsRequirement)
        {
            Assert.Contains("--require-non-sandbox", result.DotnetInvocations, StringComparison.Ordinal);
        }
        else
        {
            Assert.DoesNotContain("--require-non-sandbox", result.DotnetInvocations, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Script_ShouldForwardResourceIntensiveSuitesAsExclusiveCoverageProjects()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var result = await RunScriptAsync([], null, null, dotnetExitCode: 0);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains(
            "--exclusive-test-project\nForgeTrust.AppSurface.Config.Tests.csproj\n--exclusive-test-project\nForgeTrust.AppSurface.Aspire.Tests.csproj\n--exclusive-test-project\nAuthAspNetCoreDevAuthExample.Tests.csproj\n--exclusive-test-project\nAuthWebRazorWireProofExample.Tests.csproj\n--exclusive-test-project\nForgeTrust.AppSurface.Durable.GoogleCloudTasks.Tests.csproj\n--exclusive-test-project\nForgeTrust.AppSurface.Durable.PostgreSql.Tests.csproj\n--exclusive-test-project\nForgeTrust.AppSurface.DurableExternalActivationExample.Tests.csproj\n--exclusive-test-project\nForgeTrust.RazorWire.Cli.Tests.csproj\n--exclusive-test-project\nForgeTrust.AppSurface.Web.Tailwind.Tests.csproj",
            result.DotnetInvocations,
            StringComparison.Ordinal);
    }

    public static IEnumerable<object[]> RetiredWrapperInputs()
    {
        yield return new object[] { "arguments", new[] { "custom.slnx", "custom-output" }, null!, null!, "appsurface coverage run --solution" };
        yield return new object[] { "--group", new[] { "--group", "web" }, null!, null!, "appsurface coverage run --test-project" };
        yield return new object[] { "--list-groups", new[] { "--list-groups" }, null!, null!, "appsurface coverage run --help" };
        yield return new object[] { "--merge-only", new[] { "--merge-only", "coverage-shards" }, null!, null!, "appsurface coverage merge --source" };
        yield return new object[] { "arguments", new[] { "--output", "custom-output" }, null!, null!, "appsurface coverage run --solution" };
        yield return new object[] { "TEST_GROUP", Array.Empty<string>(), "TEST_GROUP", "all", "appsurface coverage run --test-project" };
        yield return new object[] { "INCLUDE_FILTER", Array.Empty<string>(), "INCLUDE_FILTER", "[Sample]*", "appsurface coverage run --include" };
        yield return new object[] { "EXCLUDE_FILTER", Array.Empty<string>(), "EXCLUDE_FILTER", "[Generated]*", "appsurface coverage run --exclude" };
        yield return new object[] { "BUILD_SOLUTION", Array.Empty<string>(), "BUILD_SOLUTION", "true", "appsurface coverage run --no-build" };
    }

    private static string ReadScript()
        => ReadRepositoryFile("scripts", "coverage-solution.sh");

    private static string ReadWorkflow()
        => ReadRepositoryFile(".github", "workflows", "build.yml");

    private static string ExtractWorkflowRunScript(string stepName)
    {
        var workflow = ReadRepositoryFile(".github", "workflows", "coverage-efficiency.yml");
        var yaml = new YamlStream();
        using var reader = new StringReader(workflow);
        yaml.Load(reader);
        var root = (YamlMappingNode)yaml.Documents.Single().RootNode;
        var jobs = (YamlMappingNode)root.Children[new YamlScalarNode("jobs")];
        var captureEvidence = (YamlMappingNode)jobs.Children[new YamlScalarNode("capture-evidence")];
        var steps = (YamlSequenceNode)captureEvidence.Children[new YamlScalarNode("steps")];

        var step = steps.Children
            .OfType<YamlMappingNode>()
            .Single(candidate => string.Equals(
                ((YamlScalarNode)candidate.Children[new YamlScalarNode("name")]).Value,
                stepName,
                StringComparison.Ordinal));

        return ((YamlScalarNode)step.Children[new YamlScalarNode("run")]).Value
            ?? throw new InvalidOperationException($"Workflow step '{stepName}' has no run script.");
    }

    private static async Task WriteExecutableAsync(string path, string contents)
    {
        if (OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Executable script fixtures require Unix file permissions.");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, contents);
        File.SetUnixFileMode(
            path,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
    }

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        var startIndex = 0;
        while (true)
        {
            var index = text.IndexOf(value, startIndex, StringComparison.Ordinal);
            if (index < 0)
            {
                return count;
            }

            count++;
            startIndex = index + value.Length;
        }
    }

    private static async Task<ScriptResult> RunScriptAsync(
        IReadOnlyList<string> arguments,
        string? environmentName,
        string? environmentValue,
        int dotnetExitCode = 97)
    {
        using var workspace = TemporaryDirectory.Create("appsurface-coverage-script-");
        var scriptPath = Path.Join(workspace.Path, "scripts", "coverage-solution.sh");
        var binDirectory = Path.Join(workspace.Path, "bin");
        var dotnetInvocationMarker = Path.Join(workspace.Path, "dotnet-invoked");
        var coverageOutputDirectory = Path.Join(workspace.Path, "TestResults", "coverage-merged");
        var dotnetStub = Path.Join(binDirectory, "dotnet");

        Directory.CreateDirectory(Path.GetDirectoryName(scriptPath)!);
        Directory.CreateDirectory(binDirectory);
        await File.WriteAllTextAsync(scriptPath, ReadScript());
        var gateScriptPath = Path.Join(workspace.Path, "scripts", "coverage-gate-fanin.sh");
        await File.WriteAllTextAsync(gateScriptPath, ReadRepositoryFile("scripts", "coverage-gate-fanin.sh"));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(gateScriptPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        await File.WriteAllTextAsync(
            dotnetStub,
            "#!/usr/bin/env bash\nprintf '%s\\n' \"$@\" >> \"$DOTNET_INVOCATION_MARKER\"\nexit \"$DOTNET_STUB_EXIT_CODE\"\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                dotnetStub,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }

        var startInfo = new ProcessStartInfo("bash")
        {
            WorkingDirectory = workspace.Path,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        startInfo.ArgumentList.Add(scriptPath);
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        foreach (var retiredEnvironmentName in new[] { "TEST_GROUP", "INCLUDE_FILTER", "EXCLUDE_FILTER", "BUILD_SOLUTION" })
        {
            startInfo.Environment.Remove(retiredEnvironmentName);
        }

        startInfo.Environment.Remove("COVERAGE_GATE_DIFF_BASE");
        startInfo.Environment.Remove("COVERAGE_FANIN_NATIVE");
        startInfo.Environment.Remove("COVERAGE_DIRECTORY");
        startInfo.Environment.Remove("COVERAGE_CLI_PATH");

        startInfo.Environment["DOTNET_INVOCATION_MARKER"] = dotnetInvocationMarker;
        startInfo.Environment["DOTNET_STUB_EXIT_CODE"] = dotnetExitCode.ToString(System.Globalization.CultureInfo.InvariantCulture);
        startInfo.Environment["PATH"] = string.Concat(binDirectory, Path.PathSeparator, Environment.GetEnvironmentVariable("PATH"));
        if (environmentName is not null)
        {
            startInfo.Environment[environmentName] = environmentValue;
        }

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start bash.");
        var standardOutputTask = process.StandardOutput.ReadToEndAsync();
        var standardErrorTask = process.StandardError.ReadToEndAsync();
        await Task.WhenAll(process.WaitForExitAsync(), standardOutputTask, standardErrorTask);

        return new ScriptResult(
            process.ExitCode,
            await standardErrorTask,
            File.Exists(dotnetInvocationMarker),
            File.Exists(dotnetInvocationMarker) ? await File.ReadAllTextAsync(dotnetInvocationMarker) : string.Empty,
            Directory.Exists(coverageOutputDirectory));
    }

    private static string ReadRepositoryFile(params string[] paths)
        => File.ReadAllText(FindRepositoryFile(paths));

    private static string FindRepositoryFile(params string[] paths)
    {
        var directory = new DirectoryInfo(Directory.GetCurrentDirectory());
        while (directory is not null)
        {
            var file = Path.Join([directory.FullName, .. paths]);
            if (File.Exists(file))
            {
                return file;
            }

            directory = directory.Parent;
        }

        throw new FileNotFoundException($"Could not locate {Path.Join(paths)} from the test working directory.");
    }

    private sealed record ScriptResult(
        int ExitCode,
        string StandardError,
        bool DotnetInvoked,
        string DotnetInvocations,
        bool CoverageOutputCreated);

    private sealed class TemporaryDirectory : IDisposable
    {
        private TemporaryDirectory(string path)
        {
            Path = path;
        }

        public string Path { get; }

        public static TemporaryDirectory Create(string prefix)
        {
            var path = System.IO.Path.Join(System.IO.Path.GetTempPath(), string.Concat(prefix, Guid.NewGuid().ToString("N")));
            Directory.CreateDirectory(path);
            return new TemporaryDirectory(path);
        }

        public void Dispose()
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
    }
}
