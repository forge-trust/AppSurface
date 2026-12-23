using CliFx;
using CliFx.Infrastructure;
using ForgeTrust.AppSurface.Evidence.Cli;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Planner;
using ForgeTrust.AppSurface.Testing;
using static ForgeTrust.AppSurface.Cli.Tests.TestProducerPolicyFixtures;
using static ForgeTrust.AppSurface.Testing.TestPathUtils;

namespace ForgeTrust.AppSurface.Cli.Tests;

/// <summary>
/// Runs the real commands, controller, plan, file checks, reconciliation and gate with deterministic
/// child responses. The separate packaged-tool fixture proves kernel enforcement on Linux ARM64.
/// </summary>
public sealed class ProtectedTestBuildTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProtectedRunUsesOneBuildAndVerifiesIndependentPlanAndOriginalPublication(bool locked)
    {
        if (OperatingSystem.IsWindows())
            return;
        using var worker = new Worker();
        await worker.Prepare(locked);
        await worker.Explain();
        await worker.Run();
        await worker.Verify();
        await worker.Verify(gate: false);
        Assert.Equal(["restore", "build", "discover", "run"], worker.Phases);
        Assert.Equal(locked, worker.LockedRestore);
        Assert.Empty(worker.Docker.Containers);
        Assert.Equal(File.ReadAllBytes(worker.Expected), File.ReadAllBytes(worker.ResultPlan));
        Assert.DoesNotContain("Private.Case", File.ReadAllText(worker.Receipt));
        Assert.Contains("Protected checks", worker.Console.ReadOutputString());
        Assert.DoesNotContain("worker-canary-958", worker.Console.ReadErrorString());
        var plan = EvidenceCanonicalJson.Deserialize<EvidencePlan>(File.ReadAllBytes(worker.Expected));
        var manifest = EvidenceCanonicalJson.Deserialize<EvidenceManifest>(File.ReadAllBytes(worker.Manifest));
        Assert.False(EvidenceManifestBuilder.VerifyForGate(plan, manifest));
        Assert.True(EvidenceManifestBuilder.Verify(plan, manifest));

        // A second execution must run the cases again. Starting it revokes the previous result.
        await worker.Run("retry");
        Assert.Equal(["restore", "build", "discover", "run", "discover", "run"], worker.Phases);
        await worker.Reject(worker.Verify(), "result pin");
        await worker.Verify(run: "retry");
        await worker.Reject(worker.Run("retry"), "ASEVD223");
        await worker.Reject(worker.Verify(run: "retry"), "ASEVD223");
    }

    [Theory]
    [InlineData("source", "source inventory mismatch")]
    [InlineData("checkout", "input inventory mismatch")]
    [InlineData("feed", "input inventory mismatch")]
    [InlineData("package", "input inventory mismatch")]
    [InlineData("intermediate", "intermediate inventory mismatch")]
    [InlineData("debug", "output inventory mismatch")]
    [InlineData("missing", "output inventory mismatch")]
    [InlineData("extra", "output inventory mismatch")]
    [InlineData("attempt", "result pin")]
    [InlineData("image", "result pin")]
    [InlineData("record", "build pin")]
    [InlineData("bundle", "result pin")]
    [InlineData("partial", "ASEVD223")]
    [InlineData("lost", "ASEVD223")]
    public async Task AdmissionRechecksEveryRetainedBoundary(string change, string reason)
    {
        if (OperatingSystem.IsWindows())
            return;
        using var worker = new Worker();
        await worker.Prepare();
        await worker.Explain();
        await worker.Run();
        switch (change)
        {
            case "source": File.AppendAllText(PathUnder(worker.Source, Worker.Project), "changed"); break;
            case "checkout": File.AppendAllText(PathUnder(worker.Checkout, Worker.Project), "changed"); break;
            case "feed": File.WriteAllText(PathUnder(worker.Feed, "other.nupkg"), "changed"); break;
            case "package": File.WriteAllText(PathUnder(worker.State, "packages", "changed"), "changed"); break;
            case "intermediate": File.WriteAllText(PathUnder(worker.Source, "suite", "obj", "new"), "changed"); break;
            case "debug": File.WriteAllText(PathUnder(worker.Output, "Tests.dll"), "Debug"); break;
            case "missing": File.Delete(PathUnder(worker.Output, "testhost.dll")); break;
            case "extra": File.WriteAllText(PathUnder(worker.Output, "extra"), "changed"); break;
            case "attempt": worker.Attempt = "2"; break;
            case "image": worker.Image = "sdk@sha256:" + new string('d', 64); break;
            case "record": File.AppendAllText(worker.Record, " "); break;
            case "bundle": File.AppendAllText(worker.Receipt, " "); break;
            case "partial": File.Delete(PathUnder(worker.State, "result.pin")); break;
            case "lost": File.Delete(PathUnder(worker.State, "controller.lock")); break;
        }
        await worker.Reject(worker.Verify(), reason);
        Assert.Equal(["restore", "build", "discover", "run"], worker.Phases);
        Assert.Empty(worker.Docker.Containers);
    }

    [Theory]
    [InlineData("probe")]
    [InlineData("evaluation")]
    [InlineData("restore")]
    [InlineData("restore observation")]
    [InlineData("unexpected prior binaries")]
    [InlineData("graph drift")]
    [InlineData("build")]
    [InlineData("build observation")]
    [InlineData("runtime")]
    [InlineData("native")]
    public async Task IncompletePreparationCannotPublishABuildPin(string failure)
    {
        if (OperatingSystem.IsWindows())
            return;
        using var worker = new Worker { Failure = failure };
        await worker.Reject(worker.Prepare(), "ASEVD223");
        Assert.False(File.Exists(worker.Record));
        Assert.False(File.Exists(PathUnder(worker.State, "build.pin")));
        Assert.Empty(Directory.EnumerateDirectories(worker.State, "phase-*"));
        Assert.Empty(worker.Docker.Containers);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("skipped")]
    [InlineData("failed")]
    [InlineData("unexpected")]
    [InlineData("incomplete")]
    [InlineData("discover observation")]
    [InlineData("run observation")]
    [InlineData("swap")]
    [InlineData("extra results")]
    [InlineData("oversize results")]
    public async Task AFailedPhaseCannotCloseTheClaim(string failure)
    {
        if (OperatingSystem.IsWindows())
            return;
        using var worker = new Worker();
        await worker.Prepare();
        await worker.Explain();
        worker.Failure = failure;
        await worker.Reject(worker.Run(), "ASEVD211");
        await worker.Reject(worker.Verify(), "ASEVD");
        if (failure is "failed" or "skipped" or "unexpected" or "missing")
        {
            Assert.DoesNotContain("Private.Case", File.ReadAllText(worker.Receipt));
            await worker.Verify(gate: false);
        }
        else
        {
            // A broken observation or lost custody aborts the producer before a receipt can be issued.
            Assert.False(File.Exists(worker.Receipt));
            await worker.Reject(worker.Verify(gate: false), "ASEVD");
        }
        Assert.Empty(worker.Docker.Containers);
    }

    [Fact]
    public async Task RehashedSuccessCannotReplacePinnedResultsOrBypassReceiptReconciliation()
    {
        if (OperatingSystem.IsWindows())
            return;
        using var worker = new Worker();
        await worker.Prepare();
        await worker.Explain();
        await worker.Run();
        var plan = EvidenceCanonicalJson.Deserialize<EvidencePlan>(File.ReadAllBytes(worker.Expected));
        var manifest = EvidenceCanonicalJson.Deserialize<EvidenceManifest>(File.ReadAllBytes(worker.Manifest));
        var produced = Assert.Single(manifest.ProducerResults);
        var original = File.ReadAllText(worker.Receipt);
        var changed = original.Replace("\"passed\":2", "\"passed\":1", StringComparison.Ordinal);
        Assert.NotEqual(original, changed);
        File.WriteAllText(worker.Receipt, changed);
        var artifact = Assert.Single(produced.Artifacts!) with
        {
            Sha256 = EvidenceDigest.Sha256(File.ReadAllBytes(worker.Receipt)),
        };
        var replacement = EvidenceManifestBuilder.Build(plan, [produced with { Artifacts = [artifact] }]);
        Assert.True(EvidenceManifestBuilder.Verify(plan, replacement));
        File.WriteAllBytes(worker.Manifest, EvidenceCanonicalJson.Serialize(replacement));
        await worker.Reject(worker.Verify(), "result pin");
        // A controller bug that published the same contradictory receipt must still fail independent verification.
        using (var controller = worker.Open(ProtectedTestOperation.Read))
        {
            controller.BeginRun();
            await controller.PublishAsync(PathUnder(worker.Root, "result"), plan.TestBuild!.RecordSha256, default);
        }
        await worker.Reject(worker.Verify(), "ASEVD223");
        await worker.Reject(worker.Verify(gate: false, omitExpected: true), "ASEVD223");
    }

    [Fact]
    public async Task BuildChannelRejectsUndeclaredInvocationsBeforeLaunch()
    {
        if (OperatingSystem.IsWindows())
            return;
        using var worker = new Worker();
        await worker.Prepare();
        await worker.Explain();
        var plan = EvidenceCanonicalJson.Deserialize<EvidencePlan>(File.ReadAllBytes(worker.Expected));
        using var job = worker.Open(ProtectedTestOperation.Read);
        var build = await ProtectedTestBuild.OpenAsync(job, plan, worker.Record, plan.TestBuild!.RecordSha256, default);
        var suite = PathUnder(worker.Source, "suite");
        var known = new[] { "test", "Tests.csproj", "--no-build", "--no-restore" };
        foreach (var args in new string[][]
        {
            [], ["test", "Other.csproj"], ["build", "Tests.csproj"], ["test", "Tests.csproj"],
            ["test", "Tests.csproj", "--no-build"], known, [.. known, "--results-directory", "extra", "trailing"],
        })
            await Assert.ThrowsAsync<EvidenceCliException>(() => build.RunAsync(new("dotnet", args, suite), default));
        await Assert.ThrowsAsync<EvidenceCliException>(() => build.RunAsync(new("dotnet", known, worker.Source), default));
        Assert.Equal(["restore", "build"], worker.Phases);
    }

    [Fact]
    public async Task InterruptedBuildCannotSealOrPublish()
    {
        if (OperatingSystem.IsWindows())
            return;
        using var worker = new Worker { InterruptAfter = "build" };
        await worker.Reject(worker.Prepare(), "ASEVD223");
        Assert.Equal(["restore", "build"], worker.Phases);
        Assert.False(File.Exists(worker.Record));
        Assert.False(File.Exists(PathUnder(worker.State, "build.pin")));
        Assert.False(File.Exists(PathUnder(worker.State, "active-container")));
    }

    [Theory]
    [InlineData("discover")]
    [InlineData("summary")]
    public async Task InterruptedRunCannotPublishAfterDiscoveryOrReporting(string stop)
    {
        if (OperatingSystem.IsWindows())
            return;
        using var worker = new Worker();
        await worker.Prepare();
        await worker.Explain();
        worker.InterruptAfter = stop;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker.Run());
        Assert.Equal(stop == "summary", File.Exists(worker.Manifest));
        Assert.Equal(stop == "summary" ? "run" : "discover", worker.Phases[^1]);
        Assert.True(File.Exists(PathUnder(worker.State, "build.pin")));
        Assert.False(File.Exists(PathUnder(worker.State, "result.pin")));
        Assert.False(File.Exists(PathUnder(worker.State, "active-container")));
    }

    [Fact]
    public async Task SummaryWriteFailureLeavesTheCompletedBundleIneligible()
    {
        if (OperatingSystem.IsWindows())
            return;
        using var worker = new Worker();
        await worker.Prepare();
        await worker.Explain();
        await worker.Reject(worker.Run(summaryPath: worker.Root), "ASEVD223");
        Assert.True(File.Exists(worker.Manifest));
        Assert.False(File.Exists(PathUnder(worker.State, "result.pin")));
        await worker.Reject(worker.Verify(), "ASEVD223");
        Assert.Equal(["restore", "build", "discover", "run"], worker.Phases);
    }

    [Theory]
    [InlineData(false, "tests", "--expected-test-build-sha256")]
    [InlineData(true, "tests", "ASEVD213")]
    [InlineData(false, "absent-profile", "ASEVD162")]
    public async Task UnboundRetryInvalidatesPreviousSuccessfulPublication(bool invalidReuse, string profile, string reason)
    {
        if (OperatingSystem.IsWindows())
            return;
        using var worker = new Worker();
        await worker.Prepare();
        await worker.Explain();
        await worker.Run();
        await worker.Verify();
        var retry = new EvidenceRunCommand(new EvidenceCliWorkflow(new EvidencePlanner()),
            CoverageEvidenceProducerTests.CreateUnusedProducer())
        {
            ProtectedJobFactory = worker.Open,
            ProfileId = profile,
            VerifyReuse = invalidReuse,
            PolicyPath = PathUnder(worker.Checkout, "evidence.policy.json"),
            OutputDirectory = PathUnder(worker.Root, "retry"),
            StepSummaryPathResolver = () => null,
        };
        await worker.Reject(retry.ExecuteAsync(worker.Console).AsTask(), reason);
        await worker.Reject(worker.Verify(), "ASEVD223");
        Assert.False(File.Exists(PathUnder(worker.State, "result.pin")));
        Assert.Equal(["restore", "build", "discover", "run"], worker.Phases);
    }

    [Theory]
    [InlineData("APPSURFACE_TEST_FEED")]
    [InlineData("APPSURFACE_TEST_REVISION")]
    [InlineData("GITHUB_RUN_ATTEMPT")]
    public async Task RetryRevokesBeforeCheckingOtherJobInputsAndReleasesTheLease(string setting)
    {
        if (OperatingSystem.IsWindows())
            return;
        using var worker = new Worker();
        await worker.Prepare();
        await worker.Explain();
        await worker.Run();
        await worker.Verify();

        worker.MissingSetting = setting;
        await worker.Reject(worker.Run("retry"), "worker state");
        worker.MissingSetting = null;
        Assert.False(File.Exists(PathUnder(worker.State, "result.pin")));
        await worker.Reject(worker.Verify(), "ASEVD223");
        await worker.Run("retry");
        await worker.Verify(run: "retry");
        Assert.Equal(["restore", "build", "discover", "run", "discover", "run"], worker.Phases);
    }

    [Fact]
    public void MissingControllerStateOnlyPermitsOrdinaryInvocations()
    {
        Assert.Null(TestBuildCommandInputs.Open(_ => null, null, null, run: true));
        Assert.Throws<EvidenceCliException>(() => TestBuildCommandInputs.Open(_ => null, "record", null));
        Assert.Throws<EvidenceCliException>(() => TestBuildCommandInputs.Open(_ => throw new IOException(),
            null, null, run: true));
    }

    [Fact]
    public async Task UnconfirmedContainerQuarantinesJobAndPreservesMountedScratch()
    {
        if (OperatingSystem.IsWindows())
            return;
        using var worker = new Worker();
        await worker.Prepare();
        await worker.Explain();
        await worker.Run();
        worker.Docker.Failure = "teardown";
        await worker.Reject(worker.Verify(), "worker isolation");
        var remaining = Assert.Single(worker.Docker.Containers);
        Assert.Equal(remaining.Key, File.ReadAllText(PathUnder(worker.State, "active-container")));
        var scratch = ProtectedTestSandboxTests.ScriptedRunner.Mounts(remaining.Value).Single(m => m.Target == "/tmp");
        Assert.True(Directory.Exists(scratch.Source));
        var creates = worker.Docker.Creates.Count;
        worker.Docker.Failure = null;
        await worker.Reject(worker.Verify(), "unconfirmed container teardown");
        await worker.Reject(worker.Run("retry"), "unconfirmed container teardown");
        Assert.Equal(creates, worker.Docker.Creates.Count);
    }

    [Fact]
    public async Task InvalidPreparationAndExplanationNeverOverwriteOutputs()
    {
        if (OperatingSystem.IsWindows())
            return;
        using var worker = new Worker();
        var prepare = new EvidencePrepareTestsCommand(new EvidenceCliWorkflow(new EvidencePlanner()))
        {
            PolicyPath = PathUnder(worker.Checkout, "evidence.policy.json"),
            ProfileId = "tests",
            ProtectedJobFactory = _ => throw new InvalidDataException("worker-canary-958"),
        };
        await worker.Reject(prepare.ExecuteAsync(worker.Console).AsTask(), "preparation output");
        prepare.OutputDirectory = PathUnder(worker.Root, "build");
        await worker.Reject(prepare.ExecuteAsync(worker.Console).AsTask(), "ASEVD223");
        await worker.Prepare();
        await worker.Explain();
        var original = File.ReadAllBytes(worker.Expected);
        await worker.Reject(worker.Explain(), "ASEVD223");
        Assert.Equal(original, File.ReadAllBytes(worker.Expected));
        worker.Failure = "probe";
        await worker.Reject(worker.Run(), "worker isolation");
        Assert.False(File.Exists(worker.Manifest));
    }

    [Fact]
    public async Task ControllerWithholdsAdmissionWhenPinOrSelectionIsUnavailable()
    {
        if (OperatingSystem.IsWindows())
            return;
        using var worker = new Worker();
        await worker.Prepare();
        await worker.Reject(worker.Run(pin: "x"), "required");
        await worker.Reject(worker.Run(pin: new string('a', 64)), "job pin");
        await worker.Reject(worker.Run(configuration: "Debug"), "selection");
        await worker.Explain();
        await worker.Run();
        await worker.Verify(gate: false, omitExpected: true);
        await worker.Reject(worker.Verify(omitExpected: true), "use --plan");
        await worker.Reject(worker.Verify(expected: worker.ResultPlan), "ASEVD223");
        await worker.Reject(worker.Verify(relocate: true), "ASEVD223");
        using (worker.Open(ProtectedTestOperation.Read))
        {
            await worker.Reject(worker.Run("contended"), "worker state");
        }
        // A rejected contender never acquired ownership, so cannot revoke the owner's result.
        await worker.Verify();
        Assert.Equal(["restore", "build", "discover", "run"], worker.Phases);
        Assert.False(Directory.Exists(PathUnder(worker.Root, "contended")));
    }

    [Theory]
    [InlineData("environment", "worker environment")]
    [InlineData("runtime", "runtime identity")]
    [InlineData("native", "runtime identity")]
    public async Task EvenAnInternallyConsistentRecordRequiresLiveResolution(string field, string reason)
    {
        if (OperatingSystem.IsWindows())
            return;
        using var worker = new Worker();
        await worker.Prepare();
        var record = EvidenceCanonicalJson.Deserialize<TestBuildRecord>(File.ReadAllBytes(worker.Record));
        var wrong = new string('c', 64);
        var bytes = EvidenceCanonicalJson.Serialize(field switch
        {
            "environment" => record with { EnvironmentSha256 = wrong },
            "runtime" => record with { RuntimeSha256 = wrong },
            _ => record with { NativeSha256 = wrong },
        });
        File.WriteAllBytes(worker.Record, bytes);
        File.WriteAllBytes(PathUnder(worker.State, "build.pin"), System.Security.Cryptography.SHA256.HashData(bytes));
        await worker.Reject(worker.Run(pin: EvidenceDigest.Sha256(bytes)), reason);
        Assert.Equal(["restore", "build"], worker.Phases);
        Assert.False(File.Exists(worker.Manifest));
    }

    private enum Handoff { Empty, BuildPinned, ResultPinned, Admitted }

    [Fact]
    public async Task OnlyTheCurrentOwnerCanVerifyACompletePublicationAfterInterruption()
    {
        if (OperatingSystem.IsWindows())
            return;

        using var worker = new Worker();
        await worker.Prepare();
        await worker.Explain();
        await worker.Run();

        // Replay the durable writes of this disposable worker in order. A crash leaves any prefix,
        // including a partial last pin. The model knows only the two commits and the current owner.
        var buildPin = PathUnder(worker.State, "build.pin");
        var resultPin = PathUnder(worker.State, "result.pin");
        var writes = new[]
        {
            worker.Record, buildPin, worker.Expected, worker.ResultPlan, worker.Receipt,
            worker.Manifest, PathUnder(worker.Root, "result", "evidence-summary.json"), resultPin
        }.Select(path => (Path: path, Bytes: File.ReadAllBytes(path))).ToArray();
        foreach (var write in writes.Reverse())
            File.Delete(write.Path);

        var state = Handoff.Empty;
        await CheckAdmission();
        foreach (var write in writes)
        {
            if (write.Path == buildPin || write.Path == resultPin)
            {
                File.WriteAllBytes(write.Path, write.Bytes[..^1]);
                await CheckAdmission();
            }

            File.WriteAllBytes(write.Path, write.Bytes);
            if (write.Path == buildPin)
                state = Handoff.BuildPinned;
            if (write.Path == resultPin)
            {
                Assert.Equal(Handoff.BuildPinned, state);
                state = Handoff.ResultPinned;
                worker.Attempt = "2";
                await CheckAdmission();
                worker.Attempt = "1";
            }
            await CheckAdmission();
        }

        Assert.Equal(Handoff.Admitted, state);
        Assert.Equal(["restore", "build", "discover", "run"], worker.Phases);

        async Task CheckAdmission()
        {
            if (state == Handoff.ResultPinned && worker.Attempt == "1")
            {
                await worker.Verify();
                state = Handoff.Admitted;
            }
            else
            {
                await worker.Reject(worker.Verify(), "ASEVD");
            }
        }
    }

    private sealed class Worker : IChildProcessRunner, IDisposable
    {
        internal const string Project = "suite/Tests.csproj";
        private readonly PrebuiltTestBindingTests.PrivateRoot _temp = new();
        private readonly ProtectedTestRuntimeTests.Fixture _managed = new();
        private readonly NativeDependencyResolverTests.Fixture _native = new();
        private readonly EvidenceCliWorkflow _workflow = new(new EvidencePlanner());
        internal readonly ProtectedTestSandboxTests.ScriptedRunner Docker = new();
        internal readonly FakeInMemoryConsole Console = new();
        internal readonly List<string> Phases = [];
        internal string Root => _temp.Path;
        internal string Checkout => PathUnder(Root, "checkout");
        internal string State => PathUnder(Root, "state");
        internal string Feed => PathUnder(Root, "feed");
        internal string Source => PathUnder(State, "source");
        internal string Output => PathUnder(Source, "suite", "bin", "Release", "net10.0");
        internal string Record => PathUnder(Root, "prepared", "test-build.json");
        internal string Expected => PathUnder(Root, "expected", "evidence-plan.json");
        internal string ResultPlan => PathUnder(Root, "result", "evidence-plan.json");
        internal string Manifest => PathUnder(Root, "result", "evidence-manifest.json");
        internal string Receipt => PathUnder(Root, "result", "artifacts", "release-tooling-tests", "test", "test-receipt.json");
        private string Policy => PathUnder(Checkout, "evidence.policy.json");
        internal string Attempt = "1";
        internal string Image = "sdk@sha256:" + new string('a', 64);
        internal string? Failure;
        internal string? InterruptAfter;
        internal string? MissingSetting;
        internal bool LockedRestore;
        private string _pin = "";

        internal Worker()
        {
            Directory.CreateDirectory(PathUnder(Checkout, "suite"));
            Directory.CreateDirectory(Feed);
            File.WriteAllText(PathUnder(Checkout, Project), "<Project />");
            File.WriteAllBytes(Policy, EvidenceCanonicalJson.Serialize(CreatePolicy(CreateProducer(
                new EvidenceTestProject(Project) { Prebuilt = true, MinimumTests = 2, Group = "pilot" }))));
        }

        internal ProtectedTestJob Open(ProtectedTestOperation operation) => new(Checkout, operation, key => key == MissingSetting ? null : key switch
        {
            "GITHUB_REPOSITORY" => "owner/repo",
            "GITHUB_RUN_ID" => "123",
            "GITHUB_RUN_ATTEMPT" => Attempt,
            "APPSURFACE_TEST_IMAGE" => Image,
            "APPSURFACE_TEST_REVISION" => new string('1', 40),
            "APPSURFACE_TEST_STATE" => State,
            "APPSURFACE_TEST_FEED" => Feed,
            _ => null,
        }, this);

        internal async Task Prepare(bool locked = true)
        {
            await new EvidencePrepareTestsCommand(_workflow)
            {
                ProtectedJobFactory = Open,
                PolicyPath = Policy,
                ProfileId = "tests",
                OutputDirectory = PathUnder(Root, "prepared"),
                LockedMode = locked,
            }.ExecuteAsync(Console);
            _pin = EvidenceDigest.Sha256(File.ReadAllBytes(Record));
        }

        internal Task Explain() => new EvidenceExplainCommand(_workflow)
        {
            ProtectedJobFactory = Open,
            PolicyPath = Policy,
            ProfileId = "tests",
            TestBuild = Record,
            ExpectedTestBuildSha256 = _pin,
            OutputDirectory = PathUnder(Root, "expected"),
        }.ExecuteAsync(Console).AsTask();

        internal Task Run(string run = "result", string? pin = null, string? configuration = null,
            string? summaryPath = null) =>
            new EvidenceRunCommand(_workflow, CoverageEvidenceProducerTests.CreateUnusedProducer())
            {
                ProtectedJobFactory = Open,
                PolicyPath = Policy,
                ProfileId = "tests",
                TestBuild = Record,
                ExpectedTestBuildSha256 = pin ?? _pin,
                OutputDirectory = PathUnder(Root, run),
                Configuration = configuration,
                StepSummaryPathResolver = () =>
                {
                    if (InterruptAfter == "summary")
                        Console.RequestCancellation();
                    return summaryPath;
                },
            }.ExecuteAsync(Console).AsTask();

        internal Task Verify(bool gate = true, string run = "result", bool omitExpected = false,
            string? expected = null, bool relocate = false)
        {
            var command = new EvidenceVerifyCommand(_workflow)
            {
                ProtectedJobFactory = Open,
                TestBuild = Record,
                ExpectedTestBuildSha256 = _pin,
                ManifestPath = PathUnder(Root, run, "evidence-manifest.json"),
                ForGate = gate,
                ArtifactRoot = relocate ? Root : null,
            };
            if (!omitExpected)
                command.PlanPath = expected ?? Expected;
            return command.ExecuteAsync(Console).AsTask();
        }

        internal async Task Reject(Task action, string reason)
        {
            var error = await Assert.ThrowsAsync<CommandException>(() => action);
            Assert.Contains(reason, error.Message);
            Assert.DoesNotContain("worker-canary-958", error.Message);
        }

        public async Task<ChildProcessResult> RunAsync(ChildProcessRequest request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (request.FileName == "git")
                return Ok(request.Arguments[^1] switch
                {
                    "HEAD" => new string('1', 40),
                    "HEAD^{tree}" => new string('2', 40),
                    _ => "",
                });
            if (request.FileName == "/usr/bin/find")
                return Ok("");
            var dockerArgs = request.Arguments;
            if (Failure == "probe")
                Docker.Failure = "guard";
            var result = await Docker.RunAsync(request, token);
            if (dockerArgs[0] != "start" || !result.Started || result.ExitCode != 0)
                return result;
            var create = Docker.Containers[dockerArgs[^1]];
            if (create.Contains("probe"))
                return result;
            var scratch = ProtectedTestSandboxTests.ScriptedRunner.Mounts(create).Single(m => m.Target == "/tmp").Source;
            var command = create.Skip(create.IndexOf("--") + 1).ToArray();
            var args = command[1..];
            if (command[0] == "/bin/sh")
            {
                var managed = args[1].Contains("Microsoft.NETCore.App", StringComparison.Ordinal);
                if (Failure == (managed ? "runtime" : "native"))
                    return Error();
                return Ok(managed ? await _managed.Shell(args, token) : await _native.RunShellAsync(args, token));
            }
            if (args[0] == "msbuild")
            {
                if (Failure == "evaluation")
                    return Error();
                return Ok(PrebuiltTestBindingTests.Evaluation(Project,
                    Failure == "graph drift" && Phases.Count > 0 ? "TargetPath" : null,
                    "/src/suite/bin/Release/net10.0/Other.dll"));
            }

            var phase = args[0] == "test" ? args.Contains("--list-tests") ? "discover" : "run" : args[0];
            Phases.Add(phase);
            if (Failure == phase)
                return Error();
            if (Failure != phase + " observation")
            {
                var log = TestBuildObserverTests.Sample(phase, "TestGroup=pilot")
                    .Replace("/src/Fixture.csproj", "/src/suite/Tests.csproj", StringComparison.Ordinal)
                    .Replace("/src/bin/Release/net10.0/Fixture.dll", "/src/suite/bin/Release/net10.0/Tests.dll", StringComparison.Ordinal);
                if (Failure == "failed" && phase == "run")
                    log = log.Replace("Done executing task \"VSTestTask\".", "Done executing task \"VSTestTask\" -- FAILED.", StringComparison.Ordinal)
                        .Replace("Build succeeded.", "Build FAILED.", StringComparison.Ordinal);
                File.WriteAllText(PathUnder(scratch, "msbuild-" + phase + ".log"), log);
            }
            if (phase == "restore")
            {
                LockedRestore = args.Contains("--locked-mode");
                if (Failure == "unexpected prior binaries")
                    File.WriteAllText(PathUnder(Source, "suite", "bin", "bad"), "bad");
                return Ok("");
            }
            if (phase == "build")
            {
                Directory.CreateDirectory(Output);
                foreach (var file in Directory.GetFiles(_managed.Root))
                    File.Copy(file, PathUnder(Output, Path.GetFileName(file)));
                if (InterruptAfter == phase)
                    Console.RequestCancellation();
                return Ok("");
            }
            if (phase == "run")
            {
                var index = Array.IndexOf(args, "--results-directory");
                Assert.Equal("/tmp/results", args[index + 1]);
                args[index + 1] = Directory.CreateDirectory(PathUnder(scratch, "results")).FullName;
            }
            if (Failure == "swap" && phase == "discover")
                File.AppendAllText(PathUnder(Output, "Tests.dll"), "changed");
            var execution = await new PrebuiltTestProducerTests.ScriptedRunner(Failure ?? "pass")
                .RunAsync(new ChildProcessRequest("dotnet", args, scratch), token);
            if (InterruptAfter == phase)
                Console.RequestCancellation();
            if (phase == "run" && Failure == "extra results")
                File.WriteAllText(PathUnder(scratch, "results", "other.trx"), "extra");
            if (phase == "run" && Failure == "oversize results")
            {
                using var file = File.OpenWrite(PathUnder(scratch, "results", DotnetCliTestRunSource.ResultsFileName));
                file.SetLength(DotnetCliTestRunSource.MaximumResultsBytes + 1);
            }
            return execution;
        }

        private static ChildProcessResult Ok(string value) => new(true, 0, value, "");
        private static ChildProcessResult Error() => new(true, 1, "", "worker-canary-958");

        public void Dispose()
        {
            Console.Dispose();
            _managed.Dispose();
            _native.Dispose();
            _temp.Dispose();
        }
    }
}
