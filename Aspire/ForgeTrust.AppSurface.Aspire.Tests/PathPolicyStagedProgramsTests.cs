using ForgeTrust.AppSurface.Evidence.Validation;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Aspire.Tests;

public sealed class PathPolicyStagedProgramsTests
{
    [Fact]
    public void AddMappings_UsesSnapshotPathsAndLeavesUnknownSourcesUnmapped()
    {
        var root = TestPathUtils.PathUnder(Path.GetTempPath(), "path-policy-staged-programs-" + Guid.NewGuid().ToString("N"));
        var mappings = new Dictionary<string, string>();
        var existingSource = TestPathUtils.PathUnder(root, "existing", "Program.cs");
        mappings.Add(existingSource, "existing-project");

        PathPolicyStagedPrograms.AddMappings(root, mappings);

        Assert.Equal("existing-project", mappings[existingSource]);
        Assert.Equal(45 + 1, mappings.Count); // Explicit fixtures plus the existing entry.
        Assert.Equal(
            TestPathUtils.PathUnder(root, "Durable", "ForgeTrust.AppSurface.Durable.Tests", "ForgeTrust.AppSurface.Durable.Tests.csproj"),
            mappings[TestPathUtils.PathUnder(root, "Durable", "packed-consumers", "Adopter", "Program.cs")]);
        Assert.Equal(
            TestPathUtils.PathUnder(root, "Config", "ForgeTrust.AppSurface.Config.Testing", "ForgeTrust.AppSurface.Config.Testing.csproj"),
            mappings[TestPathUtils.PathUnder(root, "tests", "config-package-consumer", "fixtures", "domain", "DomainConfigs.cs")]);
        Assert.DoesNotContain(TestPathUtils.PathUnder(root, "Durable", "packed-consumers", "Adopter", "TypedWorkDefinitionProof.cs"), mappings.Keys);
        Assert.DoesNotContain(TestPathUtils.PathUnder(root, "Durable", "packed-consumers", "Adopter", "NewProgram.cs"), mappings.Keys);
        Assert.DoesNotContain(TestPathUtils.PathUnder(root, "tests", "config-package-consumer", "NewProof.cs"), mappings.Keys);
        Assert.DoesNotContain(TestPathUtils.PathUnder(root, "Durable", "packed-consumers", "Negative", "unknown", "Positive.cs"), mappings.Keys);
    }

    [Fact]
    public void AddMappings_AssignsPackedHostAndChildTestsToTheirRespectiveProjects()
    {
        var root = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
        var validation = TestPathUtils.PathUnder(root, "tools", "ForgeTrust.AppSurface.Evidence.Validation");
        var mappings = new Dictionary<string, string>();

        PathPolicyStagedPrograms.AddMappings(root, mappings);

        Assert.Equal(
            TestPathUtils.PathUnder(validation, "ForgeTrust.AppSurface.Evidence.Validation.csproj"),
            mappings[TestPathUtils.PathUnder(validation, "fixtures", "packed-host", "Program.cs")]);
        var aspireTests = TestPathUtils.PathUnder(root, "Aspire", "ForgeTrust.AppSurface.Aspire.Tests", "ForgeTrust.AppSurface.Aspire.Tests.csproj");
        Assert.Equal(aspireTests, mappings[TestPathUtils.PathUnder(validation, "fixtures", "packed-cli", "AlphaDecisionTests.cs")]);
        Assert.Equal(aspireTests, mappings[TestPathUtils.PathUnder(validation, "fixtures", "packed-cli", "OwnedChildTests.cs")]);
    }

    [Theory]
    [InlineData("non-class-executor")]
    [InlineData("reconciler-on-exit-binding")]
    [InlineData("wrong-exit-executor-result")]
    [InlineData("wrong-exit-executor-work")]
    [InlineData("wrong-ordinary-executor-result")]
    [InlineData("wrong-ordinary-executor-work")]
    [InlineData("wrong-reconciler-result")]
    [InlineData("wrong-reconciler-work")]
    public void AddMappings_IncludesBothNegativeProgramVariants(string fixture)
    {
        var root = TestPathUtils.PathUnder(Path.GetTempPath(), "path-policy-staged-programs-" + Guid.NewGuid().ToString("N"));
        var mappings = new Dictionary<string, string>();

        PathPolicyStagedPrograms.AddMappings(root, mappings);

        var project = TestPathUtils.PathUnder(root, "Durable", "ForgeTrust.AppSurface.Durable", "ForgeTrust.AppSurface.Durable.csproj");
        var positive = TestPathUtils.PathUnder(root, "Durable", "packed-consumers", "Negative", fixture, "Positive.cs");
        Assert.Equal(project, mappings[positive]);
        Assert.Equal("Positive.cs", PathPolicyStagedPrograms.Group(root, positive).Variant);
        var invalid = TestPathUtils.PathUnder(root, "Durable", "packed-consumers", "Negative", fixture, "Invalid.cs");
        Assert.Equal(project, mappings[invalid]);
        Assert.Equal("Invalid.cs", PathPolicyStagedPrograms.Group(root, invalid).Variant);
    }

    [Fact]
    public void Group_BindsTheExampleToTheHeadlessProgram()
    {
        var root = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
        var dogfood = TestPathUtils.PathUnder(root, "tools", "ForgeTrust.AppSurface.Coverage.Dogfood");
        var example = TestPathUtils.PathUnder(dogfood, "examples", "CoverageFanInApiExample.cs");
        var program = TestPathUtils.PathUnder(dogfood, "fixtures", "headless", "Program.cs");
        Assert.Equal(PathPolicyStagedPrograms.Group(root, example), PathPolicyStagedPrograms.Group(root, program));
    }

    [Fact]
    public void AddMappings_RejectsInvalidArgumentsAndDuplicateSources()
    {
        var root = TestPathUtils.PathUnder(Path.GetTempPath(), "path-policy-staged-programs-" + Guid.NewGuid().ToString("N"));
        Assert.Throws<ArgumentNullException>(() => PathPolicyStagedPrograms.AddMappings(root, null!));
        Assert.ThrowsAny<ArgumentException>(() => PathPolicyStagedPrograms.AddMappings(" ", new()));

        var mappings = new Dictionary<string, string>
        {
            [TestPathUtils.PathUnder(root, "Durable", "packed-consumers", "Adopter", "Program.cs")] = "other-project"
        };
        Assert.Throws<ArgumentException>(() => PathPolicyStagedPrograms.AddMappings(root, mappings));
    }

    [Fact]
    public void AddMappings_ReferencesExistingRepositorySourcesAndProjects()
    {
        var root = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
        var mappings = new Dictionary<string, string>();

        PathPolicyStagedPrograms.AddMappings(root, mappings);

        Assert.All(mappings, mapping =>
        {
            Assert.True(File.Exists(mapping.Key), $"Missing staged source: {mapping.Key}");
            Assert.True(File.Exists(mapping.Value), $"Missing compiler project: {mapping.Value}");
        });
    }
}
