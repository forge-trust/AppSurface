using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Aspire.Tests;

/// <summary>Checks focused job routing and proof retention under the existing native and lifecycle selectors.</summary>
public sealed partial class RepositoryEvidenceWorkflowContractTests
{
    [Theory]
    [InlineData("config-package-contract", "Run framework-neutral conformance package tests", "config-contract")]
    [InlineData("keycloak-theme-evidence", "Verify theme lifecycle contracts", "keycloak-theme")]
    public void FocusedTestJobs_UseMatchingBuildConditions(string job, string step, string suite)
    {
        var steps = BuildWorkflow["jobs"].AsMapping()[job].AsMapping()["steps"].AsSequence();
        var check = FindStep(steps, step);
        var condition = check["if"].AsScalar();
        Assert.Equal(condition, FindStep(steps, "Build validation tool")["if"].AsScalar());
        Assert.Contains("github.event_name == 'pull_request'", condition);
        Assert.Contains("requires_solution_coverage != 'true'", condition);
        if (suite == "config-contract") Assert.Contains("matrix.os == 'windows-latest'", condition);
        Assert.Contains("validate-tests --suite " + suite, check["run"].AsScalar());
    }

    [Theory]
    [InlineData("config-package-contract", "config-contract", "config-contract-evidence", "config-contract-evidence-${{ matrix.os }}")]
    [InlineData("keycloak-theme-evidence", "keycloak-theme", "keycloak-theme-test-evidence", "keycloak-theme-test-evidence")]
    [InlineData("coverage-collection", "durable-transport", "durable-transport-evidence", "durable-transport-evidence")]
    public void FocusedTestJobs_RetainTheirOwnProofOnEachAttempt(string job, string suite, string directory, string artifact)
    {
        var steps = BuildWorkflow["jobs"].AsMapping()[job].AsMapping()["steps"].AsSequence();
        var upload = FindStep(steps, "Retain " + suite + " test proof");
        Assert.Equal("${{ always() && steps." + suite + "-check.outcome != 'skipped' }}", upload["if"].AsScalar());
        Assert.Equal(TestProofAction, upload["uses"].AsScalar());
        var inputs = upload["with"].AsMapping();
        Assert.Equal("${{ runner.temp }}/" + directory, inputs["directory"].AsScalar());
        Assert.Equal(artifact + "-${{ github.run_attempt }}", inputs["name"].AsScalar());
    }

    [Fact]
    public void FocusedTestProofAction_UploadIncludesOnlyPlanManifestAndArtifacts()
    {
        var action = LoadYaml(TestPathUtils.PathUnder(RepositoryRoot, ".github", "actions", "retain-test-proof", "action.yml"));
        var runs = action["runs"].AsMapping();
        Assert.Equal("composite", runs["using"].AsScalar());
        var upload = Assert.Single(runs["steps"].AsSequence()).AsMapping();
        Assert.Equal("${{ always() }}", upload["if"].AsScalar());
        Assert.Equal("actions/upload-artifact@043fb46d1a93c77aae656e7c1c64a875d1fc6a0a", upload["uses"].AsScalar());
        var inputs = upload["with"].AsMapping();
        Assert.Equal("${{ inputs.name }}", inputs["name"].AsScalar());
        Assert.Equal("warn", inputs["if-no-files-found"].AsScalar());
        Assert.Equal("7", inputs["retention-days"].AsScalar());
        Assert.Equal(
            ["${{ inputs.directory }}/evidence-plan.json", "${{ inputs.directory }}/evidence-manifest.json", "${{ inputs.directory }}/artifacts/**"],
            inputs["path"].AsScalar().Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }
}
