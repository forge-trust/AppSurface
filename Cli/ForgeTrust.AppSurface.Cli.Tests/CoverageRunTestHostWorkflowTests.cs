using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using CliFx.Infrastructure;
using ForgeTrust.AppSurface.Evidence.Coverage;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Cli.Tests;

public sealed partial class CoverageRunTestHostWorkflowTests
{
    [Fact]
    public async Task RunAsync_RunsEachHostOnItsOwnOutputCopyAndPublishesOneProjectReport()
    {
        using var fixture = Fixture.Create();
        var runner = fixture.Runner();
        using var console = new FakeInMemoryConsole();

        var result = await fixture.Workflow(runner).RunAsync(
            fixture.Request(testResults: CoverageRunTestResultFormat.Junit) with { TestHostParallelism = 2 },
            console,
            CancellationToken.None);

        Assert.True(result.Success);
        var listings = runner.Commands.Where(command => command.Contains("--list-tests")).ToArray();
        Assert.Equal(4, listings.Length);
        Assert.Equal(4, runner.ListingLanguages.Count);
        Assert.All(runner.ListingLanguages, language => Assert.Equal("en", language));
        Assert.Equal(
            [null, "TestHost!=a&TestHost!=b", "TestHost=a", "TestHost=b"],
            listings.Select(Filter).OrderBy(filter => filter, StringComparer.Ordinal));
        var tests = runner.Commands.Where(command => command.Contains("--collect:XPlat Code Coverage")).ToArray();
        Assert.Equal(3, tests.Length);
        Assert.All(listings.Concat(tests), command =>
        {
            Assert.Single(command, token => token == "--");
            Assert.Equal(CoverageReloadPlan.InlineDefault, command[^1]);
        });
        Assert.Equal(["TestHost!=a&TestHost!=b", "TestHost=a", "TestHost=b"], tests.Select(Filter).OrderBy(filter => filter, StringComparer.Ordinal));
        foreach (var test in tests)
        {
            Assert.Contains("--no-build", test);
            Assert.Contains("DataCollectionRunSettings.DataCollectors.DataCollector.Configuration.Format=json,cobertura", test);
            var copy = Assert.Single(test, argument => argument.StartsWith("-p:OutDir=", StringComparison.Ordinal))["-p:OutDir=".Length..];
            Assert.StartsWith(TestPathUtils.PathUnder(fixture.Root, "tests", "Sample.Tests", "bin.host-"), copy, StringComparison.Ordinal);
            Assert.EndsWith($"{Path.DirectorySeparatorChar}Debug{Path.DirectorySeparatorChar}net10.0{Path.DirectorySeparatorChar}", copy, StringComparison.Ordinal);
            Assert.False(Directory.Exists(copy));
            Assert.Contains(copy, runner.CopiesSeen);
        }

        Assert.Equal(3, tests.Select(test => test.Single(argument => argument.StartsWith("-p:OutDir=", StringComparison.Ordinal))).Distinct().Count());
        Assert.Equal(["bin"], Directory.GetDirectories(TestPathUtils.PathUnder(fixture.Root, "tests", "Sample.Tests")).Select(Path.GetFileName));

        var projectDirectory = Assert.Single(Directory.GetDirectories(TestPathUtils.PathUnder(fixture.Output, "projects")));
        var report = XDocument.Load(TestPathUtils.PathUnder(projectDirectory, "coverage.cobertura.xml")).Root!;
        Assert.Equal("6", (string?)report.Descendants("line").First().Attribute("hits"));
        Assert.Equal("1", (string?)report.Attribute("lines-covered"));
        foreach (var host in new[] { "default", "a", "b" })
        {
            Assert.True(File.Exists(TestPathUtils.PathUnder(projectDirectory, "hosts", host, "dotnet-test.log")));
            Assert.True(File.Exists(TestPathUtils.PathUnder(projectDirectory, "hosts", host, "list-tests.log")));
            Assert.False(File.Exists(TestPathUtils.PathUnder(projectDirectory, "hosts", host, "coverage.cobertura.xml")));
            Assert.Single(Directory.GetFiles(TestPathUtils.PathUnder(projectDirectory, "hosts", host), "coverage.json", SearchOption.AllDirectories));
        }

        // A clean run leaves one Cobertura report per project, as a project without hosts does; the evidence
        // validator refuses a project directory that holds more.
        Assert.Equal(
            [TestPathUtils.PathUnder(projectDirectory, "coverage.cobertura.xml")],
            Directory.GetFiles(projectDirectory, "coverage.cobertura.xml", SearchOption.AllDirectories));

        Assert.True(File.Exists(TestPathUtils.PathUnder(projectDirectory, "hosts", "_all", "list-tests.log")));

        var log = File.ReadAllText(TestPathUtils.PathUnder(projectDirectory, "dotnet-test.log"));
        Assert.Contains("--- test host default (exit 0, ", log, StringComparison.Ordinal);
        Assert.Contains("2 tests listed) ---", log, StringComparison.Ordinal);
        Assert.Contains("output of TestHost=a", log, StringComparison.Ordinal);

        using var timings = JsonDocument.Parse(File.ReadAllText(TestPathUtils.PathUnder(fixture.Output, "timings.json")));
        var row = timings.RootElement.GetProperty("projects")[0];
        Assert.Equal(0, row.GetProperty("exitCode").GetInt32());
        Assert.Matches("^projects/[^/]+/collector-results/[0-9a-f]{32}$", row.GetProperty("invocationDirectory").GetString());
        var hosts = row.GetProperty("hosts").EnumerateArray().ToArray();
        Assert.Equal(["default", "a", "b"], hosts.Select(host => host.GetProperty("host").GetString()));
        Assert.Equal([2, 1, 1], hosts.Select(host => host.GetProperty("listedTests").GetInt32()));
        Assert.All(hosts, host => Assert.Matches("^projects/[^/]+/hosts/[^/]+/dotnet-test.log$", host.GetProperty("log").GetString()));
        Assert.Equal(1, timings.RootElement.GetProperty("artifacts").GetProperty("coverageFiles").GetInt32());

        var junit = XDocument.Load(Assert.Single(Directory.GetFiles(fixture.Output, "junit-coverage-*.xml"))).Root!;
        Assert.Equal(3, junit.Elements("testsuite").Count());
        Assert.Contains("runs 3 hosts (default, a, b), at most 2 at once", console.ReadOutputString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAsync_ParallelHostListingsAndCollectionKeepExplicitEnvironment(bool limitResources)
    {
        using var fixture = Fixture.Create();
        var runner = limitResources ? fixture.ResourceRunner() : fixture.Runner();
        using var console = new FakeInMemoryConsole();
        const string setting = "DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE=true";
        var request = fixture.Request() with { TestArguments = ["--environment", setting, "--verbosity", "normal"] };
        if (limitResources)
            request = request with { ResourceCapacities = new Dictionary<string, int> { ["postgres"] = 1 } };

        var result = await fixture.Workflow(runner).RunAsync(request, console, CancellationToken.None);

        Assert.True(result.Success);
        var launches = runner.Commands.Where(command => command[0] == "test").ToArray();
        Assert.Equal(7, launches.Length);
        Assert.All(launches, command =>
        {
            Assert.Single(command, argument => argument == "--environment");
            Assert.Single(command, argument => argument == setting);
            Assert.DoesNotContain(CoverageReloadPlan.InlineDefault, command);
            Assert.Equal(!command.Contains("--list-tests"), command.Contains("--verbosity"));
        });
    }

    [Fact]
    public async Task RunAsync_RefreshesHostSelectionAndSettingsTogetherAfterBuild()
    {
        using var fixture = Fixture.Create();
        var runner = fixture.Runner();
        using var console = new FakeInMemoryConsole();
        var path = TestPathUtils.PathUnder(fixture.Root, "generated.runsettings");
        File.WriteAllText(path, "<RunSettings />");
        runner.ProjectsWithoutHosts.Add(fixture.Project);
        runner.AfterBuild = () =>
        {
            runner.ProjectsWithoutHosts.Clear();
            File.WriteAllText(path, CoverageRunSettingsFixture.Settings("DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE", "true"));
        };
        var property = "--p:RunSettingsFilePath=" + path;
        var request = fixture.Request() with { Build = true, NoBuild = false, TestArguments = [property] };

        var result = await fixture.Workflow(runner).RunAsync(request, console, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Single(runner.Commands, command => command[0] == "build");
        var launches = runner.Commands.Where(command => command[0] == "test").ToArray();
        Assert.Equal(4, launches.Count(command => command.Contains("--list-tests")));
        Assert.Equal(3, launches.Count(command => command.Contains("--collect:XPlat Code Coverage")));
        Assert.All(launches, command =>
        {
            Assert.Contains(property, command);
            Assert.DoesNotContain(CoverageReloadPlan.InlineDefault, command);
        });
    }

    public static TheoryData<string, string> StepAsideCases => new()
    {
        { "off", "--no-test-hosts" },
        { "msbuild", "the msbuild coverage driver runs one host" },
        { "one-host", "--test-host-parallelism 1 allows one test process" },
        { "small-machine", "automatic --test-host-parallelism allows one test process on this machine" },
        { "builds", "tests build their own output" },
        { "filter", "a test argument already selects tests or sets their output" },
        { "output", "a test argument already selects tests or sets their output" },
        { "joined-output", "a test argument already selects tests or sets their output" },
        { "logger", "a --logger writes one fixed file" },
    };

    [Theory]
    [MemberData(nameof(StepAsideCases))]
    public async Task RunAsync_RunsOneHostWhenHostsDoNotApply(string scenario, string reason)
    {
        using var fixture = Fixture.Create();
        var runner = fixture.Runner();
        using var console = new FakeInMemoryConsole();
        var request = fixture.Request();
        request = scenario switch
        {
            "off" => request with { TestHosts = false },
            "msbuild" => request with { CoverageDriver = CoverageRunDriver.Msbuild },
            "one-host" => request with { TestHostParallelism = 1 },
            "small-machine" => request,
            "builds" => request with { NoBuild = false },
            "output" => request with { TestArguments = ["-o", TestPathUtils.PathUnder(fixture.Root, "elsewhere")] },
            "joined-output" => request with { TestArguments = ["-o=" + TestPathUtils.PathUnder(fixture.Root, "elsewhere")] },
            "logger" => request with { Loggers = [$"junit;LogFilePath={TestPathUtils.PathUnder(fixture.Root, "caller-junit.xml")}"] },
            _ => request with { TestArguments = ["--filter", "Category=Fast"] },
        };

        var result = await fixture.Workflow(runner, processorCount: scenario == "small-machine" ? 3 : 6).RunAsync(request, console, CancellationToken.None);

        Assert.True(result.Success);
        Assert.DoesNotContain(runner.Commands, command => command.Contains("--list-tests"));
        var test = Assert.Single(runner.Commands, command => command[0] == "test");
        Assert.DoesNotContain(test, argument => argument.StartsWith("-p:OutDir=", StringComparison.Ordinal));
        Assert.DoesNotContain(test, argument => argument.Contains("json,cobertura", StringComparison.Ordinal));
        Assert.Contains($"runs in one host ({reason}).", console.ReadOutputString(), StringComparison.Ordinal);
        using var timings = JsonDocument.Parse(File.ReadAllText(TestPathUtils.PathUnder(fixture.Output, "timings.json")));
        Assert.Equal(JsonValueKind.Null, timings.RootElement.GetProperty("projects")[0].GetProperty("hosts").ValueKind);
    }

    [Fact]
    public async Task RunAsync_AnExclusiveProjectIsBoundByTestHostParallelismOnly()
    {
        using var fixture = Fixture.Create();
        var runner = fixture.Runner();
        using var console = new FakeInMemoryConsole();

        var result = await fixture.Workflow(runner).RunAsync(
            fixture.Request() with { Parallelism = 1, ExclusiveTestProjects = ["Sample.Tests.csproj"] },
            console,
            CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(3, runner.Commands.Count(command => command.Contains("--collect:XPlat Code Coverage")));
        Assert.Contains("at most 3 at once", console.ReadOutputString(), StringComparison.Ordinal);

        using var single = Fixture.Create();
        var singleRunner = single.Runner();
        using var singleConsole = new FakeInMemoryConsole();
        await single.Workflow(singleRunner).RunAsync(
            single.Request() with { Parallelism = 1, TestHostParallelism = 1, ExclusiveTestProjects = ["Sample.Tests.csproj"] },
            singleConsole,
            CancellationToken.None);
        Assert.Contains("runs in one host (--test-host-parallelism 1 allows one test process).", singleConsole.ReadOutputString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_TheOnlyProjectOfARunIsBoundByTestHostParallelismOnly()
    {
        using var fixture = Fixture.Create();
        var runner = fixture.Runner();
        using var console = new FakeInMemoryConsole();

        var result = await fixture.Workflow(runner).RunAsync(fixture.Request() with { Parallelism = 1 }, console, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(3, runner.Commands.Count(command => command.Contains("--collect:XPlat Code Coverage")));
        Assert.Contains("runs 3 hosts (default, a, b), at most 3 at once", console.ReadOutputString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_ANonExclusiveProjectAmongSeveralStaysInOneHostWhenParallelismIsOne()
    {
        using var fixture = Fixture.Create();
        var second = TestPathUtils.PathUnder(fixture.Root, "tests", "Other.Tests", "Other.Tests.csproj");
        Directory.CreateDirectory(Path.GetDirectoryName(second)!);
        File.WriteAllText(second, "<Project />");
        var runner = fixture.Runner();
        runner.ProjectsWithoutHosts.Add(second);
        using var console = new FakeInMemoryConsole();

        var result = await fixture.Workflow(runner).RunAsync(
            fixture.Request() with { TestProjects = [fixture.Project, second], Parallelism = 1 },
            console,
            CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(2, runner.Commands.Count(command => command.Contains("--collect:XPlat Code Coverage")));
        Assert.Contains(
            "runs in one host (--parallelism 1 allows one test process).",
            console.ReadOutputString(),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_HostsOfNonExclusiveProjectsShareTheParallelismSlotsWithOtherProjects()
    {
        using var fixture = Fixture.Create();
        var second = TestPathUtils.PathUnder(fixture.Root, "tests", "Other.Tests", "Other.Tests.csproj");
        Directory.CreateDirectory(Path.GetDirectoryName(second)!);
        File.WriteAllText(second, "<Project />");
        var runner = fixture.Runner();
        runner.HeldTests = new SemaphoreSlim(0);
        runner.ProjectsWithoutHosts.Add(second);
        using var console = new FakeInMemoryConsole();

        var run = fixture.Workflow(runner).RunAsync(
            fixture.Request() with { TestProjects = [fixture.Project, second], Parallelism = 2 },
            console,
            CancellationToken.None);

        // Two of the four test processes start and are held; the budget keeps the other two waiting.
        await WaitUntilAsync(() => runner.TestsStarted == 2, "two test processes to start");
        await Task.Delay(TimeSpan.FromMilliseconds(200));
        Assert.Equal(2, runner.TestsStarted);

        // Ending one frees exactly one slot.
        runner.HeldTests.Release();
        await WaitUntilAsync(() => runner.TestsStarted == 3, "a third test process to start");
        runner.HeldTests.Release(2);
        await WaitUntilAsync(() => runner.TestsStarted == 4, "the fourth test process to start");
        runner.HeldTests.Release();
        var result = await run;

        Assert.True(result.Success);
        Assert.Equal(4, runner.Commands.Count(command => command.Contains("--collect:XPlat Code Coverage")));
        Assert.Equal(2, runner.MostTestProcessesAtOnce);
        Assert.Contains("runs 3 hosts (default, a, b), at most 2 at once", console.ReadOutputString(), StringComparison.Ordinal);
    }

    public static TheoryData<string, string> PlanFailures => new()
    {
        { "project-listing", "the project's tests could not be listed" },
        { "host-listing", "host 'a' lists no tests, or its tests could not be listed" },
        { "empty-host", "host 'b' lists no tests, or its tests could not be listed" },
        { "twice", "host 'b' lists 'Ns.A' more often than the project does" },
        { "missing", "no host lists 'Ns.Lost'" },
    };

    [Theory]
    [MemberData(nameof(PlanFailures))]
    public async Task RunAsync_StopsTheProjectBeforeAnyTestWhenHostsDoNotPartitionIt(string scenario, string expected)
    {
        using var fixture = Fixture.Create();
        var runner = fixture.Runner();
        switch (scenario)
        {
            case "project-listing":
                runner.ListExitCodes[string.Empty] = 1;
                break;
            case "host-listing":
                runner.Listings["TestHost=a"] = "garbage";
                break;
            case "empty-host":
                runner.Listings["TestHost=b"] = "The following Tests are available:\n";
                break;
            case "twice":
                runner.Listings["TestHost=b"] = "The following Tests are available:\n    Ns.A\n";
                break;
            default:
                runner.Listings[string.Empty] = "The following Tests are available:\n    Ns.One\n    Ns.Two\n    Ns.A\n    Ns.B\n    Ns.Lost\n";
                break;
        }

        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CoverageExecutionException>(
            () => fixture.Workflow(runner).RunAsync(fixture.Request(), console, CancellationToken.None));

        Assert.Contains("ASCOV120", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(runner.Commands, command => command.Contains("--collect:XPlat Code Coverage"));
        Assert.Contains("ASCOV144 Test hosts do not partition", console.ReadErrorString(), StringComparison.Ordinal);
        Assert.Contains(expected, console.ReadErrorString(), StringComparison.Ordinal);
        var projectDirectory = Assert.Single(Directory.GetDirectories(TestPathUtils.PathUnder(fixture.Output, "projects")));
        Assert.Contains("No test ran.", File.ReadAllText(TestPathUtils.PathUnder(projectDirectory, "dotnet-test.log")), StringComparison.Ordinal);
        Assert.False(File.Exists(TestPathUtils.PathUnder(projectDirectory, "coverage.cobertura.xml")));
    }

    [Fact]
    public async Task RunAsync_ReportsAFailingHostAndStillCombinesCoverage()
    {
        using var fixture = Fixture.Create();
        var runner = fixture.Runner();
        runner.TestExitCodes["TestHost=a"] = 3;
        using var console = new FakeInMemoryConsole();

        var result = await fixture.Workflow(runner).RunAsync(fixture.Request(), console, CancellationToken.None);

        Assert.False(result.Success);
        var projectDirectory = Assert.Single(Directory.GetDirectories(TestPathUtils.PathUnder(fixture.Output, "projects")));
        Assert.True(File.Exists(TestPathUtils.PathUnder(projectDirectory, "coverage.cobertura.xml")));
        Assert.Contains("--- test host a (exit 3, ", File.ReadAllText(TestPathUtils.PathUnder(projectDirectory, "dotnet-test.log")), StringComparison.Ordinal);
        using var timings = JsonDocument.Parse(File.ReadAllText(TestPathUtils.PathUnder(fixture.Output, "timings.json")));
        var row = timings.RootElement.GetProperty("projects")[0];
        Assert.Equal(3, row.GetProperty("exitCode").GetInt32());
        Assert.Equal([0, 3, 0], row.GetProperty("hosts").EnumerateArray().Select(host => host.GetProperty("exitCode").GetInt32()));
    }

    [Fact]
    public async Task RunAsync_FailsTheHostsThatCannotCopyTheBuildOutputWithASCOV146()
    {
        using var fixture = Fixture.Create();
        var runner = fixture.Runner();
        var locked = TestPathUtils.PathUnder(fixture.TargetDirectory, "Locked.dll");
        File.WriteAllText(locked, "locked");
        using var console = new FakeInMemoryConsole();

        CoverageExecutionException exception;
        using (new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            exception = await Assert.ThrowsAsync<CoverageExecutionException>(
                () => fixture.Workflow(runner).RunAsync(fixture.Request(), console, CancellationToken.None));
        }

        // A host that cannot copy exits nonzero, so the run stops as for any failing test project.
        Assert.Contains("ASCOV120", exception.Message, StringComparison.Ordinal);
        Assert.Empty(runner.CopiesSeen);
        var errors = console.ReadErrorString();
        Assert.Contains("ASCOV146 Test host 'a' of ", errors, StringComparison.Ordinal);
        Assert.Contains("Its tests did not run.", errors, StringComparison.Ordinal);
        var projectDirectory = Assert.Single(Directory.GetDirectories(TestPathUtils.PathUnder(fixture.Output, "projects")));
        Assert.StartsWith("ASCOV146 ", File.ReadAllText(TestPathUtils.PathUnder(projectDirectory, "hosts", "a", "dotnet-test.log")), StringComparison.Ordinal);
        Assert.Equal(["bin"], Directory.GetDirectories(TestPathUtils.PathUnder(fixture.Root, "tests", "Sample.Tests")).Select(Path.GetFileName));
    }

    public static TheoryData<string, string> ReportFailures => new()
    {
        { "no-cobertura", "host 'a': zero Cobertura files" },
        { "no-json", "host 'a': 0 Coverlet JSON files" },
        { "two-json", "host 'a': 2 Coverlet JSON files" },
        { "different-shape", "test hosts: hosts 'default' and 'a' disagree" },
        { "unreadable-json", "test hosts: host 'a': malformed Coverlet JSON" },
    };

    [Theory]
    [MemberData(nameof(ReportFailures))]
    public async Task RunAsync_PublishesNoProjectReportWhenAHostReportIsMissingOrDisagrees(string scenario, string expected)
    {
        using var fixture = Fixture.Create();
        var runner = fixture.Runner();
        runner.ReportScenarios["TestHost=a"] = scenario;
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CoverageExecutionException>(
            () => fixture.Workflow(runner).RunAsync(fixture.Request(), console, CancellationToken.None));

        Assert.Contains("ASCOV115", exception.Message, StringComparison.Ordinal);
        Assert.Contains(expected, exception.Message, StringComparison.Ordinal);
        var projectDirectory = Assert.Single(Directory.GetDirectories(TestPathUtils.PathUnder(fixture.Output, "projects")));
        Assert.False(File.Exists(TestPathUtils.PathUnder(projectDirectory, "coverage.cobertura.xml")));
        Assert.Equal(scenario is "different-shape" or "unreadable-json", console.ReadErrorString().Contains("ASCOV145", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunAsync_KeepsTheUnfilteredListingApartFromAHostNamedLikeItsLog()
    {
        using var fixture = Fixture.Create(hosts: "list-tests.log");
        var runner = fixture.Runner();
        runner.Listings["TestHost!=list-tests.log"] = "The following Tests are available:\n    Ns.One\n    Ns.Two\n    Ns.B\n";
        runner.Listings["TestHost=list-tests.log"] = "The following Tests are available:\n    Ns.A\n";
        using var console = new FakeInMemoryConsole();

        var result = await fixture.Workflow(runner).RunAsync(fixture.Request(), console, CancellationToken.None);

        Assert.True(result.Success, console.ReadErrorString());
        var projectDirectory = Assert.Single(Directory.GetDirectories(TestPathUtils.PathUnder(fixture.Output, "projects")));
        Assert.True(File.Exists(TestPathUtils.PathUnder(projectDirectory, "hosts", "_all", "list-tests.log")));
        Assert.True(File.Exists(TestPathUtils.PathUnder(projectDirectory, "hosts", "list-tests.log", "list-tests.log")));
    }

    [Fact]
    public async Task RunAsync_RejectsInvalidTestHostsBeforeCreatingArtifacts()
    {
        using var fixture = Fixture.Create(hosts: "a;default");
        var runner = fixture.Runner();
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAnyAsync<Exception>(
            () => fixture.Workflow(runner).RunAsync(fixture.Request(), console, CancellationToken.None));

        Assert.Contains("ASCOV143", exception.Message, StringComparison.Ordinal);
        Assert.Contains("TestHosts must not list 'default'", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(runner.Commands, command => command[0] == "test");
    }

    [Theory]
    [InlineData("a;default")]
    [InlineData("a;_bad")]
    [InlineData("a;trailing.")]
    [InlineData("a;CON.txt")]
    public async Task RunAsync_IgnoresAnInvalidTestHostsListUnderNoTestHosts(string hosts)
    {
        using var fixture = Fixture.Create(hosts);
        var runner = fixture.Runner();
        using var console = new FakeInMemoryConsole();

        var result = await fixture.Workflow(runner).RunAsync(fixture.Request() with { TestHosts = false }, console, CancellationToken.None);

        Assert.True(result.Success);
        Assert.DoesNotContain(runner.Commands, command => command.Contains("--list-tests"));
        Assert.Single(runner.Commands, command => command[0] == "test");
    }

    [Theory]
    [InlineData("_a")]
    [InlineData("-a")]
    [InlineData(".a")]
    [InlineData("éa")]
    [InlineData("a.")]
    [InlineData("CON")]
    [InlineData("con.txt")]
    [InlineData("PRN")]
    [InlineData("AUX.log")]
    [InlineData("NUL")]
    [InlineData("COM1")]
    [InlineData("lpt9.log")]
    public async Task RunAsync_RejectsUnsafeHostNamesBeforeCreatingArtifacts(string host)
    {
        using var fixture = Fixture.Create(host);
        var runner = fixture.Runner();
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CoverageExecutionException>(
            () => fixture.Workflow(runner).RunAsync(fixture.Request(), console, CancellationToken.None));

        Assert.Contains("ASCOV143", exception.Message, StringComparison.Ordinal);
        Assert.Contains(host, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(runner.Commands, command => command[0] == "test");
        Assert.False(Directory.Exists(fixture.Output));
    }

    [Fact]
    public void ParseNames_AcceptsAsciiHostNamesWithInternalPeriods()
    {
        Assert.Equal(
            ["A", "9", "a.b_c-9", "COM10", "a..b"],
            CoverageRunTestHosts.ParseNames("A;9;a.b_c-9;COM10;a..b"));
    }

    [Theory]
    [InlineData(false, "managed")]
    [InlineData(true, "full")]
    public async Task RunAsync_KeepsTheHostReportsUnlessTheRunIsCleanAndManaged(bool clean, string retention)
    {
        using var fixture = Fixture.Create();
        using var console = new FakeInMemoryConsole();

        var result = await fixture.Workflow(fixture.Runner()).RunAsync(
            fixture.Request() with { Clean = clean, ArtifactRetention = retention },
            console,
            CancellationToken.None);

        Assert.True(result.Success);
        var projectDirectory = Assert.Single(Directory.GetDirectories(TestPathUtils.PathUnder(fixture.Output, "projects")));
        Assert.True(File.Exists(TestPathUtils.PathUnder(projectDirectory, "coverage.cobertura.xml")));
        foreach (var host in new[] { "default", "a", "b" })
        {
            Assert.True(File.Exists(TestPathUtils.PathUnder(projectDirectory, "hosts", host, "coverage.cobertura.xml")));
        }
    }

    [Fact]
    public void RemoveHostReports_ReportsEachReportItCannotRemoveAndRemovesTheRest()
    {
        var reports = new[]
        {
            new CoverageHostReport("a", "/out/projects/p/hosts/a/coverage.json", "/out/projects/p/hosts/a/coverage.cobertura.xml"),
            new CoverageHostReport("b", "/out/projects/p/hosts/b/coverage.json", "/out/projects/p/hosts/b/coverage.cobertura.xml"),
            new CoverageHostReport("c", "/out/projects/p/hosts/c/coverage.json", "/out/projects/p/hosts/c/coverage.cobertura.xml"),
        };
        var deleted = new List<string>();

        var warnings = CoverageRunTestHosts.RemoveHostReports(
            reports,
            "tests/P.Tests/P.Tests.csproj",
            path => path["/out/".Length..],
            path =>
            {
                if (path.Contains("/a/", StringComparison.Ordinal))
                {
                    throw new IOException("locked");
                }

                if (path.Contains("/b/", StringComparison.Ordinal))
                {
                    throw new UnauthorizedAccessException("read-only");
                }

                deleted.Add(path);
            });

        Assert.Equal(["/out/projects/p/hosts/c/coverage.cobertura.xml"], deleted);
        Assert.Equal(
            [
                "ASCOV147 Test host 'a' of tests/P.Tests/P.Tests.csproj kept its coverage report: IOException: locked. The project report was published; remove projects/p/hosts/a/coverage.cobertura.xml before a consumer that requires one report per project reads this output.",
                "ASCOV147 Test host 'b' of tests/P.Tests/P.Tests.csproj kept its coverage report: UnauthorizedAccessException: read-only. The project report was published; remove projects/p/hosts/b/coverage.cobertura.xml before a consumer that requires one report per project reads this output.",
            ],
            warnings);
    }

    [Fact]
    public void RemoveHostReports_ReturnsNoWarningWhenEveryReportIsRemoved()
    {
        var deleted = new List<string>();

        var warnings = CoverageRunTestHosts.RemoveHostReports(
            [new CoverageHostReport("a", "/j", "/r")],
            "p",
            path => path,
            deleted.Add);

        Assert.Empty(warnings);
        Assert.Equal(["/r"], deleted);
    }

    [Fact]
    public async Task RunAsync_CombinesOnlyTheTestResultsThisRunWrote()
    {
        using var fixture = Fixture.Create();
        using var console = new FakeInMemoryConsole();
        var request = fixture.Request(testResults: CoverageRunTestResultFormat.Junit) with { Clean = false };
        Assert.True((await fixture.Workflow(fixture.Runner()).RunAsync(request, console, CancellationToken.None)).Success);

        // Host a exits without writing results; the file the first run left in its directory must not stand in.
        var runner = fixture.Runner();
        runner.HostsWithoutResults.Add("TestHost=a");
        var result = await fixture.Workflow(runner).RunAsync(request, console, CancellationToken.None);

        Assert.True(result.Success);
        var junit = XDocument.Load(Assert.Single(Directory.GetFiles(fixture.Output, "junit-coverage-*.xml"))).Root!;
        Assert.Equal(["TestHost!=a&TestHost!=b", "TestHost=b"], junit.Elements("testsuite").Select(suite => (string?)suite.Attribute("name")));
    }

    [Fact]
    public async Task RunAsync_PublishesNoStaleTestResultsWhenTheHostsResultsCannotBeCombined()
    {
        using var fixture = Fixture.Create();
        using var console = new FakeInMemoryConsole();
        var request = fixture.Request(testResults: CoverageRunTestResultFormat.Junit) with { Clean = false };
        Assert.True((await fixture.Workflow(fixture.Runner()).RunAsync(request, console, CancellationToken.None)).Success);
        Assert.Single(Directory.GetFiles(fixture.Output, "junit-coverage-*.xml"));

        var runner = fixture.Runner();
        runner.HostsWithMalformedResults.Add("TestHost=a");
        using var secondConsole = new FakeInMemoryConsole();
        var result = await fixture.Workflow(runner).RunAsync(request, secondConsole, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains("Test hosts: Junit results for ", secondConsole.ReadErrorString(), StringComparison.Ordinal);
        Assert.Contains("could not be combined (XmlException)", secondConsole.ReadErrorString(), StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(fixture.Output, "junit-coverage-*.xml"));
    }

    [Fact]
    public async Task RunAsync_FailsOnlyTheHostWhoseEarlierTestResultsCannotBeRemoved()
    {
        using var fixture = Fixture.Create();
        var request = fixture.Request(testResults: CoverageRunTestResultFormat.Junit) with { Clean = false };
        using (var firstConsole = new FakeInMemoryConsole())
        {
            Assert.True((await fixture.Workflow(fixture.Runner()).RunAsync(request, firstConsole, CancellationToken.None)).Success);
        }

        var projectDirectory = Assert.Single(Directory.GetDirectories(TestPathUtils.PathUnder(fixture.Output, "projects")));
        var staleResults = TestPathUtils.PathUnder(projectDirectory, "hosts", "a", "junit.xml");
        File.Delete(staleResults);
        Directory.CreateDirectory(TestPathUtils.PathUnder(staleResults, "occupied"));
        var runner = fixture.Runner();
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CoverageExecutionException>(
            () => fixture.Workflow(runner).RunAsync(request, console, CancellationToken.None));

        Assert.Contains("ASCOV120", exception.Message, StringComparison.Ordinal);
        Assert.Contains("ASCOV146 Test host 'a' of tests/Sample.Tests/Sample.Tests.csproj could not remove an earlier run's test results (", console.ReadErrorString(), StringComparison.Ordinal);
        Assert.Equal(2, runner.CopiesSeen.Count);
        using var timings = JsonDocument.Parse(File.ReadAllText(TestPathUtils.PathUnder(fixture.Output, "timings.json")));
        Assert.Equal([0, 1, 0], timings.RootElement.GetProperty("projects")[0].GetProperty("hosts").EnumerateArray().Select(host => host.GetProperty("exitCode").GetInt32()));
    }

    [Fact]
    public async Task RunAsync_ReadsHangDiagnosticsFromTheFirstFailingHostWhoseTestsRan()
    {
        using var fixture = Fixture.Create();
        var copyBlocker = TestPathUtils.PathUnder(fixture.TargetDirectory, "Locked.dll");
        File.WriteAllText(copyBlocker, "locked");
        var runner = fixture.Runner();
        var inspected = new List<string>();
        var workflow = new CoverageRunWorkflow(
            runner,
            new FakeReportGenerator(),
            TimeProvider.System,
            processorCount: () => 6,
            inspectHangDiagnostics: (owned, _, _) =>
            {
                inspected.Add(owned);
                return new CoverageRunHangDiagnosticsReader.InspectionResult("missing", []);
            });
        var request = fixture.Request() with { WatchdogMode = CoverageRunWatchdogMode.Fail, NoProgressTimeout = TimeSpan.FromSeconds(180) };

        // No host can copy while the file is locked, so every host fails before its tests start and the first one is read.
        using (new FileStream(copyBlocker, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        using (var lockedConsole = new FakeInMemoryConsole())
        {
            await Assert.ThrowsAsync<CoverageExecutionException>(() => workflow.RunAsync(request, lockedConsole, CancellationToken.None));
        }

        Assert.Contains($"{Path.DirectorySeparatorChar}hosts{Path.DirectorySeparatorChar}default{Path.DirectorySeparatorChar}", Assert.Single(inspected), StringComparison.Ordinal);

        // Once copies succeed, a host whose tests ran and failed is read instead of an earlier host that did not start.
        File.Delete(copyBlocker);
        inspected.Clear();
        var projectDirectory = Assert.Single(Directory.GetDirectories(TestPathUtils.PathUnder(fixture.Output, "projects")));
        var staleResults = TestPathUtils.PathUnder(projectDirectory, "hosts", "a", "junit.xml");
        Directory.CreateDirectory(TestPathUtils.PathUnder(staleResults, "occupied"));
        runner.TestExitCodes["TestHost=b"] = 3;
        using var failingConsole = new FakeInMemoryConsole();
        await Assert.ThrowsAsync<CoverageExecutionException>(() => workflow.RunAsync(
            request with { TestResults = CoverageRunTestResultFormat.Junit, Clean = false }, failingConsole, CancellationToken.None));

        Assert.Contains($"{Path.DirectorySeparatorChar}hosts{Path.DirectorySeparatorChar}b{Path.DirectorySeparatorChar}", Assert.Single(inspected), StringComparison.Ordinal);
    }

    [Fact]
    public void CreateRequest_MapsTheTestHostOptions()
    {
        using var fixture = Fixture.Create();
        var command = new CoverageRunCommand(fixture.Workflow(fixture.Runner()))
        {
            TestProjects = [fixture.Project],
            OutputDirectory = fixture.Output,
        };

        var defaults = command.CreateRequest();
        command.NoTestHosts = true;
        command.TestHostParallelism = 4;
        var changed = command.CreateRequest();
        command.TestHostParallelism = -1;
        var exception = Assert.ThrowsAny<Exception>(() => command.CreateRequest());

        Assert.True(defaults.TestHosts);
        Assert.Equal(0, defaults.TestHostParallelism);
        Assert.False(changed.TestHosts);
        Assert.Equal(4, changed.TestHostParallelism);
        Assert.Contains("--test-host-parallelism must be zero or a positive integer", exception.Message, StringComparison.Ordinal);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string description)
    {
        var limit = TimeSpan.FromSeconds(30);
        var started = TimeProvider.System.GetTimestamp();
        while (!condition())
        {
            if (TimeProvider.System.GetElapsedTime(started) > limit)
            {
                throw new TimeoutException($"Timed out waiting for {description}.");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(10));
        }
    }

    private static string? Filter(IReadOnlyList<string> command)
    {
        var index = command.ToList().IndexOf("--filter");
        return index < 0 ? null : command[index + 1];
    }

    private sealed class Fixture : IDisposable
    {
        private readonly TestDirectory _directory;

        private Fixture(TestDirectory directory, string hosts)
        {
            _directory = directory;
            Hosts = hosts;
            Project = directory.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
            var assembly = directory.WriteFile("tests/Sample.Tests/bin/Debug/net10.0/Sample.Tests.dll", "assembly");
            TargetDirectory = Path.GetDirectoryName(assembly) + Path.DirectorySeparatorChar;
            Output = TestPathUtils.PathUnder(directory.Path, "coverage");
        }

        public string Root => _directory.Path;

        public string Hosts { get; }

        public string Project { get; }

        public string TargetDirectory { get; }

        public string Output { get; }

        public JsonDocument ReadTimings() =>
            JsonDocument.Parse(File.ReadAllText(TestPathUtils.PathUnder(Output, "timings.json")));

        public static Fixture Create(string hosts = "a;b")
        {
            return new Fixture(TestDirectory.Create(), hosts);
        }

        public HostProcessRunner Runner() => new(Hosts, TargetDirectory);

        public HostProcessRunner ResourceRunner()
        {
            var runner = Runner();
            runner.TargetPath = TestPathUtils.PathUnder(TargetDirectory, "Sample.Tests.dll");
            runner.SelectTarget = project =>
            {
                if (project == Project) return runner.TargetPath;
                var directory = TestPathUtils.PathUnder(Root, Path.GetFileNameWithoutExtension(project));
                Directory.CreateDirectory(directory);
                var assembly = TestPathUtils.PathUnder(directory, "Sample.Tests.dll");
                if (!File.Exists(assembly))
                {
                    File.Copy(runner.TargetPath!, assembly);
                    File.Copy(typeof(FactAttribute).Assembly.Location, TestPathUtils.PathUnder(directory, "xunit.core.dll"));
                }
                return assembly;
            };
            // A real static fact keeps this fixture's listing phase independent of host resources.
            File.WriteAllBytes(runner.TargetPath, StaticFacts.Value);
            File.Copy(typeof(FactAttribute).Assembly.Location, TestPathUtils.PathUnder(TargetDirectory, "xunit.core.dll"));
            runner.ResourceItems = [new { Identity = "postgres" }, new { Identity = "browser", Host = "a" }];
            return runner;
        }

        /// <summary>Creates the workflow. Six logical processors resolve automatic host parallelism to 3, one per host.</summary>
        public CoverageRunWorkflow Workflow(HostProcessRunner runner, int processorCount = 6) =>
            new(runner, new FakeReportGenerator(), TimeProvider.System, getEnvironmentVariable: _ => null, processorCount: () => processorCount);

        public CoverageRunRequest Request(CoverageRunTestResultFormat testResults = CoverageRunTestResultFormat.None) => new(
            null,
            [Project],
            [],
            Output,
            "Debug",
            3,
            CoverageRunScheduleMode.InputOrder,
            null,
            [],
            NoRestore: true,
            Build: false,
            NoBuild: true,
            null,
            "[*.Tests]*",
            DryRun: false,
            NoDiscoverExclusive: true,
            [],
            [],
            [],
            testResults,
            SlowTestDiagnostics: false,
            Clean: true,
            "minimal",
            TimeSpan.Zero,
            TimeSpan.FromMinutes(5),
            CoverageRunWatchdogMode.Off,
            CoverageRunDriver.Collector,
            RequireNonSandbox: false)
        {
            WorkingDirectory = Root,
        };

        public void Dispose() => _directory.Dispose();
    }

    /// <summary>
    /// Stands in for <c>dotnet</c>: answers project evaluation, test listings and collecting test runs the way
    /// the SDK and Coverlet would for a project with one covered line.
    /// </summary>
    private sealed class HostProcessRunner(string hosts, string targetDirectory) : ICoverageRunProcessRunner
    {
        private readonly object _sync = new();
        private readonly List<IReadOnlyList<string>> _commands = [];
        private readonly List<string> _copiesSeen = [];
        private readonly List<string?> _listingLanguages = [];
        private int _running;
        private int _testsStarted;

        public Dictionary<string, string> Listings { get; } = new(StringComparer.Ordinal)
        {
            [string.Empty] = "The following Tests are available:\n    Ns.One\n    Ns.Two\n    Ns.A\n    Ns.B\n",
            ["TestHost!=a&TestHost!=b"] = "The following Tests are available:\n    Ns.One\n    Ns.Two\n",
            ["TestHost=a"] = "The following Tests are available:\n    Ns.A\n",
            ["TestHost=b"] = "The following Tests are available:\n    Ns.B\n",
        };

        public Dictionary<string, int> ListExitCodes { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, int> TestExitCodes { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, string> ReportScenarios { get; } = new(StringComparer.Ordinal);

        public HashSet<string> ProjectsWithoutHosts { get; } = new(StringComparer.Ordinal);

        /// <summary>Simulates build-generated host declarations and settings before reevaluation.</summary>
        public Action? AfterBuild { get; set; }

        /// <summary>Filters whose test run exits without writing its JUnit file.</summary>
        public HashSet<string> HostsWithoutResults { get; } = new(StringComparer.Ordinal);

        public HashSet<string> HostsWithMalformedResults { get; } = new(StringComparer.Ordinal);

        /// <summary>When set, each test process waits for one release of this semaphore instead of a short delay.</summary>
        public SemaphoreSlim? HeldTests { get; set; }

        public bool OmitResourceItems { get; set; }
        public string? PostBuildItems { get; set; }
        public string? TargetPath { get; set; }

        public object[] ResourceItems { get; set; } = [];

        public Func<string, string?>? SelectTarget { get; set; }

        public Func<string, object[]>? SelectItems { get; set; }

        public string? SolutionProject { get; set; }
        public Func<CoverageRunProcessRequest, CancellationToken, Task>? BeforeStart { get; set; }
        public Func<CoverageRunProcessRequest, CancellationToken, Task>? OnStarted { get; set; }

        public int MostTestProcessesAtOnce { get; private set; }

        public int TestsStarted
        {
            get
            {
                lock (_sync)
                {
                    return _testsStarted;
                }
            }
        }

        /// <summary>The <c>DOTNET_CLI_UI_LANGUAGE</c> value each listing ran with.</summary>
        public IReadOnlyList<string?> ListingLanguages
        {
            get
            {
                lock (_sync)
                {
                    return [.. _listingLanguages];
                }
            }
        }

        public IReadOnlyList<IReadOnlyList<string>> Commands
        {
            get
            {
                lock (_sync)
                {
                    return [.. _commands];
                }
            }
        }

        public IReadOnlyList<string> CopiesSeen
        {
            get
            {
                lock (_sync)
                {
                    return [.. _copiesSeen];
                }
            }
        }

        public async Task<CoverageRunProcessResult> RunAsync(CoverageRunProcessRequest request, CancellationToken cancellationToken)
        {
            try
            {
                if (request.ResourceGrant is not null && BeforeStart is not null)
                {
                    await BeforeStart(request, cancellationToken);
                }

                if (request.ResourceGrant is { } grant)
                {
                    grant.Start(static () => true);
                }
                else
                {
                    request.Lease.Start(static () => true);
                }
            }
            finally
            {
                // The fake has no child process to attach to the lease.
                request.Lease.Complete();
            }

            var arguments = request.Arguments;
            lock (_sync)
            {
                _commands.Add(arguments.ToArray());
            }

            if (arguments[0] == "sln") return new CoverageRunProcessResult(0, SolutionProject!);
            if (arguments[0] == "msbuild")
            {
                return BuildMsbuildResponse(arguments);
            }

            if (arguments[0] == "build") AfterBuild?.Invoke();
            if (arguments[0] != "test")
            {
                return new CoverageRunProcessResult(0, string.Empty);
            }

            var filter = Filter(arguments) ?? string.Empty;
            if (OnStarted is not null) await OnStarted(request, cancellationToken);
            if (arguments.Contains("--list-tests"))
            {
                lock (_sync)
                {
                    _listingLanguages.Add(request.EnvironmentOverrides?.GetValueOrDefault("DOTNET_CLI_UI_LANGUAGE"));
                }

                await File.WriteAllTextAsync(request.OutputFile!, Listings[filter], cancellationToken);
                return new CoverageRunProcessResult(ListExitCodes.GetValueOrDefault(filter), string.Empty);
            }

            lock (_sync)
            {
                _running++;
                _testsStarted++;
                MostTestProcessesAtOnce = Math.Max(MostTestProcessesAtOnce, _running);
            }

            try
            {
                if (HeldTests is { } held)
                {
                    await held.WaitAsync(cancellationToken);
                }
                else
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(20), cancellationToken);
                }
            }
            finally
            {
                lock (_sync)
                {
                    _running--;
                }
            }

            await File.WriteAllTextAsync(request.OutputFile!, $"output of {filter}{Environment.NewLine}", cancellationToken);
            var copy = arguments.FirstOrDefault(argument => argument.StartsWith("-p:OutDir=", StringComparison.Ordinal))?["-p:OutDir=".Length..];
            if (copy is not null && File.Exists(TestPathUtils.PathUnder(copy, "Sample.Tests.dll")))
            {
                lock (_sync)
                {
                    _copiesSeen.Add(copy);
                }
            }

            if (arguments.FirstOrDefault(argument => argument.StartsWith("/p:CoverletOutput=", StringComparison.Ordinal)) is { } coverletOutput)
            {
                await File.WriteAllTextAsync(coverletOutput["/p:CoverletOutput=".Length..] + ".cobertura.xml", "<coverage />", cancellationToken);
            }

            var resultsIndex = arguments.ToList().IndexOf("--results-directory");
            if (resultsIndex >= 0)
            {
                await WriteCollectorResultsAsync(
                    TestPathUtils.PathUnder(arguments[resultsIndex + 1], Guid.NewGuid().ToString("D")),
                    filter,
                    ReportScenarios.GetValueOrDefault(filter),
                    cancellationToken);
            }

            foreach (var logger in arguments.Where(argument =>
                argument.StartsWith("--logger:junit;LogFilePath=", StringComparison.Ordinal) && !HostsWithoutResults.Contains(filter)))
            {
                await File.WriteAllTextAsync(
                    logger["--logger:junit;LogFilePath=".Length..],
                    HostsWithMalformedResults.Contains(filter) ? "<results />" : $"<testsuites><testsuite name=\"{System.Security.SecurityElement.Escape(filter)}\" tests=\"1\"><testcase classname=\"Ns\" name=\"T\" time=\"0.1\" /></testsuite></testsuites>",
                    cancellationToken);
            }

            return new CoverageRunProcessResult(TestExitCodes.GetValueOrDefault(filter), string.Empty);
        }

        private CoverageRunProcessResult BuildMsbuildResponse(IReadOnlyList<string> arguments)
        {
            if (PostBuildItems is not null && !arguments.Any(a => a.StartsWith("-getItem:PackageReference", StringComparison.Ordinal)))
            {
                var properties = new { TargetFramework = "net10.0", TargetFrameworks = "", TargetPath };
                var refreshed = JsonSerializer.Serialize(new { Properties = properties, Items = JsonSerializer.Deserialize<JsonElement>(PostBuildItems) });
                return new CoverageRunProcessResult(0, refreshed, StandardOutput: refreshed);
            }
            var items = new Dictionary<string, object>
            {
                ["PackageReference"] = new[] { new { Identity = "coverlet.collector" }, new { Identity = "coverlet.msbuild" } },
            };
            if (!OmitResourceItems) items["TestHostResource"] = SelectItems?.Invoke(arguments[1]) ?? ResourceItems;
            var json = JsonSerializer.Serialize(new
            {
                Properties = new
                {
                    TestingPlatformDotnetTestSupport = "false",
                    Configuration = arguments.LastOrDefault(a => a.StartsWith("-property:Configuration=", StringComparison.Ordinal))
                        ?["-property:Configuration=".Length..] ?? "Debug",
                    TargetFramework = "net10.0",
                    TargetFrameworks = "",
                    VSTestSetting = "",
                    RunSettingsFilePath = "",
                    VSTestCLIRunSettings = "",
                    TestHosts = ProjectsWithoutHosts.Contains(arguments[1]) ? string.Empty : hosts,
                    TargetDir = arguments.FirstOrDefault(a => a.StartsWith("-property:OutputPath=", StringComparison.Ordinal))
                        ?["-property:OutputPath=".Length..].Trim('"') ?? targetDirectory,
                    TargetPath = SelectTarget is null ? TargetPath : SelectTarget(arguments[1]),
                },
                Items = items,
            });
            return new CoverageRunProcessResult(0, json, StandardOutput: json);
        }

        /// <summary>
        /// The line's hit count a run reports: 1 for the whole project or the default host, 2 for a host whose
        /// filter ends in <c>a</c> and 3 for any other, so a merged report shows the sum of the hosts that ran.
        /// </summary>
        private static int HitsFor(string filter) =>
            filter.Length == 0 || filter.Contains("!=", StringComparison.Ordinal) ? 1 : filter.EndsWith('a') ? 2 : 3;

        /// <summary>Writes the collector's Cobertura and Coverlet JSON reports as <paramref name="scenario"/> shapes them.</summary>
        private static async Task WriteCollectorResultsAsync(string directory, string filter, string? scenario, CancellationToken cancellationToken)
        {
            Directory.CreateDirectory(directory);
            var hits = HitsFor(filter);
            var method = scenario == "different-shape" ? "System.Void S.A::Other()" : "System.Void S.A::M()";
            if (scenario != "no-cobertura")
            {
                await File.WriteAllTextAsync(
                    TestPathUtils.PathUnder(directory, "coverage.cobertura.xml"),
                    "<coverage line-rate=\"0\" branch-rate=\"0\" lines-covered=\"0\" lines-valid=\"1\" branches-covered=\"0\" branches-valid=\"0\"><packages><package name=\"S\"><classes><class name=\"S.A\" filename=\"A.cs\"><methods><method name=\"M\" signature=\"()\"><lines><line number=\"1\" hits=\"0\" branch=\"False\" /></lines></method></methods><lines><line number=\"1\" hits=\"0\" branch=\"False\" /></lines></class></classes></package></packages></coverage>",
                    cancellationToken);
            }

            if (scenario != "no-json")
            {
                var json = scenario == "unreadable-json"
                    ? "not json"
                    : "{\"S.dll\":{\"/s/A.cs\":{\"S.A\":{\"" + method + "\":{\"Lines\":{\"1\":" + hits.ToString(CultureInfo.InvariantCulture) + "},\"Branches\":[]}}}}}";
                await File.WriteAllTextAsync(TestPathUtils.PathUnder(directory, "coverage.json"), json, cancellationToken);
                if (scenario == "two-json")
                {
                    Directory.CreateDirectory(TestPathUtils.PathUnder(directory, "second"));
                    await File.WriteAllTextAsync(TestPathUtils.PathUnder(directory, "second", "coverage.json"), json, cancellationToken);
                }
            }
        }
    }

    private sealed class FakeReportGenerator : ICoverageRunReportGenerator
    {
        public async Task<CoverageRunMergeResult> MergeAsync(IReadOnlyList<string> coverageFiles, string outputDirectory, CancellationToken cancellationToken)
        {
            Directory.CreateDirectory(outputDirectory);
            var cobertura = TestPathUtils.PathUnder(outputDirectory, "Cobertura.xml");
            var summary = TestPathUtils.PathUnder(outputDirectory, "Summary.txt");
            await File.WriteAllTextAsync(cobertura, await File.ReadAllTextAsync(coverageFiles[0], cancellationToken), cancellationToken);
            await File.WriteAllTextAsync(summary, "summary", cancellationToken);
            return new CoverageRunMergeResult(0, cobertura, summary);
        }
    }
}
