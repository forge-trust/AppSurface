using System.Text.Json;
using System.Xml.Linq;
using CliFx.Infrastructure;
using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.Evidence.Aspire;
using ForgeTrust.AppSurface.Evidence.Validation;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Aspire.Tests;

[Collection("Native evidence program")]
public sealed class SolutionCoverageReleaseBuildTests
{
    private static readonly string Commit = new('a', 40);
    private static readonly string Tree = new('b', 40);
    private const string Project = "tests/Probe.Tests.csproj";

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    public async Task CollectAsync_UsesNoBuildOnlyForAnInstalledCliWithMatchingCommit(
        bool reuseBuild, bool installed, bool expectNoBuild)
    {
        using var fixture = new Fixture();
        var settings = fixture.Settings with
        {
            CoverageCliPath = installed ? fixture.Cli : null,
            BuiltReleaseCommit = reuseBuild ? Commit : null,
        };
        var commands = new List<EvidenceCommandRequest>();
        var producer = new SolutionCoverageProducer(settings, async (request, token) =>
        {
            commands.Add(request);
            if (request.Arguments.Contains("--solution", StringComparer.Ordinal))
            {
                var outputIndex = Array.IndexOf(request.Arguments.ToArray(), "--output") + 1;
                await fixture.WriteCoverageAsync(request.Arguments[outputIndex], token);
            }
            return fixture.Result(request);
        });

        await producer.CollectAsync(CancellationToken.None);

        var collection = Assert.Single(commands, command => command.Arguments.Contains("--solution", StringComparer.Ordinal));
        Assert.Equal(installed ? fixture.Cli : fixture.Dotnet, collection.FileName);
        string[] commonArgs = ["coverage", "run", "--solution", RepositorySolution.PathIn(fixture.Root),
            "--output", TestPathUtils.PathUnder(settings.OutputDirectory, "coverage"), "--configuration", "Release",
            "--parallelism", "2", "--test-host-parallelism", "2"];
        Assert.Equal(commonArgs, collection.Arguments.SkipWhile(argument => argument != "coverage").Take(commonArgs.Length));
        Assert.Equal(expectNoBuild, collection.Arguments.Contains("--no-build", StringComparer.Ordinal));
        Assert.True(File.Exists(TestPathUtils.PathUnder(settings.OutputDirectory, "coverage", "collection-receipt.json")));
        Assert.Equal(2, commands.Count(command => command.Arguments.Contains("status", StringComparer.Ordinal)));
    }

    [Theory]
    [InlineData("missing-cli")]
    [InlineData("invalid-commit")]
    [InlineData("different-commit")]
    [InlineData("dirty-checkout")]
    [InlineData("changed-after-collection")]
    [InlineData("invalid-inventory")]
    public async Task CollectAsync_RejectsUnverifiedBuildOrEvidence(string defect)
    {
        using var fixture = new Fixture();
        var settings = fixture.Settings with
        {
            CoverageCliPath = defect == "missing-cli" ? null : fixture.Cli,
            BuiltReleaseCommit = defect switch
            {
                "invalid-commit" => "abc",
                "different-commit" => new string('c', 40),
                _ => Commit,
            },
        };
        var collected = false;
        var statusChecks = 0;
        var producer = new SolutionCoverageProducer(settings, async (request, token) =>
        {
            if (request.Arguments.Contains("status", StringComparer.Ordinal))
            {
                statusChecks++;
                if (defect == "dirty-checkout" || (defect == "changed-after-collection" && statusChecks > 1))
                    return new EvidenceCommandResult(0, " M changed.cs\n", string.Empty, 1);
            }
            if (request.Arguments.Contains("--solution", StringComparer.Ordinal))
            {
                collected = true;
                Assert.Contains("--no-build", request.Arguments);
                var outputIndex = Array.IndexOf(request.Arguments.ToArray(), "--output") + 1;
                await fixture.WriteCoverageAsync(request.Arguments[outputIndex], token, invalidInventory: defect == "invalid-inventory");
            }
            return fixture.Result(request);
        });

        await Assert.ThrowsAsync<InvalidDataException>(() => producer.CollectAsync(CancellationToken.None));
        Assert.Equal(defect is "changed-after-collection" or "invalid-inventory", collected);
        Assert.False(File.Exists(TestPathUtils.PathUnder(settings.OutputDirectory, "coverage", "collection-receipt.json")));
    }

    [Fact]
    public async Task CollectAsync_RejectsLocalSourceVerificationWithBuildPin()
    {
        using var fixture = new Fixture();
        var settings = fixture.Settings with
        {
            CoverageCliPath = fixture.Cli,
            BuiltReleaseCommit = Commit,
            VerifyLocalSourceAsync = _ => Task.CompletedTask,
        };
        var producer = new SolutionCoverageProducer(settings,
            (_, _) => throw new Xunit.Sdk.XunitException("Local evidence must fail before running commands."));
        await Assert.ThrowsAsync<InvalidDataException>(() => producer.CollectAsync(CancellationToken.None));
        Assert.False(Directory.Exists(settings.OutputDirectory));
    }

    [Fact]
    public async Task CollectAsync_DoesNotPublishWhenInstalledCliRejectsNoBuild()
    {
        using var fixture = new Fixture();
        var settings = fixture.Settings with { CoverageCliPath = fixture.Cli, BuiltReleaseCommit = Commit };
        var producer = new SolutionCoverageProducer(settings, (request, _) =>
        {
            if (request.Arguments.Contains("--solution", StringComparer.Ordinal))
            {
                Assert.Contains("--no-build", request.Arguments);
                return Task.FromResult(new EvidenceCommandResult(2, string.Empty, "Unknown option", 1));
            }
            return Task.FromResult(fixture.Result(request));
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() => producer.CollectAsync(CancellationToken.None));
        Assert.False(File.Exists(TestPathUtils.PathUnder(settings.OutputDirectory, "coverage", "collection-receipt.json")));
    }

    [Theory]
    [InlineData(null, false, 0)]
    [InlineData("abc", true, 2)]
    [InlineData(null, true, 0)]
    [InlineData("valid", true, 0)]
    [InlineData("uppercase", true, 2)]
    [InlineData("sha256", true, 2)]
    public async Task CollectCoverage_BindsOnlyValidBuildPins(string? pin, bool installed, int expectedExit)
    {
        using var fixture = new Fixture();
        pin = pin switch
        {
            "valid" => Commit,
            "uppercase" => Commit.ToUpperInvariant(),
            "sha256" => new string('a', 64),
            _ => pin,
        };
        var args = new List<string>
        {
            "collect-coverage", "--repository", fixture.Root, "--output", fixture.Settings.OutputDirectory,
            "--dotnet", fixture.Dotnet,
        };
        if (installed) args.AddRange(["--coverage-cli", fixture.Cli]);
        if (pin is not null) args.AddRange(["--built-release-commit", pin]);
        using var console = new FakeInMemoryConsole();
        var called = false;
        var exit = await Program.RunAsync(args.ToArray(), collectCoverage: (settings, _) =>
        {
            called = true;
            Assert.Equal(pin, settings.BuiltReleaseCommit);
            return Task.CompletedTask;
        }, console: console);

        Assert.Equal(expectedExit, exit);
        Assert.Equal(expectedExit == 0, called);
    }

    [Fact]
    public async Task CollectCoverage_RequiresInstalledCliForBuildPin()
    {
        using var fixture = new Fixture();
        using var console = new FakeInMemoryConsole();
        var exit = await Program.RunAsync(["collect-coverage", "--repository", fixture.Root,
            "--output", fixture.Settings.OutputDirectory, "--dotnet", fixture.Dotnet, "--built-release-commit", Commit],
            collectCoverage: (_, _) => throw new Xunit.Sdk.XunitException("Missing CLI must fail before collection."),
            console: console);
        Assert.Equal(2, exit);
        Assert.Contains("--coverage-cli", console.ReadErrorString(), StringComparison.Ordinal);
    }

    [Fact]
    public void FixtureRejectsUnknownGitQueries()
    {
        using var fixture = new Fixture();
        var query = new EvidenceCommandRequest("git", ["rev-parse", "--verify", "HEAD^"], fixture.Root, TimeSpan.FromSeconds(1));
        var error = Assert.Throws<Xunit.Sdk.XunitException>(() => fixture.Result(query));
        Assert.Contains("git rev-parse --verify HEAD^", error.Message, StringComparison.Ordinal);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly Dictionary<string, string?> _environment;
        internal string Root { get; }
        internal string Dotnet { get; }
        internal string Cli { get; }
        internal RepositoryCheckSettings Settings { get; }

        internal Fixture()
        {
            Root = PathUtils.ResolvePhysicalDirectory(Directory.CreateTempSubdirectory("coverage-release-build-"));
            Dotnet = TestPathUtils.PathUnder(Root, "dotnet");
            Cli = TestPathUtils.PathUnder(Root, "appsurface");
            File.WriteAllText(Dotnet, "fixture");
            File.WriteAllText(Cli, "fixture");
            new XDocument(new XElement("Solution", new XElement("Project", new XAttribute("Path", Project))))
                .Save(TestPathUtils.PathUnder(Root, RepositorySolution.FileName));
            Settings = new RepositoryCheckSettings(Root, Dotnet, TestPathUtils.PathUnder(Root, "output"));
            var run = new Dictionary<string, string>
            {
                ["GITHUB_REPOSITORY"] = "owner/repo",
                ["GITHUB_RUN_ID"] = "123",
                ["GITHUB_RUN_ATTEMPT"] = "1",
            };
            _environment = run.Keys.ToDictionary(key => key, Environment.GetEnvironmentVariable, StringComparer.Ordinal);
            foreach (var (key, value) in run) Environment.SetEnvironmentVariable(key, value);
        }

        /// <summary>Simulates only the checkout, SDK and collector commands exercised by the Release handoff.</summary>
        internal EvidenceCommandResult Result(EvidenceCommandRequest request)
        {
            var value = (request.FileName, request.Arguments) switch
            {
                ("git", ["rev-parse", "--verify", "HEAD^{commit}"]) => Commit,
                ("git", ["rev-parse", "--verify", "HEAD^{tree}"]) => Tree,
                ("git", ["status", "--porcelain=v1", "--untracked-files=all"]) => string.Empty,
                (var file, ["--version"]) when file == Dotnet => "10.0.100",
                (var file, ["coverage", "run", "--solution", ..]) when file == Cli => string.Empty,
                (var file, ["run", "--project", _, "--configuration", "Release", "--", "coverage", "run", "--solution", ..])
                    when file == Dotnet => string.Empty,
                _ => throw new Xunit.Sdk.XunitException($"Unexpected command: {request.FileName} {string.Join(' ', request.Arguments)}"),
            };
            return new EvidenceCommandResult(0, value, string.Empty, 1);
        }

        internal async Task WriteCoverageAsync(string output, CancellationToken token, bool invalidInventory = false)
        {
            await File.WriteAllTextAsync(TestPathUtils.PathUnder(output, "coverage.cobertura.xml"), "<coverage />", token);
            await File.WriteAllTextAsync(TestPathUtils.PathUnder(output, "timings.json"), JsonSerializer.Serialize(new
            {
                configuration = "Release",
                coverageDriver = "collector",
                merge = new { exitCode = 0 },
                artifacts = new { coverageFiles = 1 },
                projects = new[]
                {
                    new
                    {
                        project = invalidInventory ? "other/Other.Tests.csproj" : Project,
                        executionStatus = "completed",
                        exitCode = 0,
                        coverageArtifactStatus = "produced",
                    },
                },
            }), token);
        }

        public void Dispose()
        {
            foreach (var (key, value) in _environment) Environment.SetEnvironmentVariable(key, value);
            if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
        }
    }
}
