using System.Security.Cryptography;
using System.Xml.Linq;
using ForgeTrust.AppSurface.Evidence.Coverage;
using ForgeTrust.AppSurface.Testing;
using Microsoft.Extensions.Configuration.EnvironmentVariables;
using Launch = ForgeTrust.AppSurface.Evidence.Coverage.TestReloadSnapshot.LaunchKind;

namespace ForgeTrust.AppSurface.Cli.Tests;

/// <summary>Checks boundary cases in coverage argument projection and reload preflight.</summary>
public sealed class CoverageReloadArgumentEdgeTests
{
    private const string DotNet = TestConfigurationReload.DotNetKey;
    private const string Web = TestConfigurationReload.AspNetCoreKey;

    [Theory]
    [InlineData("--p", "CollectCoverage=true")]
    [InlineData("-p:CollectCoverage", null)]
    [InlineData("/P=Other=a=b;  collectcoverage ", null)]
    [InlineData("--p:CoverletOutput=target", null)]
    [InlineData("--p=NoWarn=\"CS1591;CS1573\";Threshold=0", null)]
    public void PropertyAliases_CannotOverrideDriverSettings(string option, string? value)
    {
        string[] arguments = value is null ? [option] : [option, value];
        var error = Assert.Throws<CoverageExecutionException>(() =>
            CoverageRunDriverStrategy.ValidateTestArguments(CoverageRunDriver.Msbuild, arguments));
        Assert.Contains("ASCOV101", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--p")]
    [InlineData("--p:")]
    [InlineData("--p=")]
    [InlineData("-p:")]
    public void PropertyAliases_PreserveOptInAndQuotedSeparators(string option)
    {
        using var temp = TestDirectory.Create();
        WriteSettings(temp.Path, "on.runsettings", DotNet, "true");
        const string warnings = "NoWarn=\"CS1591;CS1573,CS1574\"";
        const string file = "RunSettingsFilePath=\"on.runsettings\"";
        const string payload = warnings + ";" + file;
        string[] arguments = option == "--p" ? [option, payload] : [option + payload];
        var inputs = new CoverageReloadArguments("project", arguments);
        var target = CoverageReloadSettings.Resolve(Project(temp.Path), "net10.0", Capability("net10.0"),
            "Debug", arguments, null, null);

        Assert.Equal(["-property:" + warnings, "-property:" + file], inputs.Properties.ToArray());
        Assert.Equal(arguments, inputs.BuildArguments.ToArray());
        Assert.True(target.Effective!.Enabled);
    }

    [Theory]
    [InlineData("-o", false)]
    [InlineData("--output", true)]
    [InlineData("-o:", true)]
    [InlineData("--output=", false)]
    public void OutputPath_UsesTheTestWorkingDirectoryAndPreservesTrailingSeparator(string option, bool trailing)
    {
        using var temp = TestDirectory.Create();
        var suffix = trailing ? Path.DirectorySeparatorChar.ToString() : "";
        var path = "test output" + suffix;
        var expected = TestPathUtils.PathUnder(temp.Path, "test output") + (suffix == "\\" ? "\\\\" : suffix);
        string[] arguments = option is "-o" or "--output" ? [option, path] : [option + path];
        var inputs = new CoverageReloadArguments("project", arguments, temp.Path);

        Assert.Equal([$"-property:OutputPath=\"{expected}\"", "-property:_CommandLineDefinedOutputPath=true"],
            inputs.Properties.ToArray());
        Assert.Equal(arguments, inputs.BuildArguments.ToArray());
    }

    [Fact]
    public void OutputPath_QuotesAFinalBackslashWithoutEscapingTheClosingQuote()
    {
        using var temp = TestDirectory.Create();
        var output = TestPathUtils.PathUnder(temp.Path, "out");
        var inputs = new CoverageReloadArguments("project", ["-o", "out\\"], temp.Path);
        Assert.Equal($"-property:OutputPath=\"{output}\\\\\"", inputs.Properties[0]);
        Assert.Equal(["-o", "out\\"], inputs.BuildArguments.ToArray());
    }

    [Fact]
    public void CallerProperties_WinOverSdkDefaultsRegardlessOfOptionOrder()
    {
        using var temp = TestDirectory.Create();
        const string properties = "--p:OutputPath=custom;RuntimeIdentifier=linux-arm64;ArtifactsPath=explicit";
        string[] defaults = ["-o", "out", "--artifacts-path", "artifacts", "-r", "linux-x64"];
        foreach (var arguments in new string[][] { [properties, .. defaults], [.. defaults, properties] })
        {
            var inputs = new CoverageReloadArguments("project", arguments, temp.Path);
            Assert.Equal(["-property:OutputPath=custom", "-property:RuntimeIdentifier=linux-arm64", "-property:ArtifactsPath=explicit"],
                inputs.Properties.TakeLast(3));
            Assert.Equal(arguments, inputs.BuildArguments.ToArray());
        }
    }

    [Fact]
    public void ArtifactsPath_UsesItsOwnSdkPropertyWithoutSettingOutputPath()
    {
        using var temp = TestDirectory.Create();
        string[] arguments = ["--artifacts-path", "artifacts"];
        var inputs = new CoverageReloadArguments("project", arguments, temp.Path);
        Assert.Equal("-property:ArtifactsPath=" + TestPathUtils.PathUnder(temp.Path, "artifacts"),
            Assert.Single(inputs.Properties));
        Assert.Equal(arguments, inputs.BuildArguments.ToArray());
    }

    [Fact]
    public void BareSdkEnvironmentNames_HaveExplicitEmptyValues()
    {
        using var temp = TestDirectory.Create();
        string[] arguments = ["--environment", "CI", "-e:" + DotNet];
        var inputs = new CoverageReloadArguments("project", arguments);
        var target = CoverageReloadSettings.Resolve(Project(temp.Path), "net10.0", Capability("net10.0"),
            "Debug", arguments, "true", null);

        Assert.Equal("", inputs.EnvironmentOverrides!["CI"]);
        Assert.Equal("", inputs.EnvironmentOverrides[DotNet]);
        Assert.Equal(TestConfigurationReload.Source.DotNet, target.Effective!.Origin);
        Assert.Null(target.Effective.Enabled);
    }

    [Theory]
    [InlineData("true", false, "DotNet", true)]
    [InlineData("", false, "Default", false)]
    [InlineData("", true, "DotNet", true)]
    [InlineData(" ", true, "DotNet", null)]
    [InlineData("invalid", false, "DotNet", null)]
    public void InlineSettings_TrimOnlyKeysAndIgnoreEmptyValues(string value, bool withFile, string origin, bool? enabled)
    {
        using var temp = TestDirectory.Create();
        WriteSettings(temp.Path, "on.runsettings", DotNet, "true");
        var json = Capability("net10.0", file: withFile ? "on.runsettings" : null);
        string[] arguments = ["--", $" RunConfiguration.EnvironmentVariables.{DotNet}  ={value}"];
        var target = CoverageReloadSettings.Resolve(Project(temp.Path), "net10.0", json, "Debug", arguments, null, null);

        Assert.Equal(origin, target.Effective!.Origin.ToString());
        Assert.Equal(enabled, target.Effective.Enabled);
    }

    [Fact]
    public void Projection_KeepsBuildInputsAndOriginalTestTokens()
    {
        string[] arguments =
        [
            "-p:TargetFramework=net10.0;Flavor=Blue", "--framework=NET10.0", "--runtime=linux-x64",
            "--verbosity", "detailed", "--no-incremental", "--no-restore", "--filter", "Name~Case",
            "--environment=OTHER=a=b", "--", "RunConfiguration.EnvironmentVariables.OTHER=value",
            "--framework", "ignored"
        ];
        var original = arguments.ToArray();
        var inputs = new CoverageReloadArguments("project", arguments);

        Assert.Equal("NET10.0", inputs.Framework);
        Assert.Equal(["-property:RuntimeIdentifier=linux-x64", "-property:_CommandLineDefinedRuntimeIdentifier=true",
            "-property:Flavor=Blue"], inputs.Properties.ToArray());
        Assert.Equal([arguments[0], arguments[1], arguments[2], "--verbosity", "detailed", "--no-incremental"], inputs.BuildArguments.ToArray());
        Assert.True(inputs.CanSplitBuild);
        Assert.True(inputs.NoRestore);
        Assert.False(inputs.NoBuild);
        Assert.Equal("a=b", inputs.EnvironmentOverrides!["OTHER"]);
        Assert.Equal(original, arguments);
    }

    [Fact]
    public void Projection_RejectsAmbiguousOrUnrepresentableInputsWithoutChangingThem()
    {
        IReadOnlyList<string>[] cases =
        [
            ["--framework"], ["--framework="], ["-f", "--"], ["-f", "net9.0", "-p:TargetFramework=net10.0"],
            ["-p:TargetFramework=net9.0;net10.0"], ["-p:TargetFrameworks=net9.0"],
            ["--property", "VSTestCLIRunSettings=private-sentinel"], ["-p:Broken"], ["-p:=value"],
            ["--p:NoWarn=\"unclosed"], ["--p:Name=escaped\\\"quote"], ["-o", "bad\"output"],
            ["--artifacts-path", "out;VSTestSetting=private-sentinel"],
            ["--p:\"VSTestSetting\"=file"], ["--p:Name=\"value\"extra"], ["--p:Name=\"bad\\\""],
            ["-p"], ["--environment", "=private-sentinel"], ["-e", "--"],
            ["--runtime", "linux-x64", "--arch", "arm64"], ["--filter"], ["--", "--"],
            ["@private-sentinel"], ["bad\0token"], [new string('x', 16 * 1024 + 1)],
            Enumerable.Repeat("x", 1025).ToArray(), Enumerable.Repeat(new string('x', 16 * 1024), 5).ToArray()
        ];

        foreach (var arguments in cases)
        {
            var original = arguments.ToArray();
            var error = Assert.Throws<CoverageExecutionException>(() => new CoverageReloadArguments("project", arguments));
            Assert.Contains("ASCOV117", error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("private-sentinel", error.Message, StringComparison.Ordinal);
            Assert.Equal(original, arguments);
        }
    }

    [Theory]
    [InlineData("-e", false)]
    [InlineData("--environment", false)]
    [InlineData("-e=", true)]
    [InlineData("-e:", true)]
    [InlineData("--environment=", true)]
    [InlineData("--environment:", true)]
    public void EnvironmentOptions_ProjectAndResolveTheSameAssignmentBeforeTheSeparator(string option, bool joined)
    {
        using var temp = TestDirectory.Create();
        string[] arguments = joined
            ? [option + DotNet + "=false", "--", "--environment", DotNet + "=true"]
            : [option, DotNet + "=false", "--", "--environment", DotNet + "=true"];
        var original = arguments.ToArray();

        var inputs = new CoverageReloadArguments("project", arguments);
        var target = CoverageReloadSettings.Resolve(Project(temp.Path), "net10.0", Capability("net10.0"), "Debug",
            arguments, "true", null);

        Assert.True(inputs.CanSplitBuild);
        Assert.Empty(inputs.BuildArguments);
        Assert.Equal("false", inputs.EnvironmentOverrides![DotNet]);
        Assert.Equal(TestConfigurationReload.Source.DotNet, target.Effective!.Origin);
        Assert.False(target.Effective.Enabled);
        Assert.Equal(original, arguments);
    }

    [Theory]
    [InlineData("--Environment=OTHER=value", false)]
    [InlineData("--environment-extra=OTHER=value", false)]
    [InlineData("-E", false)]
    [InlineData("-E=OTHER=value", false)]
    [InlineData("-eExtra=OTHER=value", false)]
    [InlineData("--future-option", true)]
    [InlineData("-experimental", true)]
    public void UnknownOptions_OnlyReloadResolutionRejectsEnvironmentLikeSpellings(string argument, bool resolved)
    {
        using var temp = TestDirectory.Create();
        string[] arguments = [argument];

        var inputs = new CoverageReloadArguments("project", arguments);
        var target = CoverageReloadSettings.Resolve(Project(temp.Path), "net10.0", Capability("net10.0"), "Debug",
            arguments, null, null);

        Assert.False(inputs.CanSplitBuild);
        Assert.Null(inputs.EnvironmentOverrides);
        Assert.Equal(resolved, target.Effective is not null);
    }

    [Theory]
    [InlineData("--NAME=value")]
    [InlineData(" NAME=value")]
    [InlineData("NAME =value")]
    [InlineData("NAME\t=value")]
    public void SplitEnvironmentValues_KeepLauncherValidationAndRejectUnsafeResolution(string assignment)
    {
        using var temp = TestDirectory.Create();
        string[] arguments = ["-e", assignment];

        var inputs = new CoverageReloadArguments("project", arguments);
        var target = CoverageReloadSettings.Resolve(Project(temp.Path), "net10.0", Capability("net10.0"), "Debug",
            arguments, null, null);

        var separator = assignment.IndexOf('=');
        Assert.Equal("value", inputs.EnvironmentOverrides![assignment[..separator]]);
        Assert.Null(target.Effective);
    }

    [Fact]
    public void EnvironmentOptions_RejectMissingOrMalformedAssignments()
    {
        using var temp = TestDirectory.Create();
        IReadOnlyList<string>[] cases =
        [
            ["--environment"], ["-e", "--"], ["-e", ""], ["--environment="], ["-e:"],
            ["--environment==value"], ["-e=--"],
        ];

        foreach (var arguments in cases)
        {
            var error = Assert.Throws<CoverageExecutionException>(() => new CoverageReloadArguments("project", arguments));
            Assert.Contains("ASCOV117", error.Message, StringComparison.Ordinal);
            var target = CoverageReloadSettings.Resolve(Project(temp.Path), "net10.0", Capability("net10.0"), "Debug",
                arguments, null, null);
            Assert.Null(target.Effective);
        }
    }

    [Theory]
    [InlineData("true")]
    [InlineData("false")]
    public void DuplicateEnvironmentAssignments_ProjectionUsesLastValueAndResolutionRejectsReloadDuplicates(string last)
    {
        using var temp = TestDirectory.Create();
        string[] arguments = ["-e", DotNet + "=true", "--environment=" + DotNet + "=" + last,
            "-e:OTHER=first", "--environment:OTHER=last"];

        var inputs = new CoverageReloadArguments("project", arguments);
        var target = CoverageReloadSettings.Resolve(Project(temp.Path), "net10.0", Capability("net10.0"), "Debug",
            arguments, null, null);
        var unrelated = CoverageReloadSettings.Resolve(Project(temp.Path), "net10.0", Capability("net10.0"), "Debug",
            arguments[3..], null, null);

        Assert.Equal(last, inputs.EnvironmentOverrides![DotNet]);
        Assert.Equal("last", inputs.EnvironmentOverrides!["OTHER"]);
        Assert.Null(target.Effective);
        Assert.Equal(TestConfigurationReload.Source.Default, unrelated.Effective!.Origin);
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("TRUE", false)]
    [InlineData("false", false)]
    public void EnvironmentAliases_ResolveOnlyIdenticalValues(string aliasValue, bool resolved)
    {
        using var temp = TestDirectory.Create();
        string[] arguments = ["--environment", DotNet + "=true", "-e:dotnet_hostbuilder:reloadconfigonchange=" + aliasValue];
        var target = CoverageReloadSettings.Resolve(Project(temp.Path), "net10.0", Capability("net10.0"), "Debug",
            arguments, null, null);

        Assert.Equal(resolved, target.Effective is not null);
        if (resolved) Assert.True(target.Effective!.Enabled);
    }

    [Fact]
    public void EnvironmentOptionCasing_UsesThePlatformVariableNameComparer()
    {
        using var temp = TestDirectory.Create();
        var lower = DotNet.ToLowerInvariant();
        string[] arguments = ["-e", DotNet + "=true", "--environment=" + lower + "=true"];
        var inputs = new CoverageReloadArguments("project", arguments);
        var target = CoverageReloadSettings.Resolve(Project(temp.Path), "net10.0", Capability("net10.0"), "Debug",
            arguments, null, null);

        Assert.Equal(OperatingSystem.IsWindows() ? 1 : 2, inputs.EnvironmentOverrides!.Count);
        Assert.Equal(!OperatingSystem.IsWindows(), target.Effective is not null);
    }

    [Fact]
    public void UnsetFile_RequiresARecheckBeforeInjectingAnInlineDefault()
    {
        using var temp = TestDirectory.Create();
        File.WriteAllText(TestPathUtils.PathUnder(temp.Path, "settings.runsettings"), "<RunSettings />");
        var plan = Plan(temp.Path, null, "settings.runsettings", ["--future-option"]);
        Assert.True(plan.RequiresSeparateBuild);
        Assert.False(plan.IsMixed);
        var error = Assert.Throws<CoverageExecutionException>(() => plan.Validate(implicitBuild: true));
        Assert.Contains("--no-build", error.Message, StringComparison.Ordinal);
        plan.Validate(implicitBuild: false);
        Assert.False(Plan(temp.Path, null, null, []).RequiresSeparateBuild);
    }

    [Fact]
    public void MixedPlan_RefusesOnlyAnUnsplittableImplicitBuildAndCopiesFallback()
    {
        using var temp = TestDirectory.Create();
        WriteSettings(temp.Path, "on.runsettings", DotNet, "true");
        var arguments = new[] { "--future-option", "--filter", "Name~Case" };
        var original = arguments.ToArray();
        var plan = Plan(temp.Path, "on.runsettings", null, arguments);

        Assert.Equal(Launch.TestProcessDefault, plan.Snapshot.Launch);
        Assert.True(plan.IsMixed);
        Assert.Equal("Probe.csproj", plan.ToString());
        Assert.False(plan.Inputs.CanSplitBuild);
        var error = Assert.Throws<CoverageExecutionException>(() => plan.Validate(implicitBuild: true));
        Assert.Contains("ASCOV117", error.Message, StringComparison.Ordinal);
        plan.Validate(implicitBuild: false);
        var noBuild = plan with { Inputs = new CoverageReloadArguments("project", ["--no-build", .. arguments]) };
        noBuild.Validate(implicitBuild: true);

        var caller = new Dictionary<string, string?> { [DotNet] = "true", ["OTHER"] = "kept" };
        var fallback = CoverageReloadPlan.WithFallback(caller);
        Assert.Equal("false", fallback[DotNet]);
        Assert.Equal("kept", fallback["OTHER"]);
        Assert.Equal("true", caller[DotNet]);
        Assert.Equal("false", CoverageReloadPlan.WithFallback()[DotNet]);
        var testArguments = arguments.ToList();
        plan.Complete(testArguments);
        Assert.Equal(original, testArguments);
        Assert.Equal(original, arguments);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DefaultPlan_AddsOneLeafAfterTheExistingDriverOptions(bool separatorPresent)
    {
        using var temp = TestDirectory.Create();
        var plan = Plan(temp.Path, null, null, []);
        Assert.Equal(Launch.InlineDefault, plan.Snapshot.Launch);
        plan.Validate(implicitBuild: true);
        List<string> arguments = ["--filter", "Name~Case", "--logger", "trx"];
        if (separatorPresent) arguments.AddRange(["--", "RunConfiguration.EnvironmentVariables.OTHER=kept"]);
        var original = arguments.ToArray();

        plan.Complete(arguments);

        Assert.Equal(original, arguments.Take(original.Length));
        Assert.Equal(1, arguments.Count(argument => argument == "--"));
        Assert.Equal(CoverageReloadPlan.InlineDefault, arguments[^1]);
    }

    [Fact]
    public void WebConflictAndUnreadableSettings_StopBeforeLaunch()
    {
        using var temp = TestDirectory.Create();
        WriteSettings(temp.Path, "web.runsettings", Web, "false");
        var conflict = Plan(temp.Path, "web.runsettings", null, []);
        var unknown = Plan(temp.Path, "missing.runsettings", null, []);

        Assert.Equal(Launch.ConflictingWebDefault, conflict.Snapshot.Launch);
        Assert.Equal(Launch.Unknown, unknown.Snapshot.Launch);
        foreach (var plan in new[] { conflict, unknown })
        {
            var error = Assert.Throws<CoverageExecutionException>(() => plan.Validate(implicitBuild: false));
            Assert.Contains("ASCOV117", error.Message, StringComparison.Ordinal);
            Assert.Contains("--framework", error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("web.runsettings", error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("missing.runsettings", error.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SettingsPaths_ResolvePropertiesAgainstProjectDirectoryAndCompareNormalizedOverrides(bool explicitDirectory)
    {
        using var temp = TestDirectory.Create();
        var project = new CoverageRunProject("tests/Probe.csproj", TestPathUtils.PathUnder(temp.Path, "tests", "Probe.csproj"), "probe", false)
        {
            InvocationDirectory = explicitDirectory ? temp.Path : null,
        };
        var json = Capability("net10.0", "inherited.runsettings", "fallback.runsettings");
        string[] arguments = ["/p:VSTestSetting=", "/p:VSTestSetting=", "/p:RunSettingsFilePath=./profile.runsettings", "-p:RunSettingsFilePath=profile.runsettings"];
        var original = arguments.ToArray();

        Assert.True(CoverageArtifactSettings.TryResolveSettings(project, "net10.0", json, "Debug", arguments, out var path, out var cause));
        Assert.Equal("settings-resolved", cause);
        Assert.Equal(TestPathUtils.PathUnder(temp.Path, "tests", "profile.runsettings"), path);
        Assert.Equal(original, arguments);

        foreach (var conflicting in new[]
                 {
                     new[] { "/p:VSTestSetting=", "/p:VSTestSetting=profile.runsettings" },
                     new[] { "/p:VSTestSetting=profile.runsettings", "/p:VSTestSetting=" },
                 })
        {
            Assert.False(CoverageArtifactSettings.TryResolveSettings(project, "net10.0", json, "Debug", conflicting, out path, out cause));
            Assert.Null(path);
            Assert.Equal("settings-overrides-conflict", cause);
        }
    }

    [Fact]
    public void SettingsPaths_AllowEquivalentAbsoluteOverridesAndRejectUnresolvableProjectRoots()
    {
        using var temp = TestDirectory.Create();
        var fullProject = TestPathUtils.PathUnder(temp.Path, "tests", "Probe.csproj");
        var fullSettings = TestPathUtils.PathUnder(temp.Path, "profile.runsettings");
        var project = new CoverageRunProject("tests/Probe.csproj", fullProject, "probe", false);
        var json = Capability("net10.0");
        string[] arguments = ["--settings", fullSettings, "-s", "profile.runsettings"];

        Assert.True(CoverageArtifactSettings.TryResolveSettings(project, "net10.0", json, "Debug", arguments, out var path, out _));
        Assert.Equal(fullSettings, path);

        string[] invalidPaths = ["", "../Probe.csproj", "/Probe.csproj", "other/Probe.csproj"];
        foreach (var invalidProject in invalidPaths.Select(relative => project with { RelativePath = relative }))
        {
            Assert.False(CoverageArtifactSettings.TryResolveSettings(invalidProject, "net10.0", json, "Debug",
                ["--settings", "profile.runsettings"], out path, out var cause));
            Assert.Null(path);
            Assert.Equal("settings-path-unusable", cause);
        }
    }

    [Theory]
    [InlineData(DotNet, "DOTNET_HOSTBUILDER:RELOADCONFIGONCHANGE", "DotNet")]
    [InlineData(Web, "ASPNETCORE_HOSTBUILDER:RELOADCONFIGONCHANGE", "AspNetCore")]
    public void ReloadAliases_RequireConsistentValues(string canonical, string alias, string origin)
    {
        using var temp = TestDirectory.Create();
        var project = Project(temp.Path);
        var json = Capability("net10.0");
        var arguments = new[] { "--environment", alias + "=true" };
        var original = arguments.ToArray();
        var dotNet = canonical == DotNet ? "true" : null;
        var web = canonical == Web ? "true" : null;
        var accepted = CoverageReloadSettings.Resolve(project, "net10.0", json, "Debug", arguments, dotNet, web);
        Assert.Equal(origin, accepted.Effective!.Origin.ToString());
        Assert.True(accepted.Effective.Enabled);

        var rejected = CoverageReloadSettings.Resolve(project, "net10.0", json, "Debug", arguments,
            canonical == DotNet ? "false" : null, canonical == Web ? "false" : null);
        Assert.Null(rejected.Effective);
        Assert.Equal(original, arguments);
    }

    [Fact]
    public void InheritedAliases_KeepMatchingValuesAndRejectConflictingWebValues()
    {
        const string dotNetAlias = "DOTNET_HOSTBUILDER:RELOADCONFIGONCHANGE";
        const string webAlias = "ASPNETCORE_HOSTBUILDER:RELOADCONFIGONCHANGE";
        var values = new Dictionary<string, string?>
        {
            [DotNet] = "true",
            [Web] = "false",
            [dotNetAlias] = "TRUE",
            [webAlias] = null,
            ["OTHER"] = "kept",
        };

        Assert.Equal(("TRUE", "false"), CoverageReloadPlan.ReadInherited("project", values.GetValueOrDefault, values.Keys));
        values[webAlias] = "private-sentinel";
        var error = Assert.Throws<CoverageExecutionException>(() =>
            CoverageReloadPlan.ReadInherited("project", values.GetValueOrDefault, values.Keys));
        Assert.DoesNotContain("private-sentinel", error.Message, StringComparison.Ordinal);
        Assert.Equal("false", values[Web]);
    }

    [Fact]
    public void DeclaredSettings_BindTheInspectedBytesAndRefuseUndeclaredFiles()
    {
        using var temp = TestDirectory.Create();
        var project = Project(temp.Path);
        WriteSettings(temp.Path, "settings.runsettings", DotNet, "true");
        var path = TestPathUtils.PathUnder(temp.Path, "settings.runsettings");
        var json = Capability("net10.0", file: "settings.runsettings");
        var expected = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

        var fresh = CoverageReloadSettings.Resolve(project, "net10.0", json, "Debug", [], null, null);
        var declared = CoverageReloadSettings.Resolve(project, "net10.0", json, "Debug", [], null, null,
            candidate => candidate == path ? "settings.runsettings" : null);
        var denied = CoverageReloadSettings.Resolve(project, "net10.0", json, "Debug", [], null, null, _ => null);

        Assert.Equal(path, fresh.SettingsPath);
        Assert.Equal(expected, fresh.InspectedSha256);
        Assert.Null(fresh.DeclaredSha256);
        Assert.Equal("settings.runsettings", declared.SettingsPath);
        Assert.Equal(expected, declared.DeclaredSha256);
        Assert.Null(declared.InspectedSha256);
        Assert.Equal(fresh.Effective, declared.Effective);
        Assert.True(declared.Effective!.Enabled);
        Assert.Null(denied.Effective);
        Assert.Null(denied.SettingsPath);
    }

    [Fact]
    public void ReloadSettings_FileChoiceOverridesValuesFromFrameworkEnvironmentProviders()
    {
        var dotNetProvider = new EnvironmentVariablesConfigurationProvider("DOTNET_");
        var webProvider = new EnvironmentVariablesConfigurationProvider("ASPNETCORE_");
        dotNetProvider.Load();
        webProvider.Load();
        dotNetProvider.TryGet(TestConfigurationReload.HostKey, out var dotNet);
        webProvider.TryGet(TestConfigurationReload.HostKey, out var web);

        using var temp = TestDirectory.Create();
        WriteSettings(temp.Path, "off.runsettings", DotNet, "false");
        var target = CoverageReloadSettings.Resolve(Project(temp.Path), "net10.0",
            Capability("net10.0", file: "off.runsettings"), "Debug", [], dotNet, web);

        Assert.Equal(TestConfigurationReload.Source.DotNet, target.Effective!.Origin);
        Assert.False(target.Effective.Enabled);
        dotNetProvider.TryGet(TestConfigurationReload.HostKey, out var afterDotNet);
        webProvider.TryGet(TestConfigurationReload.HostKey, out var afterWeb);
        Assert.Equal(dotNet, afterDotNet);
        Assert.Equal(web, afterWeb);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" net10.0")]
    [InlineData("net9.0;net10.0")]
    [InlineData("net10.\n0")]
    public void ReloadSettings_RejectsInvalidFrameworks(string framework)
    {
        using var temp = TestDirectory.Create();
        var target = CoverageReloadSettings.Resolve(Project(temp.Path), framework, Capability("net10.0"), "Debug", [], null, null);

        Assert.Null(target.Effective);
        Assert.Equal(framework, target.Framework);
    }

    [Theory]
    [InlineData("RunConfiguration.EnvironmentVariables.1bad=true")]
    [InlineData("RunConfiguration.EnvironmentVariables.bad.name=true")]
    [InlineData("RunConfiguration.EnvironmentVariables.$=true")]
    public void InlineSettings_RejectsInvalidXmlNames(string setting)
    {
        using var temp = TestDirectory.Create();
        string[] arguments = ["--", setting];
        var target = CoverageReloadSettings.Resolve(Project(temp.Path), "net10.0", Capability("net10.0"), "Debug", arguments, null, null);

        Assert.Null(target.Effective);
        Assert.Equal(["--", setting], arguments);
    }

    [Theory]
    [InlineData("<RunSettings>text</RunSettings>")]
    [InlineData("<RunSettings><runconfiguration /></RunSettings>")]
    [InlineData("<RunSettings><RunConfiguration x='1' /></RunSettings>")]
    [InlineData("<RunSettings><RunConfiguration>text</RunConfiguration></RunSettings>")]
    [InlineData("<RunSettings><RunConfiguration><environmentvariables /></RunConfiguration></RunSettings>")]
    [InlineData("<RunSettings><RunConfiguration><EnvironmentVariables x='1' /></RunConfiguration></RunSettings>")]
    [InlineData("<RunSettings><RunConfiguration><EnvironmentVariables><OTHER x='1' /></EnvironmentVariables></RunConfiguration></RunSettings>")]
    [InlineData("<RunSettings><RunConfiguration><EnvironmentVariables><OTHER>one</OTHER><OTHER>two</OTHER></EnvironmentVariables></RunConfiguration></RunSettings>")]
    public void ReloadSettings_RefusesAmbiguousSections(string xml)
    {
        using var temp = TestDirectory.Create();
        File.WriteAllText(TestPathUtils.PathUnder(temp.Path, "settings.runsettings"), xml);
        var target = CoverageReloadSettings.Resolve(Project(temp.Path), "net10.0", Capability("net10.0", file: "settings.runsettings"), "Debug", [], null, null);

        Assert.Null(target.Effective);
        Assert.Null(target.SettingsPath);
    }

    private static CoverageRunProject Project(string root) =>
        new("Probe.csproj", TestPathUtils.PathUnder(root, "Probe.csproj"), "probe", false) { InvocationDirectory = root };

    private static string Capability(string framework, string? vstest = null, string? file = null) =>
        CoverageCapabilityFixture.Capability(file: file ?? "", vstest: vstest ?? "", framework: framework);

    private static void WriteSettings(string root, string name, string key, string value)
    {
        var xml = new XElement("RunSettings", new XElement("RunConfiguration",
            new XElement("EnvironmentVariables", new XElement(key, value))));
        File.WriteAllText(TestPathUtils.PathUnder(root, name), xml.ToString(SaveOptions.DisableFormatting));
    }

    private static CoverageReloadPlan Plan(string root, string? first, string? second, IReadOnlyList<string> arguments)
    {
        var project = Project(root);
        var targets = new[] { ("net9.0", first), ("net10.0", second) }.Select(item =>
            CoverageReloadSettings.Resolve(project, item.Item1, Capability(item.Item1, file: item.Item2), "Debug", [], null, null));
        var snapshot = new TestReloadSnapshot("Probe.csproj", TestConfigurationReload.Resolve(null, null), targets);
        return new(snapshot, new CoverageReloadArguments("Probe.csproj", arguments));
    }
}
