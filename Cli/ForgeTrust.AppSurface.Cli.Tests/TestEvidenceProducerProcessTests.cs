using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using CliFx;
using CliFx.Infrastructure;
using ForgeTrust.AppSurface.Evidence.Cli;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Planner;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Cli.Tests;

/// <summary>
/// Exercises the real child runner and one end-to-end producer run against a generated xunit fixture project.
/// </summary>
// Discovery and process-exit assertions exercise real pipes with a fixed drain deadline.
// Keep them off the concurrent container and package-build workload.
[Collection(EvidenceChildProtocolTransportCollection.Name)]
public sealed class TestEvidenceProducerProcessTests
{
    private const string HiddenTestName = "Fixture.Tests.Sample.Hidden_marker_case";

    [Fact]
    public async Task Runner_ShouldCaptureOutputAndExitCode()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var directory = TestDirectory.Create();
        var result = await new BoundedChildProcessRunner().RunAsync(Shell(directory.Path, "printf out; printf err 1>&2; pwd; exit 3"), CancellationToken.None);

        Assert.True(result.Started);
        Assert.Equal(3, result.ExitCode);
        Assert.StartsWith("out", result.StandardOutput, StringComparison.Ordinal);
        Assert.EndsWith(Path.GetFileName(directory.Path) + "\n", result.StandardOutput, StringComparison.Ordinal);
        Assert.Equal("err", result.StandardError);
        Assert.False(result.OutputIncomplete);
    }

    [Fact]
    public async Task Runner_ShouldApplyTheFixedEnvironment()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var directory = TestDirectory.Create();
        var result = await new BoundedChildProcessRunner().RunAsync(
            Shell(directory.Path, "printf '%s|%s|%s|%s|%s|%s' \"$DOTNET_CLI_USE_MSBUILD_SERVER\" \"$MSBUILDDISABLENODEREUSE\" \"$DOTNET_NOLOGO\" \"$DOTNET_SKIP_FIRST_TIME_EXPERIENCE\" \"$VSLANG\" \"$DOTNET_CLI_UI_LANGUAGE\""),
            CancellationToken.None);

        Assert.Equal("0|1|1|1|1033|en", result.StandardOutput);
    }

    [Fact]
    public async Task Runner_ShouldReportAnExecutableThatCannotStart()
    {
        using var directory = TestDirectory.Create();

        var result = await new BoundedChildProcessRunner().RunAsync(
            new ChildProcessRequest(Path.Join(directory.Path, "no-such-dotnet"), ["--version"], directory.Path),
            CancellationToken.None);

        Assert.False(result.Started);
    }

    [Fact]
    public async Task Runner_ShouldCloseStandardInputSoAReadingChildEndsAtOnce()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var directory = TestDirectory.Create();
        var watch = Stopwatch.StartNew();

        var result = await new BoundedChildProcessRunner().RunAsync(Shell(directory.Path, "cat; echo after-stdin"), CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("after-stdin\n", result.StandardOutput);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task Runner_ShouldAbandonOutputHeldOpenByAGrandchildAfterExit()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var directory = TestDirectory.Create();
        var watch = Stopwatch.StartNew();

        var result = await new BoundedChildProcessRunner(TimeSpan.FromMilliseconds(300)).RunAsync(
            Shell(directory.Path, "echo first; (sleep 30) & exit 0"),
            CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("first", result.StandardOutput, StringComparison.Ordinal);
        Assert.True(result.OutputDrainTimedOut);
        Assert.False(result.OutputLimitExceeded);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task Runner_ShouldKillTheProcessTreeOnCancellationAndBoundTheDrain()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var directory = TestDirectory.Create();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
        var watch = Stopwatch.StartNew();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new BoundedChildProcessRunner(TimeSpan.FromMilliseconds(300)).RunAsync(
            Shell(directory.Path, "(sleep 60) & sleep 60"),
            cancellation.Token));

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task Runner_ShouldThrowWhenCancellationArrivesAfterTheChildExited()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var directory = TestDirectory.Create();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));

        // The child exits at once while a grandchild holds the output pipes, so cancellation lands during the drain.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new BoundedChildProcessRunner(TimeSpan.FromSeconds(3)).RunAsync(
            Shell(directory.Path, "(sleep 30) & exit 0"),
            cancellation.Token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Runner_ShouldTruncateOutputAtTheCap(bool standardError)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var directory = TestDirectory.Create();

        const string command = "head -c 9000000 /dev/zero | tr '\\0' 'a'";
        var result = await new BoundedChildProcessRunner().RunAsync(
            Shell(directory.Path, standardError ? command + " >&2" : command), CancellationToken.None);

        Assert.True(result.OutputLimitExceeded);
        Assert.False(result.OutputDrainTimedOut);
        var captured = standardError ? result.StandardError : result.StandardOutput;
        Assert.Equal(BoundedChildProcessRunner.MaximumCapturedBytesPerStream, captured.Length);
    }

    [Fact]
    public async Task Runner_ShouldRejectANullRequestAndAnAlreadyCancelledToken()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAsync<ArgumentNullException>(() => new BoundedChildProcessRunner().RunAsync(null!, CancellationToken.None));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => new BoundedChildProcessRunner().RunAsync(new ChildProcessRequest("dotnet", [], "."), cancelled.Token));
    }

    [Fact]
    public async Task Producer_ShouldReportAToolchainThatCannotStart()
    {
        using var directory = TestDirectory.Create();
        var repository = Path.GetFullPath(directory.Path);
        File.WriteAllText(Path.Join(repository, "A.csproj"), "<Project />");
        var producer = new TestEvidenceProducer("fixture-tests", new TestEvidenceProducerOptions(repository)
        {
            DotnetPath = Path.Join(repository, "no-such-dotnet"),
            Progress = TextWriter.Null,
        });

        var result = await producer.ProduceAsync(Context(repository, Path.Join(repository, "out"), new EvidenceTestProject("A.csproj")), CancellationToken.None);

        Assert.Equal(EvidenceProducerOutcome.Unavailable, result.Outcome);
        var project = Assert.Single(producer.LastProjects);
        Assert.Equal(TestRunReason.ToolchainUnavailable, project.Reason);
        Assert.Contains("no-such-dotnet", project.Detail, StringComparison.Ordinal);
    }

    /// <summary>
    /// One generated xUnit build supplies four independent discovery runs. The filters select
    /// passing tests, the whole project, the skipped test alone and no tests, respectively.
    /// </summary>
    [Fact]
    public async Task Producer_ShouldReconcileARealFixtureProjectEndToEnd()
    {
        using var directory = TestDirectory.Create();
        var repository = TestPathUtils.PathUnder(directory.Path, "repo");
        var output = TestPathUtils.PathUnder(directory.Path, "output");
        WriteFixtureProject(repository);
        var runner = new FixtureToolchainRunner();

        var passing = await RunAsync(runner, repository, output, "FullyQualifiedName~Fixture.Tests.Sample.Pass|FullyQualifiedName~Hidden_marker_case", minimumTests: 3);
        runner.AssertLaunches("msbuild", "restore", "build", "discover", "run");
        AssertReason(TestRunReason.Complete, passing);
        Assert.Equal(EvidenceProducerOutcome.Passed, passing.Result.Outcome);
        Assert.Equal([EvidenceTestProducerContract.AssertionId], passing.Result.SatisfiedAssertionIds);
        Assert.Equal(new TestRunCounts(4, 4, 4, 0, 0), passing.Projects[0].Counts);
        Assert.Equal("1 project(s), 4 discovered, 4 executed. No coverage claim was made.", passing.Result.Diagnostic);
        using (var receipt = JsonDocument.Parse(File.ReadAllBytes(Path.Join(output, "artifacts", "fixture-tests", "test", "test-receipt.json"))))
        {
            Assert.Equal("Complete", receipt.RootElement.GetProperty("projects")[0].GetProperty("reason").GetString());
            Assert.Equal(4, receipt.RootElement.GetProperty("projects")[0].GetProperty("discovered").GetInt32());
        }

        foreach (var file in Directory.EnumerateFiles(output, "*", SearchOption.AllDirectories))
        {
            Assert.DoesNotContain("Hidden_marker_case", File.ReadAllText(file), StringComparison.Ordinal);
        }

        Assert.DoesNotContain("Hidden_marker_case", passing.Progress, StringComparison.Ordinal);
        Assert.Contains("[1/1] running 4 tests", passing.Progress, StringComparison.Ordinal);
        Assert.False(Directory.Exists(passing.Scratch));

        var whole = await RunAsync(runner, repository, output, filter: null, minimumTests: null);
        runner.AssertLaunches("discover", "run");
        AssertReason(TestRunReason.TestsFailed, whole);
        Assert.Equal(EvidenceProducerOutcome.Failed, whole.Result.Outcome);
        Assert.Equal(new TestRunCounts(6, 5, 4, 1, 1), whole.Projects[0].Counts);
        Assert.Empty(whole.Result.SatisfiedAssertionIds);

        var skipped = await RunAsync(runner, repository, output, "FullyQualifiedName~Skipped_case", minimumTests: null);
        runner.AssertLaunches("discover", "run");
        AssertReason(TestRunReason.TestsSkipped, skipped);

        var none = await RunAsync(runner, repository, output, "FullyQualifiedName~No.Such.Test", minimumTests: null);
        runner.AssertLaunches("discover");
        AssertReason(TestRunReason.EmptyDiscovery, none);
        Assert.Equal(EvidenceProducerOutcome.Failed, none.Result.Outcome);
        Assert.Equal("discover", none.Projects[0].Phase);
    }

    [Fact]
    public async Task EvidenceRun_ShouldHonorLockedRestoreAndInvalidatePriorEvidenceOnLockDrift()
    {
        using var directory = TestDirectory.Create();
        var repository = TestPathUtils.PathUnder(directory.Path, "repo");
        var output = TestPathUtils.PathUnder(directory.Path, "evidence");
        var projectPath = TestPathUtils.PathUnder(repository, "tests", "Fixture.Tests", "Fixture.Tests.csproj");
        var projectDirectory = Path.GetDirectoryName(projectPath)!;
        var lockFilePath = TestPathUtils.PathUnder(projectDirectory, "packages.lock.json");
        var policyPath = TestPathUtils.PathUnder(directory.Path, "evidence.policy.json");
        WriteFixtureProject(repository);

        var project = new EvidenceTestProject("tests/Fixture.Tests/Fixture.Tests.csproj")
        {
            Filter = "FullyQualifiedName~Fixture.Tests.Sample.Pass|FullyQualifiedName~Hidden_marker_case",
            MinimumTests = 3,
        };
        var policy = Policy(project);
        await File.WriteAllBytesAsync(policyPath, EvidenceCanonicalJson.Serialize(policy));

        var dotnetPath = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        if (string.IsNullOrWhiteSpace(dotnetPath))
        {
            dotnetPath = "dotnet";
        }

        var lockResult = await new BoundedChildProcessRunner().RunAsync(
            new ChildProcessRequest(
                dotnetPath,
                ["restore", Path.GetFileName(projectPath), "-property:RestorePackagesWithLockFile=true", "-property:Configuration=Release"],
                projectDirectory),
            CancellationToken.None);
        Assert.True(lockResult.Started, lockResult.StandardError);
        Assert.True(lockResult.ExitCode == 0, lockResult.StandardOutput + lockResult.StandardError);
        Assert.True(File.Exists(lockFilePath));

        var lockBytes = await File.ReadAllBytesAsync(lockFilePath);
        string lockedXunitAssertVersion;
        using (var lockFile = JsonDocument.Parse(lockBytes))
        {
            var lockedXunitAssert = lockFile.RootElement
                .GetProperty("dependencies")
                .GetProperty("net10.0")
                .GetProperty("xunit.assert");
            Assert.Equal("Transitive", lockedXunitAssert.GetProperty("type").GetString());
            lockedXunitAssertVersion = Assert.IsType<string>(lockedXunitAssert.GetProperty("resolved").GetString());
        }

        using var console = new FakeInMemoryConsole();
        var workflow = new EvidenceCliWorkflow(new EvidencePlanner());
        var planPath = TestPathUtils.PathUnder(output, "evidence-plan.json");
        var manifestPath = TestPathUtils.PathUnder(output, "evidence-manifest.json");
        var receiptPath = TestPathUtils.PathUnder(output, "artifacts", "fixture-tests", TestEvidenceProducer.ReceiptRelativePath);

        async Task RunEvidenceAsync()
        {
            var command = new EvidenceRunCommand(workflow, CoverageEvidenceProducerTests.CreateUnusedProducer())
            {
                PolicyPath = policyPath,
                Paths = ["scripts/build.sh"],
                OutputDirectory = output,
                LockedMode = true,
                RepositoryRootResolver = () => repository,
                StepSummaryPathResolver = () => null,
                TestProducerFactory = (id, options) => new TestEvidenceProducer(
                    id,
                    options with
                    {
                        DotnetPath = dotnetPath,
                        ScratchRoot = TestPathUtils.PathUnder(directory.Path, "scratch"),
                    }),
            };

            await command.ExecuteAsync(console);
        }

        TestReceiptRow ReadReceipt()
        {
            Assert.True(TestEvidenceRunSupport.TryReadReceipt(receiptPath, out var rows));
            return Assert.Single(rows);
        }

        await RunEvidenceAsync();

        var successfulVerification = await workflow.VerifyAsync(planPath, manifestPath, CancellationToken.None);
        Assert.Equal(EvidenceClaimKind.TargetedComplete, successfulVerification.Manifest.ClaimKind);
        Assert.Equal(["tests-complete"], successfulVerification.Manifest.ClosedObligationIds);
        Assert.Equal("Complete", ReadReceipt().Reason);
        Assert.Equal(lockBytes, await File.ReadAllBytesAsync(lockFilePath));

        var projectDocument = XDocument.Load(projectPath);
        var xunitReference = projectDocument
            .Descendants("PackageReference")
            .Single(element => (string?)element.Attribute("Include") == "xunit");
        xunitReference.AddAfterSelf(new XElement(
            "PackageReference",
            new XAttribute("Include", "xunit.assert"),
            new XAttribute("Version", lockedXunitAssertVersion)));
        projectDocument.Save(projectPath);

        var exception = await Assert.ThrowsAsync<CommandException>(RunEvidenceAsync);

        Assert.StartsWith("ASEVD211", exception.Message, StringComparison.Ordinal);
        var failedVerification = await workflow.VerifyAsync(planPath, manifestPath, CancellationToken.None);
        Assert.Equal(EvidenceClaimKind.None, failedVerification.Manifest.ClaimKind);
        Assert.Equal(EvidenceClaimEligibility.None, failedVerification.Manifest.Eligibility);
        Assert.Empty(failedVerification.Manifest.ClosedObligationIds);
        Assert.Equal(new TestReceiptRow(project.Path, 0, 0, 0, 0, 0, "RestoreFailed"), ReadReceipt());
        Assert.Contains("phase=restore reason=RestoreFailed", console.ReadErrorString(), StringComparison.Ordinal);
        Assert.Equal(lockBytes, await File.ReadAllBytesAsync(lockFilePath));
    }

    [Fact]
    public async Task FixtureBuildFailureReportsTheDiagnosticCodeWithoutChildOutput()
    {
        using var directory = TestDirectory.Create();
        var repository = directory.CreateDirectory("repo");
        var output = directory.CreateDirectory("output");
        WriteFixtureProject(repository);
        directory.WriteFile("repo/tests/Fixture.Tests/CompileFailure.cs", "#error private fixture message");

        var failed = await RunAsync(new FixtureToolchainRunner(), repository, output, filter: null, minimumTests: null);

        AssertReason(TestRunReason.BuildFailed, failed);
        Assert.Equal("build", Assert.Single(failed.Projects).Phase);
        Assert.Contains("dotnet build exit 1 (CS1029)", failed.ToolchainDiagnostics, StringComparison.Ordinal);
        Assert.DoesNotContain("private fixture message", failed.ToolchainDiagnostics, StringComparison.Ordinal);
    }

    private static void AssertReason(TestRunReason expected, FixtureRun run)
    {
        var project = Assert.Single(run.Projects);
        Assert.True(
            project.Reason == expected,
            $"Expected {expected}, got {project.Reason}/{project.SubReason} at {project.Phase}: {project.Detail}. {run.ToolchainDiagnostics}");
    }

    private static async Task<FixtureRun> RunAsync(
        FixtureToolchainRunner runner,
        string repository,
        string output,
        string? filter,
        int? minimumTests)
    {
        var scratch = TestPathUtils.PathUnder(Path.GetDirectoryName(repository)!, "scratch-" + Guid.NewGuid().ToString("N"));
        var progress = new StringWriter();
        var options = new TestEvidenceProducerOptions(repository)
        {
            ScratchRoot = scratch,
            DotnetPath = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } host ? host : "dotnet",
            DiagnosticsDirectory = TestPathUtils.PathUnder(output, "diagnostics"),
            Progress = progress,
        };
        var source = new DotnetCliTestRunSource(runner, options.DotnetPath, options.Configuration, options.LockedMode);
        var producer = new TestEvidenceProducer("fixture-tests", options, source);
        var artifacts = TestPathUtils.PathUnder(output, "artifacts");
        if (Directory.Exists(artifacts))
        {
            Directory.Delete(artifacts, recursive: true);
        }

        var result = await producer.ProduceAsync(
            Context(repository, output, new EvidenceTestProject("tests/Fixture.Tests/Fixture.Tests.csproj") { Filter = filter, MinimumTests = minimumTests }),
            CancellationToken.None);
        return new FixtureRun(result, producer.LastProjects, progress.ToString(), scratch, runner.Diagnostics);
    }

    private sealed record FixtureRun(
        EvidenceProducerResult Result, IReadOnlyList<TestProjectOutcome> Projects, string Progress, string Scratch, string ToolchainDiagnostics);

    /// <summary>Shares successful SDK setup only across sequential filters on one immutable fixture.</summary>
    /// <remarks>Use a new runner after any edit. All discovery and execution calls still start real children.
    /// The locked restore and lock drift journey uses the production runner throughout.</remarks>
    private sealed class FixtureToolchainRunner : IChildProcessRunner
    {
        private static readonly Regex ErrorCode = new(@"\berror\s+((?:CS|MSB|NETSDK|NU)[0-9]{4})\b", RegexOptions.CultureInvariant);
        private readonly BoundedChildProcessRunner _runner = new();
        private readonly List<string> _steps = [];
        private readonly List<string> _launches = [];
        private readonly Dictionary<string, (ChildProcessRequest Request, ChildProcessResult Result)> _setup = new(StringComparer.Ordinal);

        /// <summary>Checks and clears the launches for the most recent sequential producer run.</summary>
        /// <param name="expected">Expected setup, discovery and execution launches in order.</param>
        internal void AssertLaunches(params string[] expected)
        {
            Assert.Equal(expected, _launches);
            _launches.Clear();
        }

        public string Diagnostics => string.Join(", ", _steps);

        public async Task<ChildProcessResult> RunAsync(ChildProcessRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var command = request.Arguments[0];
            if (_setup.TryGetValue(command, out var prior))
            {
                Assert.Equal(prior.Request.FileName, request.FileName);
                Assert.Equal(prior.Request.WorkingDirectory, request.WorkingDirectory);
                Assert.Equal(prior.Request.Arguments, request.Arguments);
                return prior.Result;
            }

            if (command == "test")
            {
                Assert.Contains("--no-build", request.Arguments);
                _launches.Add(request.Arguments.Contains("--list-tests") ? "discover" : "run");
            }
            else _launches.Add(command);

            var result = await _runner.RunAsync(request, cancellationToken);
            if (command is "msbuild" or "restore" or "build")
            {
                if (result.SucceededWithCompleteOutput) _setup.Add(command, (request, result));
                // Keep only toolchain metadata in assertion failures. Child logs can contain private fixture names.
                var error = ErrorCode.Match(result.StandardError);
                if (!error.Success)
                {
                    error = ErrorCode.Match(result.StandardOutput);
                }

                var status = result.Started ? $"exit {result.ExitCode}" : "did not start";
                var code = error.Success ? $" ({error.Groups[1].Value})" : string.Empty;
                var limited = result.OutputLimitExceeded ? " (output capture limit exceeded)" : string.Empty;
                var undrained = result.OutputDrainTimedOut ? " (post-exit output drain timed out)" : string.Empty;
                _steps.Add($"dotnet {command} {status}{code}{limited}{undrained}");
            }

            return result;
        }
    }

    private static EvidenceProducerContext Context(string repository, string output, EvidenceTestProject project)
    {
        _ = repository;
        var declaration = Declaration(project);
        var plan = new EvidencePlanner().Resolve(Policy(declaration), [new NormalizedDiffPath("scripts/build.sh")]);
        return new EvidenceProducerContext(plan, declaration, TimeProvider.System, new EvidenceArtifactWriter(declaration, Path.Join(output, "artifacts", "fixture-tests")));
    }

    private static EvidenceProducerDeclaration Declaration(EvidenceTestProject project) =>
        new(
            "fixture-tests",
            EvidenceTestProducerContract.Kind,
            "1.0.0",
            [],
            [EvidenceTestProducerContract.AssertionId],
            [new EvidenceArtifactSlot(EvidenceTestProducerContract.ReceiptSlotLogicalName, "test", EvidenceTestProducerContract.ReceiptMediaType, true, 65536)],
            600)
        {
            Test = new EvidenceTestDeclaration([project]),
        };

    private static EvidencePolicy Policy(EvidenceTestProject project) => Policy(Declaration(project));

    private static EvidencePolicy Policy(EvidenceProducerDeclaration declaration) =>
        new(
            "sample",
            "1",
            "tests",
            [
                new EvidenceProfile(
                    "tests",
                    EvidenceProfileScope.Targeted,
                    [],
                    [declaration],
                    [new EvidenceObligation("tests-complete", "tooling", "Selected tests ran and passed.", ["fixture-tests"], EvidenceTestProducerContract.AssertionId)]),
            ],
            []);

    private static ChildProcessRequest Shell(string workingDirectory, string script) => new("/bin/sh", ["-c", script], workingDirectory);

    private static void WriteFixtureProject(string repository)
    {
        var projectDirectory = Path.Join(repository, "tests", "Fixture.Tests");
        Directory.CreateDirectory(projectDirectory);
        // Empty props, targets and package-version files stop the generated project from importing this repository's build settings.
        File.WriteAllText(Path.Join(repository, "Directory.Build.props"), "<Project />");
        File.WriteAllText(Path.Join(repository, "Directory.Build.targets"), "<Project />");
        File.WriteAllText(Path.Join(repository, "Directory.Packages.props"), "<Project />");
        File.WriteAllText(
            Path.Join(projectDirectory, "Fixture.Tests.csproj"),
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <IsPackable>false</IsPackable>
                <Nullable>enable</Nullable>
                <ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Microsoft.NET.Test.Sdk" Version="18.13.0" />
                <PackageReference Include="xunit" Version="2.9.3" />
                <PackageReference Include="xunit.runner.visualstudio" Version="3.1.5" />
              </ItemGroup>
            </Project>
            """);
        File.WriteAllText(
            Path.Join(projectDirectory, "Sample.cs"),
            """
            using Xunit;

            namespace Fixture.Tests;

            public class Sample
            {
                [Fact]
                public void Pass_one() { }

                [Theory]
                [InlineData(1)]
                [InlineData(2)]
                public void Pass_rows(int value) => Assert.True(value > 0);

                [Fact]
                public void Hidden_marker_case() { }

                [Fact]
                public void Broken_case() => Assert.True(false);

                [Fact(Skip = "fixture")]
                public void Skipped_case() { }
            }
            """);
    }
}
