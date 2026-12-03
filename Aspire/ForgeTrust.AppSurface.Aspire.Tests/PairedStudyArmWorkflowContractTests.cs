using System.Text.Json;
using ForgeTrust.AppSurface.Testing;
using YamlDotNet.RepresentationModel;

namespace ForgeTrust.AppSurface.Aspire.Tests;

public sealed class PairedStudyArmWorkflowContractTests
{
    [Fact]
    public void ArmWorkflowMatchesTheReviewedRunnerLabelAndJobSteps()
    {
        var repository = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
        using var definition = JsonDocument.Parse(File.ReadAllText(
            TestPathUtils.PathUnder(repository, ".github", "studies", "issue-780", "definition.json")));
        var jobSteps = definition.RootElement.GetProperty("jobSteps");
        var expectedSteps = ReadWorkflowSteps(jobSteps);

        var workflowPath = TestPathUtils.PathUnder(
            repository, ".github", "workflows", "evidence-profile-study-arm.yml");
        using var reader = File.OpenText(workflowPath);
        var yaml = new YamlStream();
        yaml.Load(reader);
        var workflow = (YamlMappingNode)yaml.Documents.Single().RootNode;
        var sampleJob = workflow["jobs"].AsMapping()["sample"].AsMapping();
        Assert.Equal(jobSteps.GetProperty("runnerLabel").GetString(), sampleJob["runs-on"].AsScalar());
        var actualSteps = sampleJob["steps"].AsSequence()
            .Select(step => step.AsMapping())
            .ToArray();

        Assert.Equal(expectedSteps.Select(step => step.Name),
            actualSteps.Select(step => step["name"].AsScalar()));
        for (var index = 0; index < expectedSteps.Length; index++)
        {
            var step = actualSteps[index];
            var ifNode = step.Children.TryGetValue(new YamlScalarNode("if"), out var value)
                ? value.AsScalar()
                : null;
            Assert.Equal(expectedSteps[index].Condition, ifNode);
        }

        var evidenceStepName = jobSteps.GetProperty("evidenceStep").GetString();
        Assert.NotNull(evidenceStepName);
        var evidenceStep = actualSteps.Single(step => step["name"].AsScalar() == evidenceStepName);
        Assert.Equal("../control/.github/studies/issue-780/arm.sh evidence", evidenceStep["run"].AsScalar());

        Assert.Equal(
            new[] { "Set up job" },
            jobSteps.GetProperty("providerPrefix").EnumerateArray().Select(step => step.GetString()!));
        Assert.Contains("Complete job",
            jobSteps.GetProperty("postSteps").EnumerateArray().Select(step => step.GetString()!));
        Assert.All(
            jobSteps.GetProperty("candidateOptionalPosts").EnumerateArray(),
            optional => Assert.Contains(optional.GetString()!,
                jobSteps.GetProperty("postSteps").EnumerateArray().Select(step => step.GetString()!)));
    }

    private static WorkflowStep[] ReadWorkflowSteps(JsonElement jobSteps)
    {
        return jobSteps.GetProperty("workflowSteps").EnumerateArray()
            .Select(step => new WorkflowStep(
                step.GetProperty("name").GetString()!,
                step.GetProperty("if").GetString()))
            .ToArray();
    }

    private sealed record WorkflowStep(string Name, string? Condition);
}
