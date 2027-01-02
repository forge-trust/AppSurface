using System.Runtime.InteropServices;
using System.Text.Json;
using CliFx.Infrastructure;
using ForgeTrust.AppSurface.Cli;
using ForgeTrust.AppSurface.Evidence.Coverage;
using ForgeTrust.AppSurface.Testing;
using static ForgeTrust.AppSurface.Cli.Tests.CoverageProcessTestSetup;

namespace ForgeTrust.AppSurface.Cli.Tests;

public sealed class CoverageResourceBuildTests
{
    [Fact]
    public void Create_ProjectsBuildIdentityAndKeepsEnvironmentForBuildAndEvaluation()
    {
        var inputs = CoverageResourceBuildInputs.Create(
            ["--framework", "net10.0", "--runtime", "linux-x64", "-p:Custom=one", "--output", "artifacts",
                "--environment", "TOKEN=secret", "--settings", "runsettings.runsettings", "--no-build"],
            "Release");

        Assert.Equal(["--framework", "net10.0", "--runtime", "linux-x64", "-p:Custom=one", "--output", "artifacts"], inputs.BuildArguments);
        Assert.Equal(["--framework", "net10.0", "--runtime", "linux-x64", "-p:Custom=one", "--output", "artifacts",
            "--environment", "TOKEN=secret", "--settings", "runsettings.runsettings"], inputs.ListingArguments);
        Assert.Contains("-property:TargetFramework=net10.0", inputs.EvaluationArguments);
        Assert.Contains("-property:RuntimeIdentifier=linux-x64", inputs.EvaluationArguments);
        Assert.Contains("-property:_CommandLineDefinedRuntimeIdentifier=true", inputs.EvaluationArguments);
        Assert.Contains("-property:Custom=one", inputs.EvaluationArguments);
        Assert.Contains($"-property:OutputPath=\"{TestPathUtils.PathUnder(Environment.CurrentDirectory, "artifacts")}\"", inputs.EvaluationArguments);
        Assert.Single(inputs.EvaluationArguments, property => property == "-property:_CommandLineDefinedOutputPath=true");
        Assert.Single(inputs.RestoreArguments, property => property == "-property:_CommandLineDefinedOutputPath=true");
        Assert.Equal("secret", inputs.EnvironmentOverrides["TOKEN"]);
        Assert.Equal("net10.0", inputs.TargetFramework);
        Assert.Equal("linux-x64", inputs.RuntimeIdentifier);
        Assert.True(inputs.NoBuild);
        Assert.True(inputs.NoRestore);
    }

    [Fact]
    public void Create_ProjectsArchAndOperatingSystemToRuntimeIdentifier()
    {
        var current = RuntimeInformation.RuntimeIdentifier;
        var separator = current.LastIndexOf('-');
        Assert.True(separator > 0);
        var inputs = CoverageResourceBuildInputs.Create(["--os", "linux", "--arch", "arm64"], "Debug");

        Assert.Equal("linux-arm64", inputs.RuntimeIdentifier);
        Assert.Contains("-property:RuntimeIdentifier=linux-arm64", inputs.EvaluationArguments);
        Assert.Equal(["--os", "linux", "--arch", "arm64"], inputs.BuildArguments);
        Assert.Equal(["--os", "linux", "--arch", "arm64"], inputs.ListingArguments);
    }

    [Fact]
    public void Create_UsesTheSdkArchitectureAliasForRestoreAndEvaluation()
    {
        string[] arguments = ["--os", "linux", "--arch", "amd64"];
        var inputs = CoverageResourceBuildInputs.Create(arguments, "Debug");

        Assert.Equal("linux-x64", inputs.RuntimeIdentifier);
        Assert.Contains("-property:RuntimeIdentifier=linux-x64", inputs.RestoreArguments);
        Assert.Contains("-property:RuntimeIdentifier=linux-x64", inputs.EvaluationArguments);
        Assert.Equal(arguments, inputs.BuildArguments);
        Assert.Equal(arguments, inputs.ListingArguments);
        Assert.Equal(arguments, inputs.ExecutionArguments);
    }

    [Theory]
    [InlineData("--ucr")]
    [InlineData("--use-current-runtime")]
    public void Create_ResolvesCurrentRuntimeAndKeepsBuildActionsOffTestCommands(string option)
    {
        var inputs = CoverageResourceBuildInputs.Create(
            ["--nologo", "--no-incremental", option, "--no-dependencies", "-f", "net10.0", "--", "--ucr", "--no-incremental"],
            "Release");

        var property = $"-property:RuntimeIdentifier={RuntimeInformation.RuntimeIdentifier}";
        Assert.Equal(["--no-incremental", option, "--no-dependencies", "-f", "net10.0"], inputs.BuildArguments);
        Assert.Equal(["--nologo", property, "-f", "net10.0", "--", "--ucr", "--no-incremental"], inputs.ExecutionArguments);
        Assert.Equal(["-f", "net10.0", property], inputs.ListingArguments);
        Assert.Contains(property, inputs.RestoreArguments);
        Assert.Contains(property, inputs.EvaluationArguments);
    }

    [Fact]
    public void Create_KeepsAnExplicitCurrentRuntimeOnlyOnceWhenBuildIsSkipped()
    {
        var current = RuntimeInformation.RuntimeIdentifier;
        var inputs = CoverageResourceBuildInputs.Create(
            ["--no-build", "--ucr", "-r", current, "--no-dependencies"], "Debug");

        Assert.Equal(["--no-build", "-r", current], inputs.ExecutionArguments);
        Assert.Equal(["-r", current], inputs.ListingArguments);
    }

    [Fact]
    public void Create_ProjectsColonOptionsWithoutRepeatingTheirValues()
    {
        string[] options = ["--framework:net10.0", "-r:linux-arm64", "-o:out=custom"];
        var inputs = CoverageResourceBuildInputs.Create([.. options, "-e:MODE=test", "--settings:local.runsettings"], "Release");

        Assert.Equal(options, inputs.BuildArguments);
        Assert.Equal([.. options, "-e:MODE=test", "--settings:local.runsettings"], inputs.ListingArguments);
        Assert.Equal("net10.0", inputs.TargetFramework);
        Assert.Equal("linux-arm64", inputs.RuntimeIdentifier);
        Assert.Equal("test", inputs.EnvironmentOverrides["MODE"]);
        Assert.Contains($"-property:OutputPath=\"{TestPathUtils.PathUnder(Environment.CurrentDirectory, "out=custom")}\"", inputs.EvaluationArguments);
    }

    [Fact]
    public void TryMatchEvaluation_RequiresTheSameSelectorPropertiesAndEnvironment()
    {
        string[] properties = ["-p:First=1", "-p:Second=2"];
        string[] environment = ["-e", "MODE=test", "-e", "OTHER=two"];
        var inputs = CoverageResourceBuildInputs.Create([.. properties, .. environment], "Release");

        Assert.True(Matches([.. properties, "-e", "OTHER=two", "-e", "MODE=test"]));
        Assert.False(Matches([.. properties, .. environment, "-f", "net10.0"]));
        Assert.False(Matches([properties[1], properties[0], .. environment]));
        Assert.False(Matches(properties));
        Assert.False(Matches([.. properties, "-e", "MODE=test"]));
        Assert.False(Matches([.. properties, "-e", "MODE=test", "-e", "OTHER=different"]));
        Assert.False(Matches([.. properties, "-e", "MODE=test", "-e", "DIFFERENT=two"]));

        var selected = new CoverageReloadArguments("run", [.. properties, .. environment, "-f", "net10.0"]);
        var inner = CoverageResourceBuildInputs.Create([.. properties, .. environment, "-f", "net10.0"], "Release");
        Assert.True(inner.TryMatchEvaluation(selected, out var framework));
        Assert.Equal("net10.0", framework);
        Assert.False(inner.TryMatchEvaluation(new CoverageReloadArguments("run", [.. properties, "-f", "net10.0"]), out _));
        var reordered = CoverageResourceBuildInputs.Create(["-f", "net10.0", .. properties, .. environment], "Release");
        Assert.False(reordered.TryMatchEvaluation(selected, out _));

        bool Matches(string[] arguments)
        {
            var matches = inputs.TryMatchEvaluation(new CoverageReloadArguments("run", arguments), out var selectedFramework);
            Assert.Null(selectedFramework);
            return matches;
        }
    }

    [Fact]
    public void Create_LeavesApplicationArgumentsAfterSeparatorUnprojected()
    {
        var inputs = CoverageResourceBuildInputs.Create(["--framework", "net8.0", "--", "@data.rsp", "--runtime", "other"], "Debug");

        Assert.Equal(["--framework", "net8.0"], inputs.BuildArguments);
        Assert.Equal(["--framework", "net8.0"], inputs.ListingArguments);
        Assert.Equal("net8.0", inputs.TargetFramework);
    }

    [Theory]
    [MemberData(nameof(ConflictingInputs))]
    public void Create_RejectsConflictingOrUnresolvableInputs(string[] arguments, string configuration)
    {
        var exception = Assert.Throws<FormatException>(() => CoverageResourceBuildInputs.Create(arguments, configuration));

        Assert.DoesNotContain("secret", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("TOKEN", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    public static TheoryData<string[], string> ConflictingInputs => new()
    {
        { ["--configuration", "Release"], "Debug" },
        { ["-p:Configuration=Release"], "Debug" },
        { ["-f", "net8.0", "--framework", "net10.0"], "Debug" },
        { ["--runtime", "linux-x64", "-p:RuntimeIdentifier=linux-arm64"], "Debug" },
        { ["--output", "one", "--artifacts-path", "two"], "Debug" },
        { ["--framework:net8.0", "-f", "net10.0"], "Debug" },
        { ["--self-contained", "--no-self-contained"], "Debug" },
        { ["-p:SelfContained=false", "--self-contained"], "Debug" },
        { ["--version-suffix=preview", "-p:versionsuffix=other"], "Debug" },
        { ["--version-suffix", "preview", "--version-suffix:other"], "Debug" },
        { ["--version-suffix=rc;SelfContained=true"], "Debug" },
        { ["--version-suffix", "rc,TargetFramework=net8.0"], "Debug" },
        { ["--self-contained=maybe"], "Debug" },
        { ["--sc:false", "-p:SelfContained=true"], "Debug" },
        { ["@private-args.rsp"], "Debug" },
        { ["--environment", "TOKEN=secret", "-e", "TOKEN=changed"], "Debug" },
        { ["-p:Secret"], "Debug" },
        { ["--framework"], "Debug" },
    };

    [Fact]
    public void Create_RejectsDifferentRuntimeWhenArchitectureAlsoSelectsOne()
    {
        var current = RuntimeInformation.RuntimeIdentifier;
        var separator = current.LastIndexOf('-');
        Assert.True(separator > 0);
        var differentRuntime = $"{current[..separator]}-not-an-architecture";

        Assert.Throws<FormatException>(() => CoverageResourceBuildInputs.Create(
            ["--runtime", differentRuntime, "--arch", "arm64"], "Debug"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ResourceEvaluations_PreferInnerBuildsRegardlessOfProjectEvaluationOrder(bool projectFirst)
    {
        using var directory = TestDirectory.Create();
        var entry = new CoverageRunScheduleEntry(0, 0, Project(directory.Path), null, "none", "input order");
        var unset = TestConfigurationReload.Resolve(null, null);
        var snapshot = new TestReloadSnapshot(entry.Project.RelativePath, unset, [new("net10.0", unset)]);
        var state = new CoverageRunProjectExecutionState(entry, new(snapshot, new CoverageReloadArguments("coverage run", [])));
        if (projectFirst)
        {
            state.RecordTargetEvaluation(null, "project");
            Assert.Equal(["project"], state.ResourceEvaluations);
        }

        state.RecordTargetEvaluation("net8.0", "first");
        if (!projectFirst) state.RecordTargetEvaluation(null, "project");
        Assert.Equal(["first"], state.ResourceEvaluations);
        state.RecordTargetEvaluation("net10.0", "second");
        Assert.Equal(["first", "second"], state.ResourceEvaluations);
        Assert.Equal("project", state.FindTargetEvaluation(null));
        Assert.Equal("first", state.FindTargetEvaluation("net8.0"));
        Assert.Equal("second", state.FindTargetEvaluation("net10.0"));
        Assert.Null(state.FindTargetEvaluation("net9.0"));

        var selected = CoverageResourceBuildInputs.Create(["-f", "net10.0"], "Release");
        var all = CoverageResourceBuildInputs.Create([], "Release");
        var preflight = state.GetPassiveEvaluationLookup(all, afterInlineBuild: false);
        Assert.NotNull(preflight);
        Assert.Equal("project", preflight(null));
        Assert.Equal("first", preflight("net8.0"));
        Assert.Null(state.GetPassiveEvaluationLookup(all, afterInlineBuild: true));
        Assert.Null(state.GetPassiveEvaluationLookup(selected, afterInlineBuild: false));

        var inputs = new CoverageReloadArguments("coverage run", ["-f", "net10.0"]);
        state.ReplaceTargetEvaluationsAfterBuild(inputs, [(null, "rebuilt"), ("net10.0", "updated")]);
        var refreshed = state.GetPassiveEvaluationLookup(selected, afterInlineBuild: true);
        Assert.NotNull(refreshed);
        Assert.Equal("updated", refreshed(null));
        Assert.Equal("updated", refreshed("net10.0"));
        Assert.Null(refreshed("net8.0"));
        Assert.Equal(["updated"], state.ResourceEvaluations);
        Assert.Equal("rebuilt", state.FindTargetEvaluation(null));
        Assert.Null(state.FindTargetEvaluation("net8.0"));

        state.ReplaceTargetEvaluationsAfterBuild(inputs, [(null, "single-target")]);
        Assert.Null(state.GetPassiveEvaluationLookup(selected, afterInlineBuild: true));
        state.ClearTargetEvaluations();
        Assert.Null(state.GetPassiveEvaluationLookup(selected, afterInlineBuild: true));
        Assert.Empty(state.ResourceEvaluations);
        Assert.Null(state.FindTargetEvaluation(null));
        Assert.Null(state.FindTargetEvaluation("net8.0"));
    }

    [Fact]
    public async Task EvaluateResourceTargets_ReturnsOneResolvedSingleTargetEvaluation()
    {
        using var directory = TestDirectory.Create();
        using var console = new FakeInMemoryConsole();
        await using var supervisor = CreateSupervisor(console);
        var project = Project(directory.Path);
        var targetPath = TestPathUtils.PathUnder(directory.Path, "bin", "Sample.Tests.dll");
        var expected = ResourceEvaluationJson("net10.0", "", targetPath);
        var runner = new ResourceEvaluationRunner(_ => expected);
        var inputs = CoverageResourceBuildInputs.Create(["--environment", "MODE=test"], "Release");

        var result = await CoverageRunDriverPreflight.EvaluateResourceTargetsAsync(
            project, "Release", directory.Path, runner, supervisor, inputs, CancellationToken.None);

        Assert.Equal(expected, Assert.Single(result));
        var request = Assert.Single(runner.Requests);
        Assert.Contains("-getItem:TestHostResource", request.Arguments);
        Assert.Contains("-getProperty:TargetPath", request.Arguments);
        Assert.Equal("test", request.EnvironmentOverrides!["MODE"]);
        Assert.DoesNotContain(request.Arguments, argument => argument.Contains("MODE=test", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EvaluateResourceTargets_UsesInnerEvaluationsForMultiTargetProjects()
    {
        using var directory = TestDirectory.Create();
        using var console = new FakeInMemoryConsole();
        await using var supervisor = CreateSupervisor(console);
        var project = Project(directory.Path);
        var runner = new ResourceEvaluationRunner(request =>
        {
            var framework = TargetFrameworkArgument(request.Arguments);
            return framework switch
            {
                null => ResourceEvaluationJson("", "net8.0;net10.0", ""),
                "net8.0" => ResourceEvaluationJson("net8.0", "net8.0;net10.0", TestPathUtils.PathUnder(directory.Path, "net8", "Sample.Tests.dll")),
                "net10.0" => ResourceEvaluationJson("net10.0", "net8.0;net10.0", TestPathUtils.PathUnder(directory.Path, "net10", "Sample.Tests.dll")),
                _ => throw new InvalidOperationException("Unexpected target framework."),
            };
        });
        var inputs = CoverageResourceBuildInputs.Create(["-p:Custom=kept"], "Debug");

        var result = await CoverageRunDriverPreflight.EvaluateResourceTargetsAsync(
            project, "Debug", directory.Path, runner, supervisor, inputs, CancellationToken.None);

        Assert.Equal(2, result.Count);
        Assert.Equal(3, runner.Requests.Count);
        Assert.Equal(new[] { "net8.0", "net10.0" }, runner.Requests.Skip(1).Select(request => TargetFrameworkArgument(request.Arguments)));
        Assert.All(runner.Requests, request => Assert.Contains("-property:Custom=kept", request.Arguments));
    }

    [Fact]
    public async Task EvaluateResourceTargets_UsesOnlyTheCallerSelectedInnerTarget()
    {
        using var directory = TestDirectory.Create();
        using var console = new FakeInMemoryConsole();
        await using var supervisor = CreateSupervisor(console);
        var project = Project(directory.Path);
        var runner = new ResourceEvaluationRunner(request =>
        {
            var framework = TargetFrameworkArgument(request.Arguments);
            return ResourceEvaluationJson(framework ?? "", "net8.0;net10.0",
                framework is null ? "" : TestPathUtils.PathUnder(directory.Path, framework, "Sample.Tests.dll"));
        });
        var inputs = CoverageResourceBuildInputs.Create(["--framework", "net10.0"], "Debug");

        var result = await CoverageRunDriverPreflight.EvaluateResourceTargetsAsync(
            project, "Debug", directory.Path, runner, supervisor, inputs, CancellationToken.None);

        Assert.Single(result);
        Assert.Equal(2, runner.Requests.Count);
        Assert.Equal("net10.0", TargetFrameworkArgument(runner.Requests[1].Arguments));
    }

    [Fact]
    public async Task ValidateAsync_ProjectsResourceItemsTargetPathAndEnvironmentToBothFrameworkEvaluations()
    {
        using var directory = TestDirectory.Create();
        using var console = new FakeInMemoryConsole();
        await using var supervisor = CreateSupervisor(console);
        var project = Project(directory.Path);
        var resolution = new CoverageProjectResolution(null, directory.Path, [project], []);
        var runner = new ResourceEvaluationRunner(request =>
        {
            var framework = TargetFrameworkArgument(request.Arguments);
            return framework is null || framework == "net10.0"
                ? CapabilityEvaluationJson(framework ?? "net10.0", "net8.0;net10.0")
                : CapabilityEvaluationJson(framework, "");
        });
        var inputs = CoverageResourceBuildInputs.Create(
            ["--framework", "net10.0", "--environment", "MODE=ci"], "Debug");

        await CoverageRunDriverPreflight.ValidateAsync(
            new(CoverageRunDriver.Collector, "Debug") { ResourceInputs = inputs, TestArguments = inputs.ExecutionArguments },
            resolution,
            runner,
            supervisor,
            CancellationToken.None);

        Assert.Equal(2, runner.Requests.Count);
        Assert.All(runner.Requests, request =>
        {
            Assert.Contains("-getItem:PackageReference", request.Arguments);
            Assert.Contains("-getItem:TestHostResource", request.Arguments);
            Assert.Contains("-getProperty:TargetPath", request.Arguments);
            Assert.Equal("ci", request.EnvironmentOverrides!["MODE"]);
        });
        Assert.Contains(runner.Requests[1].Arguments, argument => argument == "-property:TargetFramework=net10.0");
    }

    [Theory]
    [InlineData("-p:Custom=ci")]
    [InlineData("-p:Custom=ci", "--framework", "net10.0")]
    [InlineData("-p:targetframework=net10.0;Custom=ci")]
    public async Task ValidateAsync_ExactCollectorRestoreUsesTheProjectedBuildGraph(params string[] properties)
    {
        using var directory = TestDirectory.Create();
        using var console = new FakeInMemoryConsole();
        await using var supervisor = CreateSupervisor(console);
        var resolution = new CoverageProjectResolution(null, directory.Path, [Project(directory.Path)], []);
        var runner = new ResourceEvaluationRunner(_ => "{}");
        var inputs = CoverageResourceBuildInputs.Create(
            ["--runtime", "linux-x64", .. properties, "-e", "MODE=ci"], "Debug");

        // The fake deliberately fails the next capability query. The restore has already run.
        await Assert.ThrowsAsync<CoverageExecutionException>(() => CoverageRunDriverPreflight.ValidateAsync(
            new(CoverageRunDriver.Collector, "Debug", "10.0.1") { ResourceInputs = inputs, TestArguments = inputs.ExecutionArguments },
            resolution, runner, supervisor, CancellationToken.None));
        var restore = Assert.Single(runner.Requests, command => command.Arguments[0] == "restore");
        Assert.Contains("-property:RuntimeIdentifier=linux-x64", restore.Arguments);
        Assert.Contains("-property:Custom=ci", restore.Arguments);
        Assert.DoesNotContain(restore.Arguments, argument => argument.Contains("TargetFramework=", StringComparison.OrdinalIgnoreCase));
        Assert.All(inputs.EvaluationArguments, argument => Assert.Contains(argument, runner.Requests[1].Arguments));
        Assert.Equal("ci", restore.EnvironmentOverrides!["MODE"]);
    }

    [Theory]
    [InlineData("not-json")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("missing-target-path")]
    [InlineData("relative-target-path")]
    [InlineData("missing-resource-items")]
    public async Task EvaluateResourceTargets_RejectsUnresolvedEvaluation(string scenario)
    {
        using var directory = TestDirectory.Create();
        using var console = new FakeInMemoryConsole();
        await using var supervisor = CreateSupervisor(console);
        var project = Project(directory.Path);
        var json = scenario switch
        {
            "not-json" or "null" or "[]" => scenario,
            "missing-target-path" => ResourceEvaluationJson("net10.0", "", ""),
            "relative-target-path" => ResourceEvaluationJson("net10.0", "", "bin/Sample.Tests.dll"),
            _ => "{\"Properties\":{\"TargetFramework\":\"net10.0\",\"TargetPath\":\"/tmp/Sample.Tests.dll\"},\"Items\":{}}",
        };
        var runner = new ResourceEvaluationRunner(_ => json);
        var inputs = CoverageResourceBuildInputs.Create([], "Debug");

        await Assert.ThrowsAsync<InvalidDataException>(() => CoverageRunDriverPreflight.EvaluateResourceTargetsAsync(
            project, "Debug", directory.Path, runner, supervisor, inputs, CancellationToken.None));
    }

    private static CoverageRunProject Project(string root) => new(
        "Sample.Tests.csproj", TestPathUtils.PathUnder(root, "Sample.Tests.csproj"), "sample-tests", false);

    private static string ResourceEvaluationJson(string framework, string frameworks, string targetPath) =>
        JsonSerializer.Serialize(new
        {
            Properties = new
            {
                TargetFramework = framework,
                TargetFrameworks = frameworks,
                TestHosts = "",
                TargetDir = "",
                TargetPath = targetPath,
            },
            Items = new { TestHostResource = new[] { new { Identity = "postgres", Host = "db" } } },
        });

    private static string CapabilityEvaluationJson(string framework, string frameworks) =>
        JsonSerializer.Serialize(new
        {
            Properties = new
            {
                TestingPlatformDotnetTestSupport = "false",
                TargetFramework = framework,
                TargetFrameworks = frameworks,
                RunSettingsFilePath = "",
                Configuration = "Debug",
                TestHosts = "",
                TargetDir = "",
                TargetPath = "",
            },
            Items = new
            {
                PackageReference = new[] { new { Identity = "coverlet.collector" } },
                TestHostResource = Array.Empty<object>(),
            },
        });

    private static string? TargetFrameworkArgument(IReadOnlyList<string> arguments) =>
        arguments.FirstOrDefault(argument => argument.StartsWith("-property:TargetFramework=", StringComparison.Ordinal))?
            .Split('=', 2)[1];

    [Fact]
    public void Create_ResolvesOnlyCommandLinePathsAndRespectsQuotedPropertyValues()
    {
        using var directory = TestDirectory.Create();
        var inputs = CoverageResourceBuildInputs.Create(
            ["--artifacts-path", "results", "-p:DefineConstants=\"A;B\";Other=C%3BD"], "Release", directory.Path);
        Assert.Contains($"-property:ArtifactsPath={TestPathUtils.PathUnder(directory.Path, "results")}", inputs.EvaluationArguments);
        Assert.Contains("-property:DefineConstants=\"A;B\";Other=C%3BD", inputs.EvaluationArguments);
        Assert.Throws<FormatException>(() => CoverageResourceBuildInputs.Create(["-p:DefineConstants=\"A;B"], "Release"));
    }

    [Theory]
    [InlineData("-property:RunSettingsFilePath=selected.runsettings")]
    [InlineData("/p:runsettingsfilepath=selected.runsettings")]
    public void Create_ProjectsExplicitSettingsPropertiesConsistentlyForEnforcedRuns(string argument)
    {
        var inputs = CoverageResourceBuildInputs.Create([argument], "Release");
        Assert.Equal("-property:RunSettingsFilePath=selected.runsettings", Assert.Single(inputs.EvaluationArguments), ignoreCase: true);
        Assert.Equal([argument], inputs.BuildArguments);
        Assert.Equal([argument], inputs.ListingArguments);

        var mixed = argument + ";OutputPath=selected";
        var projected = CoverageResourceBuildInputs.Create([mixed], "Release");
        Assert.Equal([mixed], projected.BuildArguments);
        Assert.Contains("OutputPath=selected", Assert.Single(projected.EvaluationArguments), StringComparison.Ordinal);
    }

    [Fact]
    public void Create_ProjectsPropertyAliasesAndKeepsSettingsOnlyForListing()
    {
        var inputs = CoverageResourceBuildInputs.Create(
        [
            "-p", "TargetFramework=net8.0;OutDir=artifacts;Custom=kept;Custom=kept",
            "--property=Custom=kept", "--configuration=Debug", "--framework=net8.0",
            "--settings=runsettings.runsettings", "-s", "runsettings.runsettings", "--test-adapter-path=adapters",
            "--environment=MODE=", "-e", "MODE=", "--no-restore", "--version-suffix=preview",
            "--verbosity=minimal", "--interactive",
        ], "Debug");

        Assert.Equal("net8.0", inputs.TargetFramework);
        Assert.Contains("-property:TargetFramework=net8.0;OutDir=artifacts;Custom=kept;Custom=kept", inputs.EvaluationArguments);
        Assert.Contains("-property:Custom=kept", inputs.EvaluationArguments);
        Assert.Equal("", inputs.EnvironmentOverrides["MODE"]);
        Assert.True(inputs.NoRestore);
        Assert.False(inputs.NoBuild);
        Assert.Contains("--settings=runsettings.runsettings", inputs.ListingArguments);
        Assert.Contains("-s", inputs.ListingArguments);
        Assert.Contains("runsettings.runsettings", inputs.ListingArguments);
        Assert.Contains("--test-adapter-path=adapters", inputs.ListingArguments);
        Assert.DoesNotContain(inputs.BuildArguments, argument =>
            argument is "--settings" or "-s" or "runsettings.runsettings"
            || argument.StartsWith("--settings=", StringComparison.Ordinal));
        Assert.Contains("--version-suffix=preview", inputs.BuildArguments);
        Assert.Contains("-property:VersionSuffix=preview", inputs.EvaluationArguments);
        Assert.Contains(inputs.BuildArguments, argument => argument.StartsWith("--verbosity=", StringComparison.Ordinal));
        Assert.Contains("--interactive", inputs.BuildArguments);
    }

    [Theory]
    [InlineData("--self-contained", "false", "false")]
    [InlineData("--self-contained:False", null, "false")]
    [InlineData("--sc=false", null, "false")]
    [InlineData("--sc", null, "true")]
    [InlineData("--self-contained", "TRUE", "true")]
    public void Create_KeepsExplicitSelfContainedValuesConsistent(string flag, string? value, string expected)
    {
        string[] selection = value is null ? [flag] : [flag, value];
        var inputs = CoverageResourceBuildInputs.Create(
            ["--nologo", .. selection, "--version-suffix", "rc", "--", "--sc=false"], "Debug");

        string property = $"-property:SelfContained={expected}";
        Assert.Equal([.. selection, "--version-suffix", "rc"], inputs.BuildArguments);
        Assert.Equal(["--nologo", property, "-property:VersionSuffix=rc", "--", "--sc=false"], inputs.ExecutionArguments);
        Assert.Equal([property, "-property:VersionSuffix=rc"], inputs.ListingArguments);
        Assert.Contains(property, inputs.EvaluationArguments);
        Assert.Contains(property, inputs.RestoreArguments);
    }

    [Theory]
    [InlineData("--self-contained", "-property:SelfContained=true")]
    [InlineData("--no-self-contained", "-property:SelfContained=false")]
    public void Create_ProjectsSelfContainedSwitch(string option, string expectedProperty)
    {
        var inputs = CoverageResourceBuildInputs.Create([option, "--ucr"], "Debug");

        Assert.Contains(option, inputs.BuildArguments);
        Assert.Contains(expectedProperty, inputs.EvaluationArguments);
        Assert.Equal(RuntimeInformation.RuntimeIdentifier, inputs.RuntimeIdentifier);
        Assert.Contains($"-property:RuntimeIdentifier={RuntimeInformation.RuntimeIdentifier}", inputs.EvaluationArguments);
        Assert.Contains($"-property:RuntimeIdentifier={RuntimeInformation.RuntimeIdentifier}", inputs.ListingArguments);
    }

    [Fact]
    public void Create_RejectsMalformedArgumentsAndConflictingDuplicateProperties()
    {
        Assert.Throws<ArgumentNullException>(() => CoverageResourceBuildInputs.Create(null!, "Debug"));
        Assert.Throws<ArgumentNullException>(() => CoverageResourceBuildInputs.Create([], null!));
        Assert.Throws<FormatException>(() => CoverageResourceBuildInputs.Create([], " "));

        foreach (var arguments in new[]
        {
            new[] { "" }, new[] { "-p" }, new[] { "-p", "--" }, new[] { "-p", "NoEquals" },
            new[] { "-p", "Good=one;" }, new[] { "--settings=" }, new[] { "--environment", "invalid" },
            new[] { "@private.rsp" }, new[] { "-p", "Mode=one;Mode=two" },
        })
        {
            Assert.Throws<FormatException>(() => CoverageResourceBuildInputs.Create(arguments, "Debug"));
        }
    }

    [Theory]
    [InlineData(1, "failure")]
    [InlineData(0, null)]
    public async Task EvaluateResourceTargets_RejectsSingleTargetProcessFailure(int exitCode, string? standardOutput)
    {
        using var directory = TestDirectory.Create();
        using var console = new FakeInMemoryConsole();
        await using var supervisor = CreateSupervisor(console);
        var runner = new ResourceEvaluationRunner(_ => new CoverageRunProcessResult(
            exitCode, "evaluation failed", StandardOutput: standardOutput));

        var exception = await Assert.ThrowsAsync<InvalidDataException>(() => CoverageRunDriverPreflight.EvaluateResourceTargetsAsync(
            Project(directory.Path), "Debug", directory.Path, runner, supervisor,
            CoverageResourceBuildInputs.Create([], "Debug"), CancellationToken.None));

        Assert.Contains("resource target evaluation failed", exception.Message, StringComparison.Ordinal);
        Assert.Single(runner.Requests);
    }

    [Fact]
    public async Task EvaluateResourceTargets_RejectsSingleTargetFrameworkMismatch()
    {
        using var directory = TestDirectory.Create();
        using var console = new FakeInMemoryConsole();
        await using var supervisor = CreateSupervisor(console);
        var path = TestPathUtils.PathUnder(directory.Path, "bin", "Sample.Tests.dll");
        var runner = new ResourceEvaluationRunner(_ => ResourceEvaluationJson("net10.0", "", path));

        var exception = await Assert.ThrowsAsync<InvalidDataException>(() => CoverageRunDriverPreflight.EvaluateResourceTargetsAsync(
            Project(directory.Path), "Debug", directory.Path, runner, supervisor,
            CoverageResourceBuildInputs.Create(["--framework=net8.0"], "Debug"), CancellationToken.None));

        Assert.Contains("selected target framework could not be resolved", exception.Message, StringComparison.Ordinal);
        Assert.Single(runner.Requests);
    }

    [Theory]
    [InlineData("net12.0", "", "net8.0;net10.0", "selected target framework is not declared")]
    [InlineData("net10.0", "net8.0", "", "selected target framework does not match")]
    public async Task ValidateAsync_RejectsSelectedFrameworksOutsideCapabilityEvaluation(
        string selectedFramework, string singleFramework, string frameworks, string expectedMessage)
    {
        using var directory = TestDirectory.Create();
        using var console = new FakeInMemoryConsole();
        await using var supervisor = CreateSupervisor(console);
        var project = Project(directory.Path);
        var resolution = new CoverageProjectResolution(null, directory.Path, [project], []);
        var evaluatedFramework = frameworks.Length == 0 ? singleFramework : "";
        var runner = new ResourceEvaluationRunner(_ => CapabilityEvaluationJson(evaluatedFramework, frameworks));
        var inputs = CoverageResourceBuildInputs.Create(["--framework", selectedFramework], "Debug");

        var exception = await Assert.ThrowsAsync<CoverageExecutionException>(() => CoverageRunDriverPreflight.ValidateAsync(
            new(CoverageRunDriver.Collector, "Debug") { ResourceInputs = inputs, TestArguments = inputs.ExecutionArguments },
            resolution, runner, supervisor, CancellationToken.None));

        Assert.Contains(expectedMessage, exception.Message, StringComparison.Ordinal);
        Assert.Single(runner.Requests);
    }

    [Fact]
    public async Task EvaluateResourceTargets_PreservesCancellationAndRuntimeProperty()
    {
        using var directory = TestDirectory.Create();
        using var console = new FakeInMemoryConsole();
        await using var supervisor = CreateSupervisor(console);
        var inputs = CoverageResourceBuildInputs.Create(["-p:RuntimeIdentifier=linux-x64"], "Debug");
        Assert.Equal("linux-x64", inputs.RuntimeIdentifier);
        using var cancellation = new CancellationTokenSource();
        var runner = new ResourceEvaluationRunner(_ =>
        {
            cancellation.Cancel();
            return "";
        });

        var error = await Assert.ThrowsAsync<OperationCanceledException>(() => CoverageRunDriverPreflight.EvaluateResourceTargetsAsync(
            Project(directory.Path), "Debug", directory.Path, runner, supervisor, inputs, cancellation.Token));

        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.Contains("-property:RuntimeIdentifier=linux-x64", Assert.Single(runner.Requests).Arguments);
    }

    [Theory]
    [InlineData("empty-framework-list", 1, "declares no target frameworks")]
    [InlineData("unselected-framework", 1, "not declared by the project")]
    [InlineData("malformed-inner", 2, "unresolved MSBuild data")]
    [InlineData("wrong-inner-framework", 2, "selected target framework could not be resolved")]
    [InlineData("missing-inner-path", 2, "TargetPath is unresolved")]
    [InlineData("failed-inner-process", 2, "resource target evaluation failed")]
    public async Task EvaluateResourceTargets_RejectsMultiTargetFailures(string scenario, int expectedRequests, string expectedMessage)
    {
        using var directory = TestDirectory.Create();
        using var console = new FakeInMemoryConsole();
        await using var supervisor = CreateSupervisor(console);
        var frameworks = scenario == "empty-framework-list" ? ";;" : "net8.0;net10.0";
        var inputs = CoverageResourceBuildInputs.Create(
            scenario == "unselected-framework" ? ["--framework=net12.0"] : [], "Debug");
        var runner = new ResourceEvaluationRunner(request =>
        {
            var framework = TargetFrameworkArgument(request.Arguments);
            if (framework is null) return Output(ResourceEvaluationJson("", frameworks, ""));
            if (scenario == "failed-inner-process") return new CoverageRunProcessResult(1, "failure");
            return scenario switch
            {
                "malformed-inner" => Output("not-json"),
                "wrong-inner-framework" => Output(ResourceEvaluationJson("net10.0", frameworks,
                    TestPathUtils.PathUnder(directory.Path, "net8", "Sample.Tests.dll"))),
                "missing-inner-path" => Output(ResourceEvaluationJson("net8.0", frameworks, "relative/Sample.Tests.dll")),
                _ => Output(ResourceEvaluationJson("net8.0", frameworks,
                    TestPathUtils.PathUnder(directory.Path, "net8", "Sample.Tests.dll"))),
            };
        });

        var exception = await Assert.ThrowsAsync<InvalidDataException>(() => CoverageRunDriverPreflight.EvaluateResourceTargetsAsync(
            Project(directory.Path), "Debug", directory.Path, runner, supervisor, inputs, CancellationToken.None));

        Assert.Contains(expectedMessage, exception.Message, StringComparison.Ordinal);
        Assert.Equal(expectedRequests, runner.Requests.Count);
    }

    private static CoverageRunProcessResult Output(string output) =>
        new(0, output, StandardOutput: output);

    /// <summary>Runs successful JSON queries and explicit process outcomes with the same lease and cancellation handling.</summary>
    private sealed class ResourceEvaluationRunner(
        Func<CoverageRunProcessRequest, CoverageRunProcessResult> resultFactory) : ICoverageRunProcessRunner
    {
        public ResourceEvaluationRunner(Func<CoverageRunProcessRequest, string> outputFactory)
            : this(request => Output(outputFactory(request)))
        {
        }

        public List<CoverageRunProcessRequest> Requests { get; } = [];

        public Task<CoverageRunProcessResult> RunAsync(CoverageRunProcessRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            request.Lease.Complete(processExited: true);
            var result = resultFactory(request);
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(result);
        }
    }
}
