using System.Text.Json;
using System.Xml.Linq;
using CliWrap;
using CliWrap.Buffered;
using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.Evidence.Cli;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Coverage;
using ForgeTrust.AppSurface.Evidence.Planner;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Cli.Tests;

/// <summary>Exercises the test producer against real VSTest discovery, execution and framework configuration providers.</summary>
public sealed class DotnetCliTestRunSourceSdkTests
{
    private const string DotNetKey = "DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE";
    private const string InlineDefault = "RunConfiguration.EnvironmentVariables." + DotNetKey + "=false";
    private const string SelectedFilter = "FullyQualifiedName~Cases.Selected_host|FullyQualifiedName~Cases.Selected_second";

    [Fact]
    public async Task ProjectInlineSettings_ShouldBeRefusedBeforeRestoreAndAllowAnEmptyValue()
    {
        using var directory = TestDirectory.Create();
        File.WriteAllText(TestPathUtils.PathUnder(directory.Path, "Directory.Build.props"), "<Project />");
        File.WriteAllText(TestPathUtils.PathUnder(directory.Path, "Directory.Build.targets"), "<Project />");
        var path = TestPathUtils.PathUnder(directory.Path, "Inline.Tests.csproj");
        const string inlineSettings = "RunConfiguration.EnvironmentVariables.DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE=true;RunConfiguration.EnvironmentVariables.PRIVATE_MARKER=preserve";
        const string projectTemplate = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <VSTestCLIRunSettings Condition="'$(Configuration)' == 'Release'">{0}</VSTestCLIRunSettings>
              </PropertyGroup>
              <Target Name="NeverRun" BeforeTargets="Restore;Build"><Error Text="Unexpected target" /></Target>
            </Project>
            """;
        var project = new TestRunProject("Inline.Tests.csproj", path, null);
        var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } host ? host : "dotnet";
        var runner = new EvaluationOnlyRunner();
        var source = new DotnetCliTestRunSource(runner, dotnet, "Release");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));

        File.WriteAllText(path, string.Format(System.Globalization.CultureInfo.InvariantCulture, projectTemplate, inlineSettings));
        var refused = await source.EvaluateAsync(project, timeout.Token);
        Assert.Equal(TestRunReason.RunSettingsUnsupported, refused.Failure);
        Assert.Equal("VSTestCLIRunSettings is set", refused.Detail);
        Assert.DoesNotContain(inlineSettings, string.Join(' ', refused.Command) + refused.Detail, StringComparison.Ordinal);

        File.WriteAllText(path, string.Format(System.Globalization.CultureInfo.InvariantCulture, projectTemplate, string.Empty));
        var accepted = await source.EvaluateAsync(project, timeout.Token);
        Assert.Null(accepted.Failure);
        Assert.Null(accepted.Detail);
        Assert.Equal(2, runner.Requests.Count);
        Assert.All(runner.Requests, request => Assert.Equal("msbuild", request.Arguments[0]));
        Assert.False(Directory.Exists(TestPathUtils.PathUnder(directory.Path, "obj")));
    }

    [Fact]
    public async Task FilteredDiscoveryAndResults_ShouldUseTheSameReloadPolicyAndIdentities()
    {
        using var directory = TestDirectory.Create();
        var project = WriteFixture(directory.Path);
        var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } host ? host : "dotnet";
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var runner = new BoundedChildProcessRunner();
        var build = await runner.RunAsync(
            new ChildProcessRequest(dotnet, ["build", project, "-c", "Debug", "--disable-build-servers"], directory.Path), timeout.Token);
        Assert.True(build.Started && build.ExitCode == 0 && !build.OutputIncomplete, build.StandardOutput + build.StandardError);

        List<Scenario> scenarios =
        [
            new("default", null, null, false, false),
            new("dotnet-on", "true", null, true, true),
            new("dotnet-off", "false", null, false, false),
            new("web-on", null, "true", true, true),
            new("web-off", null, "false", true, false),
            new("dotnet-wins", "false", "true", false, false),
        ];
        if (!OperatingSystem.IsWindows()) scenarios.Add(new("conflict", "true", null, false, false, Conflict: true));

        foreach (var scenario in scenarios)
        {
            var report = TestPathUtils.PathUnder(directory.Path, scenario.Name + ".json");
            var results = await RunHarness(dotnet, project, report, scenario, timeout.Token);
            if (scenario.Conflict)
            {
                var conflict = Assert.Single(results);
                Assert.Equal("BuildFailed", conflict.Reason);
                Assert.Equal("DiscoveryFailed", conflict.ListingFailure);
                Assert.Equal("RunAborted", conflict.RunFailure);
                Assert.Equal(3, conflict.Hint!.Length);
                Assert.All(conflict.Hint, action => Assert.Contains("Remove conflicting reload aliases", action, StringComparison.Ordinal));
                Assert.False(conflict.StaleStartedProcess);
                continue;
            }
            var selected = Assert.Single(results, static result => result.Case == "selected");
            Assert.Equal("Complete", selected.Reason);
            Assert.Equal(
                ["Fixture.Tests.Cases.Selected_host", "Fixture.Tests.Cases.Selected_second"],
                selected.Listing.Order(StringComparer.Ordinal));
            Assert.Equal(selected.Listing.Order(StringComparer.Ordinal), selected.Results.Select(static result => result.Identity).Order(StringComparer.Ordinal));
            Assert.All(selected.Results, static result => Assert.Equal("Passed", result.Outcome));
            AssertCommands(selected, SelectedFilter, scenario.Name == "default", dotnet);
            Assert.Equal("ResultsMissingOrStale", selected.StaleFailure);
            Assert.False(selected.StaleStartedProcess);

            if (scenario.Name != "default")
            {
                Assert.Single(results);
                continue;
            }

            var duplicate = Assert.Single(results, static result => result.Case == "duplicate");
            Assert.Equal(["duplicate name", "duplicate name"], duplicate.Listing);
            Assert.Equal(["duplicate name", "duplicate name"], duplicate.Results.Select(static result => result.Identity));
            Assert.Equal("AmbiguousIdentity", duplicate.Reason);
            AssertCommands(duplicate, "FullyQualifiedName~Cases.Duplicate", true, dotnet);

            var failed = Assert.Single(results, static result => result.Case == "failed");
            Assert.Equal("TestsFailed", failed.Reason);
            Assert.Equal("Failed", Assert.Single(failed.Results).Outcome);
            AssertCommands(failed, "FullyQualifiedName~Cases.Failure", true, dotnet);

            var empty = Assert.Single(results, static result => result.Case == "empty");
            Assert.Empty(empty.Listing);
            Assert.Empty(empty.Results);
            Assert.Equal("EmptyDiscovery", empty.Reason);
            Assert.Null(empty.RunCommand);
            Assert.Null(empty.ListingFailure);
            Assert.NotNull(empty.ListCommand);
            AssertPolicy(empty.ListCommand!, true);
            Assert.Contains("FullyQualifiedName~Cases.Absent", empty.ListCommand!);
            Assert.Contains("--list-tests", empty.ListCommand!);
        }
    }

    private static void AssertCommands(Observation observation, string filter, bool inline, string dotnet)
    {
        Assert.Null(observation.ListingFailure);
        Assert.Null(observation.RunFailure);
        var list = AssertPolicy(observation.ListCommand!, inline);
        var run = AssertPolicy(observation.RunCommand!, inline);
        Assert.Equal(["--filter", filter], list.SkipWhile(static argument => argument != "--filter").Take(2));
        Assert.Equal("--list-tests", list[^1]);
        Assert.Equal(["--logger", "trx;LogFileName=results.trx", "--results-directory"], run.TakeLast(4).Take(3));
        Assert.Equal(list[..^1], run[..^4]);
        var suffix = inline ? new[] { "--", InlineDefault } : [];
        Assert.Equal([dotnet, .. list[..^1], .. suffix], observation.Hint!);
    }

    private static string[] AssertPolicy(string[] arguments, bool inline)
    {
        var separator = Array.IndexOf(arguments, "--");
        if (!inline)
        {
            Assert.Equal(-1, separator);
            Assert.DoesNotContain(arguments, static argument => argument.Contains(DotNetKey, StringComparison.Ordinal));
            return arguments;
        }

        Assert.True(separator >= 0);
        Assert.Equal(["--", InlineDefault], arguments[separator..]);
        return arguments[..separator];
    }

    // Only the child receives these environment changes. The test process and its other tests retain their values.
    private static async Task<Observation[]> RunHarness(string dotnet, string project, string report, Scenario scenario, CancellationToken cancellationToken)
    {
        var environment = TestHostDefaults.ChildEnvironment(scenario.DotNet, scenario.Web);
        environment["FIXTURE_GENERIC"] = scenario.Generic ? "true" : "false";
        environment["FIXTURE_WEB"] = scenario.WebExpected ? "true" : "false";
        environment["FIXTURE_SCENARIO"] = scenario.Name;
        environment["FIXTURE_PROJECT"] = project;
        environment["FIXTURE_REPORT"] = report;
        environment["FIXTURE_DOTNET"] = dotnet;
        if (scenario.Conflict) environment["dotnet_hostbuilder__reloadconfigonchange"] = "false";

        var root = Path.GetDirectoryName(project)!;
        var harness = TestPathUtils.PathUnder(root, "bin", "Debug", "net10.0", "ForgeTrust.AppSurface.Cli.Tests.dll");
        var result = await global::CliWrap.Cli.Wrap(dotnet)
            .WithArguments([harness])
            .WithWorkingDirectory(root)
            .WithEnvironmentVariables(environment)
            .WithValidation(CommandResultValidation.None)
            .ExecuteBufferedAsync(cancellationToken);
        Assert.True(result.ExitCode == 0 && File.Exists(report), scenario.Name + Environment.NewLine + result.StandardOutput + result.StandardError);
        return JsonSerializer.Deserialize<Observation[]>(await File.ReadAllTextAsync(report, cancellationToken))!;
    }

    private static string WriteFixture(string root)
    {
        // Isolate the generated project from any repository-wide build or package settings.
        File.WriteAllText(TestPathUtils.PathUnder(root, "Directory.Build.props"), "<Project />");
        File.WriteAllText(TestPathUtils.PathUnder(root, "Directory.Build.targets"), "<Project />");
        File.WriteAllText(TestPathUtils.PathUnder(root, "Directory.Packages.props"), "<Project />");
        var project = TestPathUtils.PathUnder(root, "Fixture.Tests.csproj");
        var references = new[]
        {
            typeof(DotnetCliTestRunSource).Assembly, typeof(TestReloadSnapshot).Assembly,
            typeof(EvidenceProducerOutcome).Assembly, typeof(EvidencePlanner).Assembly, typeof(PathUtils).Assembly,
            typeof(TestPathUtils).Assembly,
        };
        var document = new XElement("Project", new XAttribute("Sdk", "Microsoft.NET.Sdk"),
            new XElement("PropertyGroup",
                new XElement("TargetFramework", "net10.0"),
                new XElement("AssemblyName", "ForgeTrust.AppSurface.Cli.Tests"),
                new XElement("OutputType", "Exe"),
                new XElement("GenerateProgramFile", "false"),
                new XElement("UseAppHost", "false"),
                new XElement("IsPackable", "false"),
                new XElement("Nullable", "enable"),
                new XElement("ImplicitUsings", "enable")),
            new XElement("ItemGroup",
                new XElement("FrameworkReference", new XAttribute("Include", "Microsoft.AspNetCore.App")),
                SdkTestPackageVersions.TestReferences(),
                references.Select(static assembly => new XElement("Reference", new XAttribute("Include", assembly.GetName().Name!),
                    new XElement("HintPath", assembly.Location)))));
        File.WriteAllText(project, document.ToString());
        File.WriteAllText(TestPathUtils.PathUnder(root, "Fixture.cs"), FixtureSource);
        return project;
    }

    private sealed record Scenario(string Name, string? DotNet, string? Web, bool Generic, bool WebExpected, bool Conflict = false);

    private sealed class EvaluationOnlyRunner : IChildProcessRunner
    {
        private readonly BoundedChildProcessRunner _inner = new();

        public List<ChildProcessRequest> Requests { get; } = [];

        public Task<ChildProcessResult> RunAsync(ChildProcessRequest request, CancellationToken cancellationToken)
        {
            Assert.Equal("msbuild", request.Arguments[0]);
            Requests.Add(request);
            return _inner.RunAsync(request, cancellationToken);
        }
    }

    private sealed record ObservedResult(string Identity, string Outcome);

    private sealed record Observation(
        string Case, string[] Listing, string? ListingFailure, string[]? ListCommand, string[]? RunCommand,
        string[]? Hint, ObservedResult[] Results, string? RunFailure, string Reason, string? StaleFailure, bool StaleStartedProcess);

    // Each environment needs a fresh process. Start the fixture's own entry point directly, leaving
    // VSTest discovery and execution to the production commands that select Cases.
    private const string FixtureSource = """
        using System.Text.Json;
        using ForgeTrust.AppSurface.Evidence.Cli;
        using ForgeTrust.AppSurface.Testing;
        using Microsoft.AspNetCore.Builder;
        using Microsoft.Extensions.Configuration.Json;
        using Microsoft.Extensions.Hosting;
        using Xunit;

        namespace Fixture.Tests;

        public sealed class Cases
        {
            [Fact]
            public void Selected_host()
            {
                var generic = Host.CreateApplicationBuilder();
                var web = WebApplication.CreateBuilder();
                using var genericConfiguration = generic.Configuration;
                using var webConfiguration = web.Configuration;
                var genericSources = genericConfiguration.Sources.OfType<JsonConfigurationSource>().ToArray();
                var webSources = webConfiguration.Sources.OfType<JsonConfigurationSource>().ToArray();
                Assert.NotEmpty(genericSources);
                Assert.NotEmpty(webSources);
                Assert.All(genericSources, source => Assert.Equal(bool.Parse(Environment.GetEnvironmentVariable("FIXTURE_GENERIC")!), source.ReloadOnChange));
                Assert.All(webSources, source => Assert.Equal(bool.Parse(Environment.GetEnvironmentVariable("FIXTURE_WEB")!), source.ReloadOnChange));
            }

            [Fact] public void Selected_second() { }
            [Fact(DisplayName = "duplicate name")] public void Duplicate_one() { }
            [Fact(DisplayName = "duplicate name")] public void Duplicate_two() { }
            [Fact] public void Failure() => Assert.True(false);
            [Fact] public void Excluded_failure() => Assert.True(false);
        }

        public static class Harness
        {
            public static async Task<int> Main()
            {
                try
                {
                    await ExerciseAsync();
                    return 0;
                }
                catch (Exception error)
                {
                    Console.Error.WriteLine(error);
                    return 1;
                }
            }

            private static async Task ExerciseAsync()
            {
                var path = Environment.GetEnvironmentVariable("FIXTURE_PROJECT")!;
                var report = Environment.GetEnvironmentVariable("FIXTURE_REPORT")!;
                var dotnet = Environment.GetEnvironmentVariable("FIXTURE_DOTNET")!;
                var runner = new RecordingRunner();
                var source = new DotnetCliTestRunSource(runner, dotnet, "Debug");
                // Filters change discovery and execution only. Evaluate once per project and environment.
                var project = new TestRunProject("Fixture.Tests.csproj", path, null);
                var evaluation = await source.EvaluateAsync(project, CancellationToken.None);
                if (Environment.GetEnvironmentVariable("FIXTURE_SCENARIO") == "conflict")
                {
                    var count = runner.Requests.Count;
                    var listing = await source.DiscoverAsync(project, CancellationToken.None);
                    var result = await source.RunAsync(project, TestPathUtils.PathUnder(Path.GetDirectoryName(report)!, "conflict-results"), CancellationToken.None);
                    await File.WriteAllTextAsync(report, JsonSerializer.Serialize(new[]
                    {
                        new
                        {
                            Case = "conflict",
                            Listing = listing.Identities,
                            ListingFailure = listing.Step.Failure?.ToString(),
                            ListCommand = (string[]?)null,
                            RunCommand = (string[]?)null,
                            Hint = new[] { evaluation.NextAction, listing.Step.NextAction, result.Step.NextAction },
                            Results = Array.Empty<object>(),
                            RunFailure = result.Step.Failure?.ToString(),
                            Reason = evaluation.Failure?.ToString(),
                            StaleFailure = (string?)null,
                            StaleStartedProcess = runner.Requests.Count != count,
                        },
                    }));
                    return;
                }
                Assert.Null(evaluation.Failure);
                var cases = new List<(string Name, string Filter)>
                {
                    ("selected", "FullyQualifiedName~Cases.Selected_host|FullyQualifiedName~Cases.Selected_second"),
                };
                if (Environment.GetEnvironmentVariable("FIXTURE_SCENARIO") == "default")
                {
                    cases.Add(("duplicate", "FullyQualifiedName~Cases.Duplicate"));
                    cases.Add(("failed", "FullyQualifiedName~Cases.Failure"));
                    cases.Add(("empty", "FullyQualifiedName~Cases.Absent"));
                }

                var observations = new List<object>();
                foreach (var (name, filter) in cases)
                {
                    var filtered = project with { Filter = filter };
                    var inventory = await source.DiscoverAsync(filtered, CancellationToken.None);
                    var listCommand = runner.Requests[^1].Arguments;
                    TestRunResults? run = null;
                    TestRunResults? stale = null;
                    IReadOnlyList<string>? runCommand = null;
                    var staleStartedProcess = false;
                    if (inventory.Step.Failure is null && inventory.Identities.Count > 0)
                    {
                        var results = TestPathUtils.PathUnder(Path.GetDirectoryName(report)!, Path.GetFileNameWithoutExtension(report) + "-" + name);
                        run = await source.RunAsync(filtered, results, CancellationToken.None);
                        runCommand = runner.Requests[^1].Arguments;
                        var count = runner.Requests.Count;
                        stale = await source.RunAsync(filtered, results, CancellationToken.None);
                        staleStartedProcess = runner.Requests.Count != count;
                    }
                    var reconciliation = TestRunReconciler.Reconcile(inventory.Identities, run?.Results ?? [], 1);
                    observations.Add(new
                    {
                        Case = name,
                        Listing = inventory.Identities,
                        ListingFailure = inventory.Step.Failure?.ToString(),
                        ListCommand = listCommand,
                        RunCommand = runCommand,
                        Hint = run?.Step.Command,
                        Results = run?.Results.Select(result => new { result.Identity, Outcome = result.Outcome.ToString() }).ToArray() ?? [],
                        RunFailure = run?.Step.Failure?.ToString(),
                        Reason = reconciliation.Reason.ToString(),
                        StaleFailure = stale?.Step.Failure?.ToString(),
                        StaleStartedProcess = staleStartedProcess,
                    });
                }
                Assert.Single(runner.Requests, request => request.Arguments[0] == "msbuild");
                await File.WriteAllTextAsync(report, JsonSerializer.Serialize(observations));
            }
        }

        internal sealed class RecordingRunner : IChildProcessRunner
        {
            private readonly BoundedChildProcessRunner _inner = new();
            public List<ChildProcessRequest> Requests { get; } = [];
            public Task<ChildProcessResult> RunAsync(ChildProcessRequest request, CancellationToken cancellationToken)
            {
                Requests.Add(request);
                return _inner.RunAsync(request, cancellationToken);
            }
        }
        """;
}
