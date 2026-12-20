using System.Collections.ObjectModel;
using CliFx.Infrastructure;
using ForgeTrust.AppSurface.Cli;
using ForgeTrust.AppSurface.Console;
using ForgeTrust.AppSurface.Evidence.Coverage;
using ForgeTrust.AppSurface.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace ForgeTrust.AppSurface.Cli.Tests;

public sealed class CoverageRunArgumentBindingTests
{
    private static CoverageRunCommand CreateResourceCommand()
    {
        var runner = new CapturingProcessRunner();
        return new CoverageRunCommand(new CoverageRunWorkflow(runner,
            new CoverageRunReportGenerator(runner, new ReportGeneratorPackageLocator(AppContext.BaseDirectory)), TimeProvider.System));
    }

    [Fact]
    public void ResourceCapacity_IdsDoNotUseHostFileNameRules()
    {
        var longestId = new string('a', 64);
        var command = CreateResourceCommand();
        command.ResourceCapacities = [".=1", "_=2", "-=3", "CON=4", "tail.=5", $"{longestId}=6"];

        var limits = command.CreateRequest().ResourceCapacities;

        Assert.Equal(1, limits["."]);
        Assert.Equal(2, limits["_"]);
        Assert.Equal(3, limits["-"]);
        Assert.Equal(4, limits["con"]);
        Assert.Equal(5, limits["tail."]);
        Assert.Equal(6, limits[longestId]);
    }

    [Theory]
    [InlineData("bad id=1")]
    [InlineData("db=0")]
    [InlineData("db=-1")]
    [InlineData("db=2147483648")]
    public void ResourceCapacity_RejectsInvalidSingleLimit(string capacity)
    {
        var command = CreateResourceCommand();
        command.ResourceCapacities = [capacity];

        var error = Assert.Throws<CliFx.CommandException>(() => command.CreateRequest());

        Assert.Contains("ASCOV148", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ResourceCapacity_UsesAnEmptyDefaultAndSnapshotsCaseInsensitiveLimits()
    {
        var command = CreateResourceCommand();
        Assert.Empty(command.CreateRequest().ResourceCapacities);
        var longest = new string('a', 64);
        command.ResourceCapacities = ["A=1", "service.1_x-y=002", $"{longest}=2147483647"];
        var limits = command.CreateRequest().ResourceCapacities;
        command.ResourceCapacities[0] = "A=7";
        Assert.Equal(1, limits["a"]);
        Assert.Equal(2, limits["SERVICE.1_x-Y"]);
        Assert.Equal(int.MaxValue, limits[longest]);
        Assert.Throws<NotSupportedException>(() => ((IDictionary<string, int>)limits).Add("browser", 1));
    }

    [Theory]
    [InlineData("")]
    [InlineData("db")]
    [InlineData("=1")]
    [InlineData("db=")]
    [InlineData("db=2=2")]
    [InlineData("db=0")]
    [InlineData("db=-1")]
    [InlineData("db=+1")]
    [InlineData("db= 1")]
    [InlineData("db=1.5")]
    [InlineData("db=2147483648")]
    [InlineData("db=999999999999999999999999")]
    [InlineData("my db=1")]
    [InlineData("déb=1")]
    [InlineData("abcdefghijklmnopqrstuvwxyzabcdefghijklmnopqrstuvwxyzabcdefghijklm=1")]
    [InlineData("postgres=2")]
    [InlineData("POSTGRES=1")]
    public void ResourceCapacity_RejectsInvalidOrDuplicateLimitsBeforeDiscovery(string pair)
    {
        var command = CreateResourceCommand();
        command.ResourceCapacities = ["postgres=2", pair];
        var error = Assert.Throws<CliFx.CommandException>(() => command.CreateRequest());
        Assert.Contains("ASCOV148", error.Message, StringComparison.Ordinal);
        Assert.Contains("--resource-capacity", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("unused=1", true)]
    [InlineData("browser=0", false)]
    [InlineData("POSTGRES=1", false)]
    public async Task PublicCommandPipeline_BindsRepeatedResourceOptionsBeforeDiscovery(string second, bool valid)
    {
        using var directory = new TemporaryDirectory();
        var project = TestPathUtils.PathUnder(directory.Path, "Example.Tests.csproj");
        await File.WriteAllTextAsync(project, "<Project />");
        var runner = new CapturingProcessRunner();
        using var console = new FakeInMemoryConsole();
        await AppSurfaceCliApp.RunAsync(
            ["coverage", "run", "--test-project", project, "--dry-run", "--resource-capacity", "postgres=2",
                "--resource-capacity", second, "--output", TestPathUtils.PathUnder(directory.Path, "out")],
            options => options.CustomRegistrations.Add(services =>
            {
                services.AddSingleton<IConsole>(console);
                services.AddSingleton<ICoverageRunProcessRunner>(runner);
            }));
        if (valid)
        {
            Assert.Contains("postgres=2", console.ReadOutputString(), StringComparison.Ordinal);
            Assert.Contains(second, console.ReadOutputString(), StringComparison.Ordinal);
            Assert.Contains("unresolved", console.ReadOutputString(), StringComparison.Ordinal);
            Assert.Empty(runner.TestCommandArguments);
        }
        else
        {
            Assert.Contains("ASCOV148", console.ReadErrorString(), StringComparison.Ordinal);
            Assert.Empty(runner.Commands);
        }
    }

    [Fact]
    public async Task PublicCommandPipeline_ShouldForwardRestoredTestArgumentTokensInOrder()
    {
        using var temporaryDirectory = new TemporaryDirectory();
        var solution = TestPathUtils.PathUnder(temporaryDirectory.Path, "Sample.slnx");
        var project = TestPathUtils.PathUnder(temporaryDirectory.Path, "Sample.Tests.csproj");
        await File.WriteAllTextAsync(solution, "<Solution />");
        await File.WriteAllTextAsync(project, "<Project />");
        var runner = new CapturingProcessRunner { SolutionListOutput = "Sample.Tests.csproj" };
        using var console = new FakeInMemoryConsole();

        await AppSurfaceCliApp.RunAsync(
            [
                "coverage", "run",
                "--solution", solution,
                "--output", TestPathUtils.PathUnder(temporaryDirectory.Path, "coverage"),
                "--coverage-driver", "collector",
                "--watchdog", "off",
                "--test-argument", "--blame-hang",
                "--test-argument=--blame-hang-timeout",
                "--test-argument", "120s",
                "--test-argument=--help"
            ],
            options =>
            {
                options.CustomRegistrations.Add(services =>
                {
                    services.AddSingleton<IConsole>(console);
                    services.AddSingleton<ICoverageRunProcessRunner>(runner);
                });
            });

        Assert.True(
            runner.TestCommandArguments.Count == 1,
            $"Expected one dotnet test invocation. Output: {console.ReadOutputString()} Error: {console.ReadErrorString()}");
        var testCommand = Assert.Single(runner.TestCommandArguments);
        var forwardedArgumentIndex = Array.IndexOf(testCommand, "--blame-hang");
        Assert.True(forwardedArgumentIndex >= 0, "Expected the literal --blame-hang test argument in dotnet test argv.");
        Assert.Equal(
            new[]
            {
                "--blame-hang", "--blame-hang-timeout", "120s", "--help"
            },
            testCommand.Skip(forwardedArgumentIndex).Take(4));
        Assert.DoesNotContain(testCommand, argument => argument.StartsWith("appsurface-test-argument-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PublicCommandPipeline_ShouldBindAndParseExclusiveProjectPolicyFile()
    {
        using var temporaryDirectory = new TemporaryDirectory();
        var solution = TestPathUtils.PathUnder(temporaryDirectory.Path, "Sample.slnx");
        var project = TestPathUtils.PathUnder(temporaryDirectory.Path, "tests", "Sample.Tests", "Sample.Tests.csproj");
        var policy = TestPathUtils.PathUnder(temporaryDirectory.Path, "scripts", "coverage-exclusive-projects.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(project)!);
        Directory.CreateDirectory(Path.GetDirectoryName(policy)!);
        await File.WriteAllTextAsync(solution, "<Solution />");
        await File.WriteAllTextAsync(project, "<Project />");
        await File.WriteAllTextAsync(policy, "Sample.Tests.csproj\r\n\r\n");
        var runner = new CapturingProcessRunner
        {
            SolutionListOutput = "tests/Sample.Tests/Sample.Tests.csproj",
        };
        using var console = new FakeInMemoryConsole();

        await AppSurfaceCliApp.RunAsync(
            [
                "coverage", "run",
                "--solution", solution,
                "--exclusive-test-project-file", policy,
                "--output", TestPathUtils.PathUnder(temporaryDirectory.Path, "coverage"),
                "--dry-run",
                "--watchdog", "off",
            ],
            options =>
            {
                options.CustomRegistrations.Add(services =>
                {
                    services.AddSingleton<IConsole>(console);
                    services.AddSingleton<ICoverageRunProcessRunner>(runner);
                });
            });

        Assert.Contains("include exclusive tests/Sample.Tests/Sample.Tests.csproj", console.ReadOutputString(), StringComparison.Ordinal);
        Assert.Empty(runner.TestCommandArguments);
        Assert.Empty(console.ReadErrorString());
    }

    [Fact]
    public async Task PublicCommandPipeline_ShouldRejectExclusiveProjectPolicyWithExplicitTestProject()
    {
        using var temporaryDirectory = new TemporaryDirectory();
        var project = TestPathUtils.PathUnder(temporaryDirectory.Path, "tests", "Sample.Tests", "Sample.Tests.csproj");
        var policy = TestPathUtils.PathUnder(temporaryDirectory.Path, "scripts", "coverage-exclusive-projects.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(project)!);
        await File.WriteAllTextAsync(project, "<Project />");
        var runner = new CapturingProcessRunner();
        using var console = new FakeInMemoryConsole();

        await AppSurfaceCliApp.RunAsync(
            [
                "coverage", "run",
                "--test-project", project,
                "--exclusive-test-project-file", policy,
            ],
            options =>
            {
                options.CustomRegistrations.Add(services =>
                {
                    services.AddSingleton<IConsole>(console);
                    services.AddSingleton<ICoverageRunProcessRunner>(runner);
                });
            });

        Assert.Contains("ASCOV101", console.ReadErrorString(), StringComparison.Ordinal);
        Assert.Contains("cannot be combined with --test-project", console.ReadErrorString(), StringComparison.Ordinal);
        Assert.Empty(runner.Commands);
    }

    [Fact]
    public void Normalize_ShouldReplaceSplitAndJoinedValuesAndRestoreExactOrder()
    {
        var input = new[]
        {
            "coverage", "run", "--test-project", "sample.csproj",
            "--test-argument", "--blame-hang",
            "--configuration", "Release",
            "--test-argument=--blame-hang-timeout",
            "--test-argument", "120s",
            "--test-argument=--help"
        };

        var normalized = CoverageRunArgumentBinding.Normalize(input);
        var restored = normalized.Arguments
            .Select(argument => normalized.RestoreValues.TryGetValue(argument, out var value) ? value : argument)
            .ToArray();

        Assert.Equal(
            new[]
            {
                "coverage", "run", "--test-project", "sample.csproj",
                "--test-argument", "--blame-hang",
                "--configuration", "Release",
                "--test-argument", "--blame-hang-timeout",
                "--test-argument", "120s",
                "--test-argument", "--help"
            },
            restored);
        Assert.Equal(4, normalized.RestoreValues.Count);
        Assert.All(normalized.RestoreValues.Keys, placeholder => Assert.DoesNotContain(placeholder, input));
    }

    [Fact]
    public void Normalize_ShouldConsumeTestHostSeparatorAsOneLiteralValue()
    {
        var normalized = CoverageRunArgumentBinding.Normalize(
            ["coverage", "run", "--test-argument", "--", "--test-argument=--help"]);

        var restored = normalized.Arguments
            .Select(argument => normalized.RestoreValues.TryGetValue(argument, out var value) ? value : argument)
            .ToArray();

        Assert.Equal(
            ["coverage", "run", "--test-argument", "--", "--test-argument", "--help"],
            restored);
    }

    [Theory]
    [InlineData("other", "run", "--test-argument", "--help")]
    [InlineData("coverage", "", "--test-argument", "--help")]
    [InlineData("coverage", "run", "--test-argument-extra", "value")]
    [InlineData("--help")]
    public void Normalize_ShouldPassUnrelatedRoutesAndOptionsThrough(string first, params string[] remaining)
    {
        var input = new[] { first }.Concat(remaining).ToArray();

        var normalized = CoverageRunArgumentBinding.Normalize(input);

        Assert.Equal(input, normalized.Arguments);
        Assert.Empty(normalized.RestoreValues);
    }

    [Fact]
    public void Normalize_ShouldCarryMissingOrEmptyValuesToCommandValidation()
    {
        string[][] inputs =
        [
            ["coverage", "run", "--test-argument"],
            ["coverage", "run", "--test-argument="],
            ["coverage", "run", "--test-argument", ""]
        ];

        foreach (var normalized in inputs.Select(CoverageRunArgumentBinding.Normalize))
        {
            Assert.Contains(string.Empty, normalized.RestoreValues.Values);
        }

        var exception = Assert.Throws<CliFx.CommandException>(() => AppSurfaceCliApp.RestoreCoverageTestArguments([string.Empty]));
        Assert.Contains("ASCOV101", exception.Message, StringComparison.Ordinal);
        Assert.Contains("--test-argument", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--test-argument")]
    [InlineData("--test-argument=")]
    public async Task PublicCommandPipeline_ShouldReportMissingLiteralValueWithoutLaunchingCoverage(string option)
    {
        using var console = new FakeInMemoryConsole();
        var runner = new CapturingProcessRunner();

        await AppSurfaceCliApp.RunAsync(["coverage", "run", option], options =>
        {
            options.CustomRegistrations.Add(services =>
            {
                services.AddSingleton<IConsole>(console);
                services.AddSingleton<ICoverageRunProcessRunner>(runner);
            });
        });

        Assert.Contains("ASCOV101", console.ReadErrorString(), StringComparison.Ordinal);
        Assert.Contains("--test-argument", console.ReadErrorString(), StringComparison.Ordinal);
        Assert.Empty(runner.TestCommandArguments);
    }

    [Fact]
    public void Normalize_ShouldNotMutateInputAndRestoreMapIsReadOnly()
    {
        var input = new[] { "COVERAGE", "RUN", "--test-argument=literal" };
        var original = input.ToArray();

        var normalized = CoverageRunArgumentBinding.Normalize(input);

        Assert.Equal(original, input);
        Assert.IsType<ReadOnlyDictionary<string, string>>(normalized.RestoreValues);
    }

    [Fact]
    public void RestoreCoverageTestArguments_ShouldReturnOriginalArrayWhenNoInvocationMapIsActive()
    {
        var arguments = new[] { "--filter", "Category=Unit" };

        var restored = AppSurfaceCliApp.RestoreCoverageTestArguments(arguments);

        Assert.Same(arguments, restored);
    }

    private sealed class CapturingProcessRunner : ICoverageRunProcessRunner
    {
        public List<string[]> Commands { get; } = [];
        public List<string[]> TestCommandArguments { get; } = [];
        public string SolutionListOutput { get; init; } = string.Empty;

        public Task<CoverageRunProcessResult> RunAsync(CoverageRunProcessRequest request, CancellationToken cancellationToken)
        {
            request.Lease.Complete();
            Commands.Add(request.Arguments.ToArray());
            if (request.Arguments.FirstOrDefault() == "sln")
            {
                return Task.FromResult(new CoverageRunProcessResult(0, SolutionListOutput));
            }

            if (request.Arguments.FirstOrDefault() == "msbuild")
            {
                const string capability = """
                    {"Properties":{"TestingPlatformDotnetTestSupport":"false","TargetFramework":"net10.0"},"Items":{"PackageReference":[{"Identity":"coverlet.collector"}]}}
                    """;
                return Task.FromResult(new CoverageRunProcessResult(0, capability, StandardOutput: capability));
            }

            if (request.Arguments.FirstOrDefault() == "test")
            {
                var arguments = request.Arguments.ToArray();
                TestCommandArguments.Add(arguments);
                var resultsIndex = Array.IndexOf(arguments, "--results-directory");
                var rawDirectory = request.Arguments[resultsIndex + 1];
                Directory.CreateDirectory(TestPathUtils.PathUnder(rawDirectory, "coverage"));
                File.WriteAllText(TestPathUtils.PathUnder(rawDirectory, "coverage", "coverage.cobertura.xml"),
                    "<coverage lines-covered=\"8\" lines-valid=\"10\" branches-covered=\"2\" branches-valid=\"4\" />");
                return Task.FromResult(new CoverageRunProcessResult(0, "synthetic test success"));
            }

            return Task.FromResult(new CoverageRunProcessResult(0, string.Empty));
        }
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = TestPathUtils.PathUnder(System.IO.Path.GetTempPath(), $"appsurface-argv-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
    }
}
