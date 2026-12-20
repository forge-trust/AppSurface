using System.Text.Json;
using System.Xml.Linq;
using ForgeTrust.AppSurface.Cli;
using ForgeTrust.AppSurface.Evidence.Coverage;
using ForgeTrust.AppSurface.Testing;
using Microsoft.Extensions.Configuration.EnvironmentVariables;
using CoverageArtifactSettingsResult = ForgeTrust.AppSurface.Evidence.Coverage.CoverageArtifactSettingsResult;
using CoverageRunProject = ForgeTrust.AppSurface.Evidence.Coverage.CoverageRunProject;
using ReloadSource = ForgeTrust.AppSurface.Evidence.Coverage.TestConfigurationReload.Source;

namespace ForgeTrust.AppSurface.Cli.Tests;

/// <summary>Verifies effective runsettings resolution and argument preservation.</summary>
public sealed class CoverageArtifactSettingsTests
{
    private const string DotNetKey = TestConfigurationReload.DotNetKey;
    private const string WebKey = TestConfigurationReload.AspNetCoreKey;

    [Theory]
    [InlineData("<RunSettings><DataCollector friendlyName='XPlat Code Coverage'/></RunSettings>", "enabled")]
    [InlineData("<RunSettings><DataCollector friendlyName='XPlat Code Coverage' enabled='false'/></RunSettings>", "disabled")]
    public void Observe_InspectsInheritedSettings(string xml, string state)
    {
        using var temp = TestDirectory.Create();
        var project = Project(temp.Path);
        File.WriteAllText(TestPathUtils.PathUnder(temp.Path, "inherited.runsettings"), xml);
        var result = Observe(project, "{\"Properties\":{\"Configuration\":\"Debug\",\"TargetFramework\":\"net10.0\",\"RunSettingsFilePath\":\"inherited.runsettings\"}}", []);
        Assert.Equal(state, result.State);
        Assert.Equal("inherited.runsettings", Path.GetFileName(result.EffectivePath));
    }

    [Fact]
    public void Observe_ExplicitSettingsOverrideInheritedAndDoesNotMutateArguments()
    {
        using var temp = TestDirectory.Create();
        var project = Project(temp.Path);
        File.WriteAllText(TestPathUtils.PathUnder(temp.Path, "enabled.runsettings"), "<RunSettings><DataCollector friendlyName='XPlat Code Coverage'/></RunSettings>");
        File.WriteAllText(TestPathUtils.PathUnder(temp.Path, "disabled.runsettings"), "<RunSettings />");
        var args = new[] { "--settings", "disabled.runsettings", "--filter", "Name~Case" };
        var before = args.ToArray();
        var result = Observe(project, "{\"Properties\":{\"Configuration\":\"Debug\",\"TargetFramework\":\"net10.0\",\"RunSettingsFilePath\":\"enabled.runsettings\"}}", args);
        Assert.Equal("disabled", result.State);
        Assert.Equal(before, args);
    }

    [Theory]
    [InlineData("--settings=a.runsettings|-s|b.runsettings")]
    [InlineData("/p:RunSettingsFilePath=a|-property:RunSettingsFilePath=b")]
    [InlineData("/p:RunSettingsFilePath")]
    public void Observe_ReportsConflictingOrMalformedOverridesUnknown(string encodedArguments)
    {
        using var temp = TestDirectory.Create();
        var args = encodedArguments.Split('|');
        var result = Observe(Project(temp.Path), "{\"Properties\":{\"Configuration\":\"Debug\",\"TargetFramework\":\"net10.0\"}}", args);
        Assert.Equal("unknown", result.State);
        Assert.Null(result.EffectivePath);
    }

    [Theory]
    [InlineData("<broken", "unknown")]
    [InlineData("<!DOCTYPE x [<!ENTITY e SYSTEM 'file:///etc/passwd'>]><x>&e;</x>", "unknown")]
    public void Observe_UsesSafeBoundedCollectorReader(string xml, string state)
    {
        using var temp = TestDirectory.Create();
        var project = Project(temp.Path);
        File.WriteAllText(TestPathUtils.PathUnder(temp.Path, "bad.runsettings"), xml);
        Assert.Equal(state, Observe(project, "{\"Properties\":{\"Configuration\":\"Debug\",\"TargetFramework\":\"net10.0\"}}", ["--settings", "bad.runsettings"]).State);
    }

    [Fact]
    public void Observe_MissingExplicitFileAndMismatchedConfigurationAreUnknown()
    {
        using var temp = TestDirectory.Create();
        var project = Project(temp.Path);
        var missing = Observe(project, "{\"Properties\":{\"Configuration\":\"Debug\",\"TargetFramework\":\"net10.0\"}}", ["-s", "missing.runsettings"]);
        Assert.Equal("unknown", missing.State);
        Assert.Equal("settings-file-missing", missing.Cause);
        Assert.Equal("unknown", Observe(project, "{\"Properties\":{\"Configuration\":\"Release\"}}", []).State);
    }

    [Fact]
    public void Observe_UsesVSTestSettingBeforeRunSettingsFilePath()
    {
        using var temp = TestDirectory.Create();
        File.WriteAllText(TestPathUtils.PathUnder(temp.Path, "vstest.runsettings"),
            "<RunSettings><DataCollector friendlyName='XPlat Code Coverage'/></RunSettings>");
        File.WriteAllText(TestPathUtils.PathUnder(temp.Path, "fallback.runsettings"), "<RunSettings />");

        var result = Observe(Project(temp.Path),
            Capability(vstest: "vstest.runsettings", file: "fallback.runsettings"),
            ["/p:RunSettingsFilePath=fallback.runsettings"]);

        Assert.Equal("enabled", result.State);
        Assert.Equal("vstest.runsettings", Path.GetFileName(result.EffectivePath));
    }

    [Fact]
    public void Resolve_InspectsOnlyTheSelectedFrameworkAndEffectiveFile()
    {
        using var temp = TestDirectory.Create();
        var selectedPath = WriteSettings(temp.Path, "private-sentinel.runsettings", (DotNetKey, "true"));
        WriteSettings(temp.Path, "other.runsettings", (DotNetKey, "false"));
        var project = Project(temp.Path);
        var selected = Capability(vstest: "private-sentinel.runsettings", file: "missing.runsettings",
            frameworks: "net9.0;net10.0");
        var other = Capability(vstest: "other.runsettings", framework: "net9.0",
            frameworks: "net9.0;net10.0");

        var target = Reload(project, selected, []);
        var mismatch = Reload(project, other, []);

        Assert.Equal(ReloadSource.DotNet, target.Effective!.Origin);
        Assert.True(target.Effective.Enabled);
        Assert.Equal(selectedPath, target.SettingsPath);
        Assert.Null(target.DeclaredSha256);
        Assert.DoesNotContain("private-sentinel", target.ToString(), StringComparison.Ordinal);
        Assert.Null(mismatch.Effective);
        Assert.False(Reload(project, other, [], framework: "net9.0").Effective!.Enabled);
    }

    [Theory]
    [InlineData("/p:RunSettingsFilePath=off.runsettings", true)]
    [InlineData("/p:VSTestSetting=off.runsettings", false)]
    [InlineData("--settings|off.runsettings", false)]
    [InlineData("-s:off.runsettings", false)]
    [InlineData("--settings=off.runsettings", false)]
    [InlineData("/p:VSTestSetting=|/p:RunSettingsFilePath=off.runsettings", false)]
    [InlineData("--property|Other=value,VSTestSetting=off.runsettings", false)]
    public void Resolve_AppliesOverridesToTheCorrectProperty(string encoded, bool enabled)
    {
        using var temp = TestDirectory.Create();
        WriteSettings(temp.Path, "on.runsettings", (DotNetKey, "true"));
        WriteSettings(temp.Path, "off.runsettings", (DotNetKey, "false"));
        var arguments = encoded.Split('|');
        var original = arguments.ToArray();
        var target = Reload(Project(temp.Path),
            Capability(vstest: "on.runsettings", file: "off.runsettings"), arguments);

        Assert.Equal(ReloadSource.DotNet, target.Effective!.Origin);
        Assert.Equal(enabled, target.Effective.Enabled);
        Assert.Equal(original, arguments);
    }

    [Theory]
    [InlineData(null, null, null, null, null, null, null, null, "Default", false)]
    [InlineData("true", "false", null, null, null, null, null, null, "DotNet", true)]
    [InlineData("false", "true", null, "true", null, "false", null, "true", "DotNet", false)]
    [InlineData("false", "true", "true", null, "false", null, "true", null, "DotNet", true)]
    [InlineData("true", null, "false", null, "true", null, "false", null, "DotNet", false)]
    [InlineData(null, "true", null, "false", null, "true", null, "false", "AspNetCore", false)]
    [InlineData(null, null, null, "true", null, null, null, null, "AspNetCore", true)]
    [InlineData(null, "true", null, null, "secret-sentinel", null, null, null, "DotNet", null)]
    [InlineData("true", "true", null, null, null, null, "", null, "DotNet", null)]
    [InlineData(null, "secret-sentinel", null, null, null, null, null, null, "AspNetCore", null)]
    public void Resolve_MergesEachPrefixBeforeApplyingDotNetPrecedence(
        string? inheritedDotNet, string? inheritedWeb,
        string? cliDotNet, string? cliWeb,
        string? fileDotNet, string? fileWeb,
        string? inlineDotNet, string? inlineWeb,
        string origin, bool? enabled)
    {
        using var temp = TestDirectory.Create();
        var variables = new List<(string Name, string Value)>();
        if (fileDotNet is not null) variables.Add((DotNetKey, fileDotNet));
        if (fileWeb is not null) variables.Add((WebKey, fileWeb));
        WriteSettings(temp.Path, "settings.runsettings", variables.ToArray());

        var arguments = new List<string> { "--filter", "Name~Case" };
        if (cliDotNet is not null) arguments.AddRange(["--environment", DotNetKey + "=" + cliDotNet]);
        if (cliWeb is not null) arguments.AddRange(["-e", WebKey + "=" + cliWeb]);
        arguments.Add("--");
        if (inlineDotNet is not null) arguments.Add("RunConfiguration.EnvironmentVariables." + DotNetKey + "=" + inlineDotNet);
        if (inlineWeb is not null) arguments.Add("RunConfiguration.EnvironmentVariables." + WebKey + "=" + inlineWeb);
        var original = arguments.ToArray();

        var target = Reload(Project(temp.Path), Capability(file: "settings.runsettings"), arguments, inheritedDotNet, inheritedWeb);

        Assert.Equal(origin, target.Effective!.Origin.ToString());
        Assert.Equal(enabled, target.Effective.Enabled);
        Assert.DoesNotContain("secret-sentinel", target.Effective.ToString(), StringComparison.Ordinal);
        Assert.Equal(original, arguments);
    }

    [Theory]
    [InlineData("--environment=" + DotNetKey + "=true")]
    [InlineData("--environment:" + DotNetKey + "=true")]
    [InlineData("-e=" + DotNetKey + "=true")]
    [InlineData("-e:" + DotNetKey + "=true")]
    public void Resolve_AcceptsJoinedEnvironmentOptions(string argument)
    {
        using var temp = TestDirectory.Create();
        var target = Reload(Project(temp.Path), Capability(), [argument]);

        Assert.Equal(ReloadSource.DotNet, target.Effective!.Origin);
        Assert.True(target.Effective.Enabled);
    }

    [Theory]
    [InlineData("--settings")]
    [InlineData("--settings|--filter")]
    [InlineData("--settings|-e")]
    [InlineData("--settingsbroken")]
    [InlineData("--settings=|--settings=a.runsettings")]
    [InlineData("--settings=a.runsettings|-s|b.runsettings")]
    [InlineData("/p:VSTestSetting=a.runsettings|-property:VSTestSetting=b.runsettings")]
    [InlineData("/p:RunSettingsFilePath=a.runsettings|-property:RunSettingsFilePath=b.runsettings")]
    [InlineData("/p:VSTestSetting=%3Bsecret-sentinel")]
    [InlineData("/p:VSTestCLIRunSettings=secret-sentinel")]
    [InlineData("--environment")]
    [InlineData("-E")]
    [InlineData("--environment|--filter")]
    [InlineData("--environment|" + DotNetKey)]
    [InlineData("-e|=secret-sentinel")]
    [InlineData("--environment|" + DotNetKey + "=true|-e|" + DotNetKey + "=false")]
    [InlineData("--environment|" + DotNetKey + "=true|-e|dotnet_hostbuilder:reloadconfigonchange=false")]
    [InlineData("--|RunConfiguration.EnvironmentVariables")]
    [InlineData("--|RunConfiguration.EnvironmentVariables." + DotNetKey)]
    [InlineData("--|RunConfiguration.EnvironmentVariables.=true")]
    [InlineData("--|runconfiguration.EnvironmentVariables." + DotNetKey + "=true")]
    [InlineData("--|RunConfiguration.EnvironmentVariables." + DotNetKey + "=true|RunConfiguration.EnvironmentVariables." + DotNetKey + "=false")]
    [InlineData("--|RunConfiguration=secret-sentinel")]
    public void Resolve_RefusesAmbiguousOrMalformedOverrides(string encoded)
    {
        using var temp = TestDirectory.Create();
        WriteSettings(temp.Path, "a.runsettings", (DotNetKey, "true"));
        WriteSettings(temp.Path, "b.runsettings", (DotNetKey, "false"));
        var arguments = encoded.Split('|');
        var original = arguments.ToArray();
        var target = Reload(Project(temp.Path), Capability(), arguments);

        Assert.Null(target.Effective);
        Assert.Null(target.SettingsPath);
        Assert.DoesNotContain("secret-sentinel", target.ToString(), StringComparison.Ordinal);
        Assert.Equal(original, arguments);
    }

    [Theory]
    [InlineData("<broken")]
    [InlineData("<!DOCTYPE RunSettings [<!ENTITY x SYSTEM 'file:///private-sentinel'>]><RunSettings>&x;</RunSettings>")]
    [InlineData("<RunSettings><RunConfiguration><EnvironmentVariables>secret-sentinel</EnvironmentVariables></RunConfiguration></RunSettings>")]
    [InlineData("<RunSettings><RunConfiguration /><RunConfiguration /></RunSettings>")]
    [InlineData("<RunSettings><RunConfiguration><EnvironmentVariables /><EnvironmentVariables /></RunConfiguration></RunSettings>")]
    [InlineData("<RunSettings><RunConfiguration><EnvironmentVariables><DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE>true</DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE><DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE>false</DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE></EnvironmentVariables></RunConfiguration></RunSettings>")]
    [InlineData("<RunSettings><RunConfiguration><EnvironmentVariables><DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE><value>true</value></DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE></EnvironmentVariables></RunConfiguration></RunSettings>")]
    [InlineData("<RunSettings xmlns='urn:secret-sentinel'><RunConfiguration /></RunSettings>")]
    public void Resolve_RejectsUnsafeOrAmbiguousXmlWithoutExposingContents(string xml)
    {
        using var temp = TestDirectory.Create();
        File.WriteAllText(TestPathUtils.PathUnder(temp.Path, "private-sentinel.runsettings"), xml);
        var target = Reload(Project(temp.Path), Capability(file: "private-sentinel.runsettings"), []);

        Assert.Null(target.Effective);
        Assert.Null(target.SettingsPath);
        Assert.DoesNotContain("sentinel", target.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Resolve_RejectsMissingNonRegularAndOversizedFiles()
    {
        using var temp = TestDirectory.Create();
        Directory.CreateDirectory(TestPathUtils.PathUnder(temp.Path, "directory.runsettings"));
        File.WriteAllText(TestPathUtils.PathUnder(temp.Path, "large.runsettings"),
            "<RunSettings>" + new string(' ', 64 * 1024) + "</RunSettings>");
        var project = Project(temp.Path);

        foreach (var path in new[] { "missing.runsettings", "directory.runsettings", "large.runsettings" })
            Assert.Null(Reload(project, Capability(file: path), []).Effective);
    }

    [Fact]
    public void Resolve_LeavesUnrelatedPostSeparatorTokensOpaque()
    {
        using var temp = TestDirectory.Create();
        string[] arguments =
        [
            "--", "--blame-hang", "literal", "--results-directory", "host-value",
            "RunConfiguration.EnvironmentVariables." + DotNetKey + "=true"
        ];
        var original = arguments.ToArray();
        var target = Reload(Project(temp.Path), Capability(), arguments);

        Assert.Equal(ReloadSource.DotNet, target.Effective!.Origin);
        Assert.True(target.Effective.Enabled);
        Assert.Equal(original, arguments);
    }

    [Fact]
    public void Resolve_RequiresMatchingConfiguration()
    {
        using var temp = TestDirectory.Create();
        var project = Project(temp.Path);
        var json = Capability(includeConfiguration: false);

        Assert.Equal("unknown", Observe(project, json, []).State);
        Assert.Null(Reload(project, json, []).Effective);
        Assert.Null(Reload(project, "{\"Properties\":{\"Configuration\":\"Release\",\"TargetFramework\":\"net10.0\"}}", []).Effective);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("{\"Properties\":{\"Configuration\":\"Debug\",\"TargetFramework\":\"net10.0\",\"TargetFramework\":\"net10.0\"}}")]
    [InlineData("{\"Properties\":{\"Configuration\":\"Debug\",\"TargetFramework\":\"net10.0\",\"targetframework\":\"net9.0\"}}")]
    [InlineData("{\"Properties\":{\"Configuration\":\"Debug\",\"TargetFramework\":\"net10.0\",\"VSTestSetting\":null}}")]
    [InlineData("{\"Properties\":{\"Configuration\":\"Debug\",\"TargetFramework\":\"net10.0\",\"VSTestCLIRunSettings\":\"secret-sentinel\"}}")]
    public void Resolve_RejectsUnusableEvaluations(string json)
    {
        using var temp = TestDirectory.Create();
        var target = Reload(Project(temp.Path), json, []);

        Assert.Null(target.Effective);
        Assert.DoesNotContain("secret-sentinel", target.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Resolve_RejectsOversizedInputsWithoutChangingThem()
    {
        using var temp = TestDirectory.Create();
        var project = Project(temp.Path);
        var arguments = new[] { "--", new string('x', 16 * 1024 + 1) };
        var json = new string(' ', 1024 * 1024 + 1);

        Assert.Null(Reload(project, Capability(), arguments).Effective);
        Assert.Null(Reload(project, json, []).Effective);
        Assert.Equal(16 * 1024 + 1, arguments[1].Length);
    }

    [Fact]
    public void Resolve_UsesFrameworkEnvironmentProviderValuesWithoutChangingTheProcess()
    {
        // Read the same normalized keys a host reads, without changing process-wide variables.
        var environment = new EnvironmentVariablesConfigurationProvider();
        environment.Load();
        environment.TryGet("DOTNET_" + TestConfigurationReload.HostKey, out var dotNet);
        environment.TryGet("ASPNETCORE_" + TestConfigurationReload.HostKey, out var web);
        using var temp = TestDirectory.Create();
        var target = Reload(Project(temp.Path), Capability(), [], dotNet, web);
        var expected = TestConfigurationReload.Resolve(null, dotNet, web);

        Assert.Equal(expected, target.Effective);
    }

    [Theory]
    [InlineData("/p:Other=value", "Other=value")]
    [InlineData("--property:VSTestSetting=a", "VSTestSetting=a")]
    [InlineData("-property=RunSettingsFilePath=a", "RunSettingsFilePath=a")]
    public void PropertyHelpers_IdentifyJoinedAndSplitOptions(string argument, string payload)
    {
        Assert.True(CoverageArtifactSettings.TryGetPropertyPayload(argument, out var actual));
        Assert.Equal(payload, actual);
        Assert.False(CoverageArtifactSettings.IsSplitPropertyOption(argument));
        Assert.True(CoverageArtifactSettings.IsSplitPropertyOption("--property"));
        Assert.False(CoverageArtifactSettings.TryGetPropertyPayload("--property", out _));
    }

    private static string WriteSettings(string root, string name, params (string Name, string Value)[] variables)
    {
        var path = TestPathUtils.PathUnder(root, name);
        var xml = new XElement("RunSettings", new XElement("RunConfiguration",
            new XElement("EnvironmentVariables", variables.Select(variable => new XElement(variable.Name, variable.Value)))));
        File.WriteAllText(path, xml.ToString(SaveOptions.DisableFormatting));
        return path;
    }

    private static string Capability(
        string? vstest = null, string? file = null, string framework = "net10.0",
        string? frameworks = null, bool includeConfiguration = true)
    {
        var properties = new Dictionary<string, string> { ["TargetFramework"] = framework };
        if (includeConfiguration) properties["Configuration"] = "Debug";
        if (frameworks is not null) properties["TargetFrameworks"] = frameworks;
        if (vstest is not null) properties["VSTestSetting"] = vstest;
        if (file is not null) properties["RunSettingsFilePath"] = file;
        return JsonSerializer.Serialize(new { Properties = properties });
    }

    private static TestReloadSnapshot.Target Reload(
        CoverageRunProject project, string json, IReadOnlyList<string> arguments,
        string? dotNet = null, string? web = null, string framework = "net10.0") =>
        CoverageReloadSettings.Resolve(project, framework, json, "Debug", arguments, dotNet, web);

    private static CoverageArtifactSettingsResult Observe(CoverageRunProject project, string json, IReadOnlyList<string> args) =>
        CoverageArtifactSettings.Observe(project, "net10.0", json, "Debug", args);

    private static CoverageRunProject Project(string root) =>
        new("Test.csproj", TestPathUtils.PathUnder(root, "Test.csproj"), "test", false);
}
