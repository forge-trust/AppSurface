using System.Text.Json;
using ForgeTrust.AppSurface.Evidence.Coverage;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Cli.Tests;

public sealed class CoverageArtifactSettingsInvocationEdgesTests
{
    [Theory]
    [InlineData(" ")]
    [InlineData("/")]
    [InlineData("../Sample.csproj")]
    [InlineData("Elsewhere.csproj")]
    [InlineData("a/b/c/Sample.csproj")]
    [InlineData("\0")]
    public void AmbiguousInvocationDirectoryDoesNotGuessRelativeSettings(string relative)
    {
        using var temp = TestDirectory.Create();
        var project = new CoverageRunProject(relative, TestPathUtils.PathUnder(temp.Path, "Sample.csproj"), "fixture", false);
        var result = CoverageArtifactSettings.Observe(project, "net10.0", Capability(null), "Debug", ["--settings", "enabled.runsettings"]);
        Assert.Equal("unknown", result.State);
        Assert.Equal("settings-path-unusable", result.Cause);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NestedProjectResolvesPropertiesAgainstProjectAndSettingsOptionAgainstInvocation(bool explicitDirectory)
    {
        using var temp = TestDirectory.Create();
        var nested = temp.CreateDirectory("src/tests");
        var projectSettings = TestPathUtils.PathUnder(nested, "probe.runsettings");
        var invocationSettings = TestPathUtils.PathUnder(temp.Path, "probe.runsettings");
        File.WriteAllText(projectSettings, "<RunSettings><DataCollector friendlyName='XPlat Code Coverage'/></RunSettings>");
        File.WriteAllText(invocationSettings, "<RunSettings/>");
        var project = new CoverageRunProject("src/tests/Sample.csproj", TestPathUtils.PathUnder(nested, "Sample.csproj"), "fixture", false)
        {
            InvocationDirectory = explicitDirectory ? temp.Path : null
        };

        foreach (var capability in new[] { Capability("probe.runsettings"), Capability(null, "probe.runsettings") })
        {
            var result = CoverageArtifactSettings.Observe(project, "net10.0", capability, "Debug", []);
            Assert.Equal("enabled", result.State);
            Assert.Equal(projectSettings, result.EffectivePath);
        }

        var explicitSettings = CoverageArtifactSettings.Observe(project, "net10.0", Capability("probe.runsettings"), "Debug", ["--settings", "probe.runsettings"]);
        Assert.Equal("disabled", explicitSettings.State);
        Assert.Equal(invocationSettings, explicitSettings.EffectivePath);
    }

    [Fact]
    public void NestedProjectComparesOverridesAfterResolvingEachSourceAndAllowsParentPaths()
    {
        using var temp = TestDirectory.Create();
        var nested = temp.CreateDirectory("src/tests");
        var projectSettings = TestPathUtils.PathUnder(nested, "probe.runsettings");
        var parentSettings = TestPathUtils.PathUnder(temp.Path, "src", "shared.runsettings");
        File.WriteAllText(projectSettings, "<RunSettings/>");
        File.WriteAllText(parentSettings, "<RunSettings/>");
        var project = new CoverageRunProject("src/tests/Sample.csproj", TestPathUtils.PathUnder(nested, "Sample.csproj"), "fixture", false)
        {
            InvocationDirectory = temp.Path
        };
        var capability = Capability(null);

        foreach (var option in new[] { "VSTestSetting", "RunSettingsFilePath" })
        {
            var result = CoverageArtifactSettings.Observe(project, "net10.0", capability, "Debug",
                ["-p:" + option + "=../shared.runsettings", "--property", option + "=./../shared.runsettings"]);
            Assert.Equal("disabled", result.State);
            Assert.Equal(parentSettings, result.EffectivePath);
        }

        var equivalent = CoverageArtifactSettings.Observe(project, "net10.0", capability, "Debug",
            ["--settings=src/tests/probe.runsettings", "-p:VSTestSetting=probe.runsettings"]);
        var conflict = CoverageArtifactSettings.Observe(project, "net10.0", capability, "Debug",
            ["--settings=probe.runsettings", "-p:VSTestSetting=probe.runsettings"]);
        Assert.Equal(projectSettings, equivalent.EffectivePath);
        Assert.Equal("settings-overrides-conflict", conflict.Cause);
        Assert.Null(conflict.EffectivePath);
    }

    [Fact]
    public void ProjectPropertiesUseTheAbsoluteProjectPathWhenInvocationMetadataIsUnavailable()
    {
        using var temp = TestDirectory.Create();
        var settings = TestPathUtils.PathUnder(temp.Path, "probe.runsettings");
        File.WriteAllText(settings, "<RunSettings/>");
        var project = new CoverageRunProject("unrelated/Probe.csproj", TestPathUtils.PathUnder(temp.Path, "Probe.csproj"), "fixture", false);

        var result = CoverageArtifactSettings.Observe(project, "net10.0", Capability("probe.runsettings"), "Debug", []);
        Assert.Equal("disabled", result.State);
        Assert.Equal(settings, result.EffectivePath);
        Assert.Equal("settings-path-unusable", CoverageArtifactSettings.Observe(project, "net10.0", Capability(null), "Debug",
            ["--settings", "probe.runsettings"]).Cause);
    }

    [Theory]
    [InlineData("--settings", "selected.runsettings")]
    [InlineData("-s", "selected.runsettings")]
    [InlineData("--property", "RunSettingsFilePath=selected.runsettings")]
    [InlineData("-p", "RunSettingsFilePath=selected.runsettings")]
    [InlineData("/property", "RunSettingsFilePath=selected.runsettings")]
    public void SplitOverridesSelectActualSettings(string option, string value)
    {
        using var temp = TestDirectory.Create();
        File.WriteAllText(Path.Join(temp.Path, "selected.runsettings"), "<RunSettings/>");
        var project = new CoverageRunProject("Sample.csproj", Path.Join(temp.Path, "Sample.csproj"), "fixture", false);
        var result = CoverageArtifactSettings.Observe(project, "net10.0", Capability("missing.runsettings"), "Debug", [option, value]);
        Assert.Equal("disabled", result.State);
        Assert.Equal(Path.Join(temp.Path, "selected.runsettings"), result.EffectivePath);
    }

    [Theory]
    [InlineData("-p", "")]
    [InlineData("--property", " =bad")]
    [InlineData("--property", "RunSettingsFilePath=selected.runsettings;")]
    [InlineData("--settings", " ")]
    public void InvalidSplitPayloadIsUnknown(string option, string value)
    {
        using var temp = TestDirectory.Create();
        var project = new CoverageRunProject("Sample.csproj", Path.Join(temp.Path, "Sample.csproj"), "fixture", false);
        var result = CoverageArtifactSettings.Observe(project, "net10.0", Capability(null), "Debug", [option, value]);
        Assert.Equal("unknown", result.State);
        Assert.Equal("settings-override-unusable", result.Cause);
    }

    [Theory]
    [InlineData("--settings")]
    [InlineData("--property")]
    public void SplitPayloadCountsAgainstSingleArgumentAndTotalBounds(string option)
    {
        using var temp = TestDirectory.Create();
        var project = new CoverageRunProject("Sample.csproj", Path.Join(temp.Path, "Sample.csproj"), "fixture", false);
        var result = CoverageArtifactSettings.Observe(project, "net10.0", Capability(null), "Debug", [option, new string('x', 16385)]);
        Assert.Equal("settings-arguments-over-limit", result.Cause);
        var many = Enumerable.Repeat(new string('a', 16384), 4).Concat([option, "selected.runsettings"]).ToArray();
        var total = CoverageArtifactSettings.Observe(project, "net10.0", Capability(null), "Debug", many);
        Assert.Equal("settings-arguments-over-limit", total.Cause);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{\"Properties\":[]}")]
    public void NonObjectEvaluationNeverAssumesCoverageConfiguration(string json)
    {
        using var temp = TestDirectory.Create();
        var project = new CoverageRunProject("Sample.csproj", Path.Join(temp.Path, "Sample.csproj"), "fixture", false);
        Assert.Equal("unknown", CoverageArtifactSettings.Observe(project, null, json, "Debug", []).State);
    }

    [Fact]
    public void BlankEvaluatedTargetFrameworkAndOversizedSettingsRemainUnknown()
    {
        using var temp = TestDirectory.Create();
        var project = new CoverageRunProject("Sample.csproj", Path.Join(temp.Path, "Sample.csproj"), "fixture", false);
        var blank = "{\"Properties\":{\"Configuration\":\"Debug\",\"TargetFramework\":\" \"}}";
        Assert.Equal("framework-evaluation-unavailable", CoverageArtifactSettings.Observe(project, null, blank, "Debug", []).Cause);
        var oversized = CoverageArtifactSettings.Observe(project, "net10.0", Capability(new string('x', 4097)), "Debug", []);
        Assert.Equal("settings-path-unusable", oversized.Cause);
    }

    private static string Capability(string? settings, string? vstest = null)
    {
        var properties = new Dictionary<string, string?>
        {
            ["Configuration"] = "Debug",
            ["TargetFramework"] = "net10.0"
        };
        if (settings is not null) properties["RunSettingsFilePath"] = settings;
        if (vstest is not null) properties["VSTestSetting"] = vstest;
        return JsonSerializer.Serialize(new { Properties = properties });
    }
}
