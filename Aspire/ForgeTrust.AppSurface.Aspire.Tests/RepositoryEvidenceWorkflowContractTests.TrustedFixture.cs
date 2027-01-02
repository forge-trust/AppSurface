using System.Text.RegularExpressions;

namespace ForgeTrust.AppSurface.Aspire.Tests;

/// <summary>Checks who can rehearse the trusted consumer and which inputs and outputs cross the job boundary.</summary>
public sealed partial class RepositoryEvidenceWorkflowContractTests
{
    [Fact]
    public void TrustedFixtureRetainsOnlySuccessfulProtectedMainRehearsals()
    {
        var workflow = LoadWorkflow(RepositoryRoot, "trusted-evidencehost.yml");
        var triggers = workflow["on"].AsMapping();
        Assert.Equal(["pull_request", "workflow_dispatch"], triggers.Children.Keys.Select(key => key.AsScalar()).Order());
        Assert.Equal("", triggers["workflow_dispatch"].AsScalar());
        var permission = Assert.Single(workflow["permissions"].AsMapping().Children);
        Assert.Equal("contents", permission.Key.AsScalar());
        Assert.Equal("read", permission.Value.AsScalar());

        var job = Assert.Single(workflow["jobs"].AsMapping().Children).Value.AsMapping();
        Assert.Equal("github.event_name == 'pull_request' || " +
            "(github.event_name == 'workflow_dispatch' && github.repository == 'forge-trust/AppSurface' && " +
            "github.ref == 'refs/heads/main' && github.ref_protected)", Regex.Replace(job["if"].AsScalar(), @"\s+", " "));

        var steps = job["steps"].AsSequence();
        var upload = Assert.Single(steps.Select(step => step.AsMapping()), step =>
            step.Children.TryGetValue("uses", out var action) &&
            action.AsScalar().StartsWith("actions/upload-artifact@", StringComparison.Ordinal));
        Assert.Equal("github.event_name == 'workflow_dispatch'", upload["if"].AsScalar());
        var inputs = upload["with"].AsMapping();
        Assert.Equal("trusted-fixture-${{ github.run_id }}-${{ github.run_attempt }}", inputs["name"].AsScalar());
        Assert.Equal("artifacts/fixture-receipt.json", inputs["path"].AsScalar());
        Assert.Equal("error", inputs["if-no-files-found"].AsScalar());
        Assert.Equal("7", inputs["retention-days"].AsScalar());
        Assert.True(IndexOf(steps, FindStep(steps, "Exercise the compiled consumer")) < IndexOf(steps, upload));
    }

    [Fact]
    public void TrustedFixtureBuildsTheEventRevisionBeforeReadingThePinnedSubject()
    {
        var job = LoadWorkflow(RepositoryRoot, "trusted-evidencehost.yml")["jobs"].AsMapping()["fixture"].AsMapping();
        var inventory = job["env"].AsMapping();
        Assert.Matches("^[0-9a-f]{40}$", inventory["SUBJECT_REVISION"].AsScalar());
        Assert.Equal(EvidenceHostTrustedFixtureTests.AssetPath, inventory["ASSET_PATH"].AsScalar());
        Assert.Matches("^[0-9a-f]{64}$", inventory["ASSET_SHA256"].AsScalar());
        var steps = job["steps"].AsSequence();
        var tool = FindStep(steps, "Check out the consumer");
        var build = FindStep(steps, "Build before fetching the subject");
        var subject = FindStep(steps, "Check out only the fixture");
        var exercise = FindStep(steps, "Exercise the compiled consumer");
        Assert.True(IndexOf(steps, tool) < IndexOf(steps, build));
        Assert.True(IndexOf(steps, build) < IndexOf(steps, subject));
        Assert.True(IndexOf(steps, subject) < IndexOf(steps, exercise));
        Assert.Equal("tool", tool["with"].AsMapping()["path"].AsScalar());
        Assert.Equal("${{ github.sha }}", tool["with"].AsMapping()["ref"].AsScalar());
        Assert.Equal("tool", build["working-directory"].AsScalar());
        Assert.Contains("\"$GITHUB_WORKFLOW_SHA\" == \"$GITHUB_SHA\"", build["run"].AsScalar());
        Assert.Contains("--locked-mode", build["run"].AsScalar());
        Assert.Equal("subject", subject["with"].AsMapping()["path"].AsScalar());
        Assert.Equal("${{ env.SUBJECT_REVISION }}", subject["with"].AsMapping()["ref"].AsScalar());
        Assert.Equal("/${{ env.ASSET_PATH }}", subject["with"].AsMapping()["sparse-checkout"].AsScalar());
        foreach (var step in new[] { tool, subject })
            Assert.Equal("false", step["with"].AsMapping()["persist-credentials"].AsScalar());

        var run = exercise["run"].AsScalar();
        Assert.Contains("env -i ", run);
        Assert.Contains($"--TestCaseFilter:FullyQualifiedName={typeof(EvidenceHostTrustedFixtureTests).FullName}." +
            nameof(EvidenceHostTrustedFixtureTests.CheckReleaseFixture), run);
        Assert.Contains("test -s artifacts/fixture-receipt.json", run);
    }
}
