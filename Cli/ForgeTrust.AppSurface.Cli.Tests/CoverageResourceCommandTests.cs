using System.Text.Json;
using System.Xml.Linq;
using CliFx;
using CliFx.Infrastructure;
using ForgeTrust.AppSurface.Evidence.Aspire;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Cli.Tests;

/// <summary>
/// Paired real CLI commands using the same assembly, with fresh artifact directories. Two
/// collections must rendezvous within one host. Three processes must rendezvous without caps.
/// A missing participant fails a bounded wait instead of turning a short runtime into evidence.
/// </summary>
[Trait("TestHost", "coverage-workflow")]
public sealed class CoverageResourceCommandTests(CoverageResourceCommandFixture fixture)
    : IClassFixture<CoverageResourceCommandFixture>
{
    [Fact]
    public async Task E01_SplitAndE03_RollbackPreserveTheSameCasesAndCoverage()
    {
        var baseline = await fixture.RunAsync("baseline", overlap: true);
        var limited = await fixture.RunAsync("limited", ["postgres=1", "storage=1", "browser=1", "catalog=1", "search=1"]);
        var rollback = await fixture.RunAsync("rollback", overlap: true);
        AssertParity(baseline, limited);
        AssertParity(baseline, rollback);
        Assert.True(limited.PassedGate);
        Assert.Equal(12, baseline.Cases.Length);
        Assert.Equal(3, baseline.Cases.Count(c => c.Contains("MemberDataRowsUsePostgres", StringComparison.Ordinal)));
        Assert.Equal(2, baseline.Cases.Count(c => c.Contains("ClassDataRowsUsePostgres", StringComparison.Ordinal)));
        Assert.Equal(2, baseline.Cases.Count(c => c.Contains("DatabaseCollectionOverlap", StringComparison.Ordinal)));
        Assert.Equal(5, baseline.Warnings.Length);
        Assert.Equal(baseline.Warnings, rollback.Warnings);
        Assert.Empty(limited.Warnings);
        Assert.Empty(rollback.Root.GetProperty("resourceCapacities").EnumerateObject());

        var hosts = limited.Project.GetProperty("hosts").EnumerateArray().ToArray();
        Assert.Equal(["default", "database", "browser"], hosts.Select(row => row.GetProperty("host").GetString()));
        var listings = limited.Project.GetProperty("listings").EnumerateArray().ToArray();
        Assert.Equal(4, listings.Length);
        Assert.All(listings, listing => Assert.Equal(["postgres", "storage"], Requirements(listing)));
        Assert.Equal(["postgres", "storage"], Requirements(hosts[0]));
        Assert.Equal(["browser", "postgres", "storage"], Requirements(hosts[1]));
        Assert.Equal(["catalog", "postgres", "search", "storage"], Requirements(hosts[2]));
        AssertSerialized(limited);
        foreach (var observation in new[] { baseline, rollback })
        {
            var rows = observation.Project.GetProperty("hosts").EnumerateArray().ToArray();
            Assert.True(rows.Max(row => Milliseconds(row, "startMs")) < rows.Min(row => Milliseconds(row, "finishMs")));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task E02_FallbackRetainsTheUnionAndIdenticalGateOutcome(bool filter)
    {
        string[] selection = filter
            ? ["--test-argument", "--filter", "--test-argument", "FullyQualifiedName~PlainFactHasNoResource"]
            : ["--no-test-hosts"];
        var baseline = await fixture.RunAsync($"single-{filter}", selection: selection, externalGate: true);
        var limited = await fixture.RunAsync($"single-capped-{filter}", ["postgres=1"], selection);
        AssertParity(baseline, limited);
        Assert.Equal(!filter, limited.PassedGate);
        Assert.Equal(filter ? 1 : 12, limited.Cases.Length);
        Assert.Equal(JsonValueKind.Null, limited.Project.GetProperty("hosts").ValueKind);
        Assert.Equal(["browser", "catalog", "postgres", "search", "storage"], Requirements(limited.Project));
        Assert.Equal(1, limited.Root.GetProperty("peakResourceUsage").GetProperty("postgres").GetInt32());
    }

    [Fact]
    public async Task I16_BoundedProducerForwardsTheSameOptionsAndDoesNotClaimFailedCommands()
    {
        var direct = await fixture.RunAsync("direct", ["postgres=1"]);
        var wrapped = await fixture.RunAsync("wrapped", ["postgres=1"], wrap: true);
        AssertParity(direct, wrapped);
        Assert.Equal(4, direct.Warnings.Length);
        Assert.Equal(direct.Warnings, wrapped.Warnings);
        AssertSerialized(direct);
        AssertSerialized(wrapped);
        await fixture.CheckInvalidCommandAsync();
    }

    private static long Milliseconds(JsonElement row, string name) => row.GetProperty(name).GetInt64();

    private static string[] Requirements(JsonElement row) =>
        row.GetProperty("requiredResources").EnumerateArray().Select(id => id.GetString()!).ToArray();

    private static void AssertSerialized(Observation observation)
    {
        Assert.Equal(1, observation.Root.GetProperty("peakResourceUsage").GetProperty("postgres").GetInt32());
        var commands = observation.Project.GetProperty("listings").EnumerateArray()
            .Concat(observation.Project.GetProperty("hosts").EnumerateArray())
            .OrderBy(row => row.GetProperty("launchOrdinal").GetInt32()).ToArray();
        Assert.Equal(7, commands.Length);
        Assert.All(commands, row => Assert.Contains("postgres", Requirements(row)));
        for (var index = 1; index < commands.Length; ++index)
            Assert.True(Milliseconds(commands[index - 1], "finishMs") <= Milliseconds(commands[index], "startMs"));
    }

    private static void AssertParity(Observation expected, Observation actual)
    {
        Assert.Equal(expected.Cases, actual.Cases);
        Assert.NotEmpty(expected.Lines);
        Assert.NotEmpty(expected.Branches);
        Assert.Equal(expected.Lines, actual.Lines);
        Assert.Equal(expected.Branches, actual.Branches);
        Assert.Equal(expected.PassedGate, actual.PassedGate);
    }

    internal sealed record Observation(JsonElement Root, string[] Cases, string[] Lines, string[] Branches, bool PassedGate, string[] Warnings)
    {
        internal JsonElement Project => Root.GetProperty("projects")[0];
    }
}

public sealed class CoverageResourceCommandFixture : IAsyncLifetime
{
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromMinutes(4);
    private readonly string _dotnet = TestDotnetHost.ResolveExisting();
    private readonly TestDirectory _workspace = TestDirectory.Create();
    private readonly EvidenceCommandRunner _runner = new();
    private string _project = null!;
    private string _cli = null!;
    private byte[] _digest = null!;

    public async Task InitializeAsync()
    {
        var output = new DirectoryInfo(AppContext.BaseDirectory);
        _cli = TestPathUtils.PathUnder(TestPathUtils.FindRepoRoot(output.FullName), "Cli", "ForgeTrust.AppSurface.Cli",
            "bin", output.Parent!.Name, output.Name, "ForgeTrust.AppSurface.Cli.dll");
        Assert.True(File.Exists(_cli), _cli);
        _workspace.WriteFile("subject/Subject.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        _workspace.WriteFile("subject/Subject.cs", SubjectSource);
        _workspace.WriteFile("tests/Cases.cs", FixtureSource);
        _project = _workspace.WriteFile("tests/Fixture.Tests.csproj", $$"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
                <IsTestProject>true</IsTestProject>
                <TestHosts>database;browser</TestHosts>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Microsoft.NET.Test.Sdk" Version="18.13.0" />
                <PackageReference Include="xunit" Version="2.9.3" />
                <PackageReference Include="xunit.runner.visualstudio" Version="3.1.5" />
                <PackageReference Include="coverlet.collector" Version="10.0.1" />
                <PackageReference Include="JunitXml.TestLogger" Version="8.1.0" />
                <ProjectReference Include="../subject/Subject.csproj" />
                <Reference Include="ForgeTrust.AppSurface.Testing" HintPath="{{System.Security.SecurityElement.Escape(typeof(TestPathUtils).Assembly.Location)}}" />
                <TestHostResource Include="storage" Host="database" />
                <TestHostResource Include="catalog" Host="browser" />
              </ItemGroup>
            </Project>
            """);
        var build = await _runner.RunAsync(Request(["build", _project, "-c", "Release", "--verbosity", "quiet"]), CancellationToken.None);
        AssertSucceeded(build);
        _digest = Digest();
    }

    private byte[] Digest() => System.Security.Cryptography.SHA256.HashData(
        File.ReadAllBytes(TestPathUtils.PathUnder(_workspace.Path, "tests", "bin", "Release", "net10.0", "Fixture.Tests.dll")));

    public Task DisposeAsync()
    {
        _workspace.Dispose();
        return Task.CompletedTask;
    }

    private EvidenceCommandRequest Request(IReadOnlyList<string> arguments) =>
        new(_dotnet, arguments, _workspace.Path, CommandTimeout);

    private static void AssertSucceeded(EvidenceCommandResult result)
    {
        Assert.False(result.OutputTruncated);
        Assert.True(result.ExitCode == 0, $"{result.StandardOutput}\n{result.StandardError}");
    }

    private static async Task<EvidenceCommandResult?> RunProducerAsync(EvidenceCommandRequest command, bool expectSuccess)
    {
        const string id = "resource-command";
        var declaration = new EvidenceProducerDeclaration(id, "command", "1.0", [], ["collected"], [], 240);
        EvidenceCommandResult? captured = null;
        var producer = new EvidenceCommandProducer(id, new EvidenceCommandRunner(), command, (result, context, _) =>
        {
            captured = result;
            return ValueTask.FromResult(context.Producer.AssertionIds);
        });
        var verdict = await producer.ProduceAsync(new EvidenceProducerContext(null!, declaration, TimeProvider.System), CancellationToken.None);
        Assert.Equal(expectSuccess ? EvidenceProducerOutcome.Passed : EvidenceProducerOutcome.Failed, verdict.Outcome);
        Assert.Equal(expectSuccess ? new[] { "collected" } : [], verdict.SatisfiedAssertionIds);
        return captured;
    }

    internal async Task CheckInvalidCommandAsync()
    {
        var command = Request([_cli, "coverage", "run", "--test-project", _project, "--resource-capacity", "postgres=0", "--dry-run"]);
        Assert.NotEqual(0, (await _runner.RunAsync(command, CancellationToken.None)).ExitCode);
        Assert.Null(await RunProducerAsync(command, expectSuccess: false));
    }

    /// <summary>Runs a real scheduler and checks the selected cases, coverage points and gate result.</summary>
    /// <param name="name">Unique output and synchronization directory name for this run.</param>
    /// <param name="capacities">Optional resource limits in CLI syntax.</param>
    /// <param name="selection">Optional test selection arguments, including any host fallback.</param>
    /// <param name="overlap">Require the uncapped hosts to rendezvous.</param>
    /// <param name="wrap">Launch through the bounded evidence producer.</param>
    /// <param name="externalGate">Use a separate CLI process to check the gate's exit behavior.</param>
    internal async Task<CoverageResourceCommandTests.Observation> RunAsync(string name, string[]? capacities = null,
        string[]? selection = null, bool overlap = false, bool wrap = false, bool externalGate = false)
    {
        var output = TestPathUtils.PathUnder(_workspace.Path, "results", name);
        Assert.False(Directory.Exists(output));
        var arguments = new List<string>
        {
            _cli, "coverage", "run", "--test-project", _project, "--output", output, "--configuration", "Release",
            "--no-build", "--no-restore", "--no-discover-exclusive", "--parallelism", "3", "--test-host-parallelism", "3",
            "--test-results", "junit", "--include", "[Subject]*", "--watchdog", "off",
        };
        foreach (var pair in capacities ?? []) arguments.AddRange(["--resource-capacity", pair]);
        arguments.AddRange(selection ?? []);
        var request = Request(arguments);
        if (overlap)
        {
            var probe = Directory.CreateDirectory(TestPathUtils.PathUnder(_workspace.Path, "barriers", name));
            request = request with { Environment = new Dictionary<string, string> { ["APPSURFACE_RESOURCE_PROBE_ROOT"] = probe.FullName } };
        }
        var result = wrap ? (await RunProducerAsync(request, expectSuccess: true))! : await _runner.RunAsync(request, CancellationToken.None);
        AssertSucceeded(result);
        Assert.Equal(_digest, Digest());
        if (overlap) Assert.True(File.Exists(TestPathUtils.PathUnder(_workspace.Path, "barriers", name, "release.ready")));

        var warnings = result.StandardError.Split('\n', StringSplitOptions.TrimEntries)
            .Where(line => line.Contains("ASCOV149", StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToArray();
        var timings = JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(TestPathUtils.PathUnder(output, "timings.json")));
        var project = Assert.Single(timings.GetProperty("projects").EnumerateArray());
        Assert.Equal("produced", project.GetProperty("coverageArtifactStatus").GetString());
        var artifacts = timings.GetProperty("artifacts");
        Assert.Equal(1, artifacts.GetProperty("coverageFiles").GetInt32());
        Assert.Equal(1, artifacts.GetProperty("junitFiles").GetInt32());
        var junit = XDocument.Load(Assert.Single(Directory.GetFiles(output, "junit-coverage-*.xml")));
        var cases = junit.Descendants("testcase").Select(test =>
        {
            Assert.DoesNotContain(test.Elements(), item => item.Name.LocalName is "failure" or "skipped" or "error");
            return $"{test.Attribute("classname")?.Value}/{test.Attribute("name")?.Value}/passed";
        }).Order(StringComparer.Ordinal).ToArray();

        var report = TestPathUtils.PathUnder(output, "coverage.cobertura.xml");
        var coverage = XDocument.Load(report);
        var subject = Assert.Single(coverage.Descendants("class"), item => item.Attribute("name")?.Value.EndsWith("CoverageSubject", StringComparison.Ordinal) == true);
        var points = subject.Element("lines")!.Elements("line").ToArray();
        // Each branch in Subject has distinct return lines, so swapping arms changes the line
        // vector even if the number of covered conditions at the decision stays the same.
        var lines = points.Select(p => $"{(int)p.Attribute("number")!}/{(int)p.Attribute("hits")! > 0}").Order().ToArray();
        var branches = points.Where(p => p.Attribute("condition-coverage") is not null)
            .Select(p => $"{(int)p.Attribute("number")!}/{p.Attribute("condition-coverage")!.Value}").Order().ToArray();

        var passed = await RunGateAsync(report, TestPathUtils.PathUnder(_workspace.Path, "gates", name), externalGate);
        return new(timings, cases, lines, branches, passed, warnings);
    }

    /// <summary>Checks the real gate command and its exit status for every fresh report.</summary>
    /// <remarks>Exercise CLI startup and exit for the passing and failing fallback baselines. Use
    /// the same arguments and a private console for the repeated comparisons. The resource scheduler
    /// and wrapped producer always run as external commands.</remarks>
    private async Task<bool> RunGateAsync(string report, string gateDirectory, bool external)
    {
        string[] arguments = ["coverage", "gate", "--coverage", report,
            "--min-line", "100", "--min-branch", "100", "--tolerance", "0", "--output", gateDirectory,
            "--no-github-summary"];
        int exitCode;
        string output, error;
        if (external)
        {
            var result = await _runner.RunAsync(Request([_cli, .. arguments]), CancellationToken.None);
            Assert.False(result.OutputTruncated);
            (exitCode, output, error) = (result.ExitCode, result.StandardOutput, result.StandardError);
        }
        else
        {
            using var console = new FakeInMemoryConsole();
            var gate = new CommandLineApplicationBuilder()
                .AddCommand(CoverageGateCommand.Descriptor)
                .UseConsole(console)
                .Build();
            console.RequestCancellation(CommandTimeout);
            exitCode = await gate.RunAsync(arguments).AsTask().WaitAsync(CommandTimeout);
            output = console.ReadOutputString();
            error = console.ReadErrorString();
        }
        var gatePath = TestPathUtils.PathUnder(gateDirectory, "coverage-gate.json");
        Assert.True(File.Exists(gatePath), $"{output}\n{error}");
        var passed = JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(gatePath)).GetProperty("passed").GetBoolean();
        Assert.Equal(passed, exitCode == 0);
        if (!passed) Assert.Contains("ASCOV020", error, StringComparison.Ordinal);
        return passed;
    }

    private static readonly string FixtureSource = """
        using System.Collections;
        using System.Threading;
        using ForgeTrust.AppSurface.Testing;
        using Xunit;

        [assembly: CollectionBehavior(MaxParallelThreads = 2)]

        namespace CoverageResourceFixture;

        [CollectionDefinition("database-overlap-a", DisableParallelization = false)]
        public sealed class DatabaseOverlapACollection { }

        [CollectionDefinition("database-overlap-b", DisableParallelization = false)]
        public sealed class DatabaseOverlapBCollection { }

        [Trait("TestHost", "database")]
        public sealed class DatabaseProviderCases
        {
            public static IEnumerable<object[]> MemberRows => new[]
            {
                new object[] { -1 },
                new object[] { 0 },
                new object[] { 1 },
            };

            [Theory]
            [MemberData(nameof(MemberRows))]
            [Trait("TestResource", "postgres")]
            public void MemberDataRowsUsePostgres(int value) =>
                Assert.Equal(value < 0 ? -1 : value == 0 ? 0 : 1, CoverageSubject.Classify(value));

            [Theory]
            [ClassData(typeof(ClassRows))]
            [Trait("TestResource", "postgres")]
            public void ClassDataRowsUsePostgres(int value) =>
                Assert.Equal(value < 0 ? -1 : value == 0 ? 0 : 1, CoverageSubject.Classify(value));
        }

        public sealed class ClassRows : IEnumerable<object[]>
        {
            public IEnumerator<object[]> GetEnumerator()
            {
                yield return new object[] { -1 };
                yield return new object[] { 1 };
            }

            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }

        [Collection("database-overlap-a")]
        [Trait("TestHost", "database")]
        public sealed class DatabaseOverlapCasesA
        {
            [Fact]
            [Trait("TestResource", "browser")]
            public async Task DatabaseCollectionOverlapA()
            {
                await CollectionOverlapProbe.WaitForBothAsync();
                Assert.True(CollectionOverlapProbe.MaximumConcurrency >= 2);
            }
        }

        [Collection("database-overlap-b")]
        [Trait("TestHost", "database")]
        public sealed class DatabaseOverlapCasesB
        {
            [Fact]
            [Trait("TestResource", "browser")]
            public async Task DatabaseCollectionOverlapB()
            {
                await CollectionOverlapProbe.WaitForBothAsync();
                Assert.True(CollectionOverlapProbe.MaximumConcurrency >= 2);
            }
        }

        public static class CollectionOverlapProbe
        {
            private static readonly TaskCompletionSource BothEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private static int _active;
            private static int _maximumConcurrency;

            public static int MaximumConcurrency => Volatile.Read(ref _maximumConcurrency);

            public static async Task WaitForBothAsync()
            {
                var active = Interlocked.Increment(ref _active);
                UpdateMaximum(active);
                if (active >= 2)
                {
                    BothEntered.TrySetResult();
                }

                try
                {
                    await BothEntered.Task.WaitAsync(TimeSpan.FromSeconds(20));
                }
                finally
                {
                    Interlocked.Decrement(ref _active);
                }
            }

            private static void UpdateMaximum(int active)
            {
                var current = Volatile.Read(ref _maximumConcurrency);
                while (active > current)
                {
                    var observed = Interlocked.CompareExchange(ref _maximumConcurrency, active, current);
                    if (observed == current)
                    {
                        return;
                    }

                    current = observed;
                }
            }
        }

        [Trait("TestHost", "browser")]
        public sealed class BrowserResourceCases
        {
            [Fact]
            [Trait("TestResource", "postgres")]
            [Trait("TestResource", "search")]
            public void BrowserFactUsesPostgresAndSearch() => Assert.Equal(1, CoverageSubject.Classify(1));
        }

        public sealed class PlainCases
        {
            [Fact]
            public void PlainFactHasNoResource() => Assert.Equal(-1, CoverageSubject.Classify(-1));
        }

        [Trait("TestHost", "database")]
        public sealed class DatabaseProcessBarrierCases
        {
            [Fact]
            public Task DatabaseProcessBarrier() => ProcessBarrier.WaitForPeersAsync("database");
        }

        [Trait("TestHost", "browser")]
        public sealed class BrowserProcessBarrierCases
        {
            [Fact]
            public Task BrowserProcessBarrier() => ProcessBarrier.WaitForPeersAsync("browser");
        }

        public sealed class PlainProcessBarrierCases
        {
            [Fact]
            public Task PlainProcessBarrier() => ProcessBarrier.WaitForPeersAsync("plain");
        }

        public static class ProcessBarrier
        {
            private static readonly string[] Hosts = ["database", "browser", "plain"];

            public static async Task WaitForPeersAsync(string host)
            {
                var root = Environment.GetEnvironmentVariable("APPSURFACE_RESOURCE_PROBE_ROOT");
                if (string.IsNullOrWhiteSpace(root))
                {
                    return;
                }

                var readyPath = TestPathUtils.PathUnder(root, host + ".ready");
                await File.WriteAllTextAsync(readyPath, "ready");
                var releasePath = TestPathUtils.PathUnder(root, "release.ready");
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                if (host == "database")
                {
                    await WaitUntilAsync(() => Hosts.All(candidate => File.Exists(TestPathUtils.PathUnder(root, candidate + ".ready"))), timeout.Token);
                    await File.WriteAllTextAsync(releasePath, "release", timeout.Token);
                }

                await WaitUntilAsync(() => File.Exists(releasePath), timeout.Token);
            }

            private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken cancellationToken)
            {
                while (!condition())
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(10), cancellationToken);
                }
            }
        }
        """;

    private const string SubjectSource = """
        namespace CoverageResourceFixture;

        public static class CoverageSubject
        {
            public static int Classify(int value)
            {
                if (value < 0)
                {
                    return -1;
                }

                if (value == 0)
                {
                    return 0;
                }

                return 1;
            }
        }
        """;
}
