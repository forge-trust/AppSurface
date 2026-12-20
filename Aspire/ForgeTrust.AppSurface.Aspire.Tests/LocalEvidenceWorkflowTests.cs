using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using CliFx.Infrastructure;
using ForgeTrust.AppSurface.Evidence.Aspire;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Validation;
using ForgeTrust.AppSurface.RepositoryTooling;
using ForgeTrust.AppSurface.Testing;
using Xunit.Abstractions;

namespace ForgeTrust.AppSurface.Aspire.Tests;

[Collection("Native evidence program")]
public sealed class LocalEvidenceWorkflowTests(ITestOutputHelper testOutput) : IDisposable
{
    private const string PolicyPath = ".github/evidence.policy.json";
    private const string StoragePath = "tools/ForgeTrust.AppSurface.Evidence.Validation/PackedStorageProducer.cs";
    private readonly string _repo = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
    private readonly string _root = Directory.CreateTempSubdirectory("local-evidence-workflow-").FullName;
    private string? _lastOutput;

    [Fact]
    public async Task EmptyInventory_WritesSummaryWithoutPlanningOrPacking()
    {
        var fixture = await CreateFixtureAsync();
        var workflow = new LocalEvidenceWorkflow((_, _) => throw new Xunit.Sdk.XunitException("Empty inventory must not pack."));

        Assert.Equal(0, await workflow.RunAsync(Options(fixture), CancellationToken.None));
        var output = LastOutput;
        Assert.True(File.Exists(Path.Join(output, "changed-paths.json")));
        Assert.False(File.Exists(Path.Join(output, "plan", "evidence-plan.json")));
        Assert.False(File.Exists(Path.Join(output, "proof", "evidence-manifest.json")));
        Assert.Contains("No changed paths", await File.ReadAllTextAsync(Path.Join(output, "evidence-summary.md")));
    }

    [Fact]
    public async Task DocsOnly_LocalPlanAndLocalCompleteWithoutPackage_UseFreshDefaultOutput()
    {
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "docs/guide.md", "local docs change");
        var workflow = new LocalEvidenceWorkflow((_, _) => throw new Xunit.Sdk.XunitException("Docs do not select a producer."));

        Assert.Equal(0, await workflow.RunAsync(Options(fixture, planOnly: true), CancellationToken.None));
        var planOutput = LastOutput;
        Assert.Equal("no-evidence", ReadPlan(planOutput).Profile.Id);
        Assert.False(File.Exists(Path.Join(planOutput, "proof", "evidence-manifest.json")));

        Assert.Equal(0, await workflow.RunAsync(Options(fixture), CancellationToken.None));
        var runOutput = LastOutput;
        Assert.NotEqual(planOutput, runOutput);
        var manifest = ReadManifest(runOutput);
        Assert.Equal(EvidenceClaimKind.NoEvidenceRequired, manifest.ClaimKind);
        Assert.Empty(manifest.ProducerResults);
        using var source = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Join(runOutput, "source-state.json")));
        var digest = source.RootElement.GetProperty("sourceDigest").GetString();
        Assert.EndsWith("-local-" + digest, ReadPlan(runOutput).PolicyId);
        Assert.Equal(ReadPlan(runOutput).PlanDigest, manifest.PlanDigest);
    }

    [Fact]
    public async Task LeafPackageChange_LocalPlanTakesTheScopedRouteUnlessFullCoverageIsRequested()
    {
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "Web/ForgeTrust.AppSurface.Web.Push/Feature.cs", "class Feature { }");
        var workflow = new LocalEvidenceWorkflow((_, _) => throw new Xunit.Sdk.XunitException("Planning must not run producers."));

        Assert.Equal(0, await workflow.RunAsync(Options(fixture, planOnly: true), CancellationToken.None));
        Assert.Equal(["package-checks", "scoped-web-push"],
            ReadPlan(LastOutput).Profile.Producers.Select(item => item.Id).OrderBy(id => id, StringComparer.Ordinal));

        var full = Options(fixture, planOnly: true) with { Scope = "coverage", FullCoverage = true };
        Assert.Equal(0, await workflow.RunAsync(full, CancellationToken.None));
        Assert.Equal(["solution-coverage"], ReadPlan(LastOutput).Profile.Producers.Select(item => item.Id));

        var commandLine = Options(fixture);
        Assert.Equal(0, await Program.RunAsync(["local-plan", "--repository", commandLine.Repository!, "--base", commandLine.Base,
            "--policy", commandLine.Policy!, "--output", commandLine.Output!, "--scope", "coverage", "--full-coverage", "true"]));
        Assert.Equal(["solution-coverage"], ReadPlan(LastOutput).Profile.Producers.Select(item => item.Id));

        var rejected = Options(fixture, planOnly: true) with { FullCoverage = true };
        await Assert.ThrowsAsync<ValidationUsageException>(() => workflow.RunAsync(rejected, CancellationToken.None));
    }

    [Fact]
    public async Task SourceChange_DefaultLocalPlanSelectsCoverageAndPackageChecksWithoutPacking()
    {
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "src/new-feature.cs", "class Feature { }");
        var calls = 0;
        var workflow = new LocalEvidenceWorkflow((_, _) =>
        {
            calls++;
            throw new Xunit.Sdk.XunitException("Planning must not invoke package command.");
        });

        Assert.Equal(0, await workflow.RunAsync(Options(fixture, planOnly: true), CancellationToken.None));
        var plan = ReadPlan(LastOutput);
        Assert.Equal(["package-checks", "solution-coverage"], plan.Profile.Producers.Select(item => item.Id).OrderBy(id => id, StringComparer.Ordinal));
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task CoveragePlan_UsesRunSeamAndStillPassesRealManifestAndArtifactVerification()
    {
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "src/new-feature.cs", "class Feature { }");
        var runCalls = 0;
        var workflow = new LocalEvidenceWorkflow(workflow: async (options, cancellationToken, execution) =>
        {
            runCalls++;
            Assert.Equal(RepositoryEvidenceOperation.Run, options.Operation);
            Assert.Null(execution.ManagedRun.PackageRestoreCache);
            await execution.VerifySourceAsync(cancellationToken);
            return await BuildCompleteProofAsync(options, cancellationToken);
        });

        Assert.Equal(0, await workflow.RunAsync(Options(fixture, scope: "coverage"), CancellationToken.None));

        Assert.Equal(1, runCalls);
        var plan = ReadPlan(LastOutput);
        Assert.Equal("solution-coverage", Assert.Single(plan.Profile.Producers).Id);
        var manifest = ReadManifest(LastOutput);
        Assert.Equal(EvidenceClaimKind.TargetedComplete, manifest.ClaimKind);
        Assert.Equal(EvidenceExecutionVerdict.Passed, manifest.ExecutionVerdict);
        Assert.True(EvidenceManifestBuilder.Verify(plan, manifest));
        Assert.True(File.Exists(Path.Join(LastOutput, "proof", "artifacts", "solution-coverage", "proof", "result.json")));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SourceOrPolicyDriftAfterCompleteRun_PersistsValidObservationOnlyManifest(bool policyDrift, bool summaryUnavailable)
    {
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "src/new-feature.cs", "class Feature { }");
        var runOptions = Options(fixture, scope: "coverage");
        var externalPolicy = TestPathUtils.PathUnder(_root, "external-policy.json");
        if (policyDrift)
        {
            File.Copy(runOptions.Policy!, externalPolicy);
            runOptions = runOptions with { Policy = externalPolicy };
        }
        var workflow = new LocalEvidenceWorkflow(workflow: async (options, cancellationToken, _) =>
        {
            var result = await BuildCompleteProofAsync(options, cancellationToken);
            if (summaryUnavailable)
            {
                var summary = TestPathUtils.PathUnder(options.Output!, "evidence-summary.md");
                File.Delete(summary);
                Directory.CreateDirectory(summary);
            }
            if (summaryUnavailable)
                File.Delete(externalPolicy);
            else if (policyDrift)
                await File.AppendAllTextAsync(externalPolicy, "\n", cancellationToken);
            else
                await ChangeAsync(fixture, "src/new-feature.cs", "class Feature { int Changed; }");
            return result;
        });

        var expectedFailure = summaryUnavailable ? typeof(FileNotFoundException) : typeof(InvalidOperationException);
        var failure = await Assert.ThrowsAsync(expectedFailure, () =>
            workflow.RunAsync(runOptions, CancellationToken.None));

        if (!summaryUnavailable)
            Assert.Contains("source or policy changed", failure.Message, StringComparison.Ordinal);
        var plan = ReadPlan(LastOutput);
        var manifest = ReadManifest(LastOutput);
        Assert.Equal(EvidenceClaimKind.ObservationOnly, manifest.ClaimKind);
        Assert.Equal(EvidenceExecutionVerdict.Passed, manifest.ExecutionVerdict);
        Assert.Equal(EvidenceClaimEligibility.Informational, manifest.Eligibility);
        Assert.True(EvidenceManifestBuilder.Verify(plan, manifest));
        var summaryPath = TestPathUtils.PathUnder(LastOutput, "proof", "evidence-summary.md");
        if (summaryUnavailable)
            Assert.False(File.Exists(summaryPath));
        else
            Assert.Contains("Claim downgraded to ObservationOnly", await File.ReadAllTextAsync(summaryPath));
    }

    [Theory]
    [InlineData("relative")]
    [InlineData("missing")]
    public async Task InvalidSelectedDotnetHost_IsRejectedBeforeProducerExecution(string selection)
    {
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "src/feature.cs", "class Feature { }");
        var options = Options(fixture, scope: "coverage");
        options = options with { Dotnet = selection == "relative" ? "dotnet" : TestPathUtils.PathUnder(_root, "missing-dotnet") };
        var workflow = new LocalEvidenceWorkflow(workflow: (_, _, _) => throw new Xunit.Sdk.XunitException("Invalid host must not execute producers."));

        await Assert.ThrowsAsync<ValidationUsageException>(() => workflow.RunAsync(options, CancellationToken.None));

        Assert.False(File.Exists(Path.Join(LastOutput, "proof", "evidence-manifest.json")));
    }

    [Theory]
    [InlineData("selected")]
    [InlineData("environment")]
    [InlineData("path")]
    public async Task ValidDotnetHostSelection_IsPassedToTheProducer(string selection)
    {
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "src/feature.cs", "class Feature { }");
        var options = Options(fixture, scope: "coverage");
        var executable = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        var host = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator)
            .Select(directory => Path.Join(directory, executable)).First(File.Exists);
        host = Path.GetFullPath(host);
        if (selection == "selected") options = options with { Dotnet = host };
        var previous = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        var workflow = fixture.CreateWorkflow(async (runOptions, token, _) =>
        {
            Assert.Equal(host, runOptions.Dotnet!);
            return await BuildCompleteProofAsync(runOptions, token);
        });

        try
        {
            Environment.SetEnvironmentVariable("DOTNET_HOST_PATH", selection == "environment" ? host : "missing-relative-host");
            Assert.Equal(0, await workflow.RunAsync(options, CancellationToken.None));
        }
        finally
        {
            Environment.SetEnvironmentVariable("DOTNET_HOST_PATH", previous);
        }
    }

    [Theory]
    [InlineData("sdk")]
    [InlineData("")]
    public void DotnetHostSearch_ResolvesRelativeAndEmptyEntriesFromTheInvokingDirectory(string searchEntry)
    {
        var hostDirectory = searchEntry.Length == 0 ? _root : TestPathUtils.PathUnder(_root, searchEntry);
        Directory.CreateDirectory(hostDirectory);
        var executable = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        var host = TestPathUtils.PathUnder(hostDirectory, executable);
        File.WriteAllText(host, string.Empty);
        var originalDirectory = Directory.GetCurrentDirectory();
        var originalHost = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        var originalPath = Environment.GetEnvironmentVariable("PATH");

        try
        {
            Directory.SetCurrentDirectory(_root);
            Environment.SetEnvironmentVariable("DOTNET_HOST_PATH", null);
            Environment.SetEnvironmentVariable("PATH", string.Join(Path.PathSeparator, "missing", searchEntry));

            var currentDirectory = Directory.GetCurrentDirectory();
            var expected = searchEntry.Length == 0
                ? TestPathUtils.PathUnder(currentDirectory, executable)
                : TestPathUtils.PathUnder(currentDirectory, searchEntry, executable);
            Assert.Equal(expected, DotnetHost.Resolve(selected: null));
        }
        finally
        {
            Directory.SetCurrentDirectory(originalDirectory);
            Environment.SetEnvironmentVariable("PATH", originalPath);
            Environment.SetEnvironmentVariable("DOTNET_HOST_PATH", originalHost);
        }
    }

    [Fact]
    public async Task FailedRunWorkflow_DoesNotPublishAProofManifest()
    {
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "src/new-feature.cs", "class Feature { }");
        var workflow = new LocalEvidenceWorkflow(workflow: (_, _, _) => throw new InvalidOperationException("producer startup failed"));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            workflow.RunAsync(Options(fixture, scope: "coverage"), CancellationToken.None));

        Assert.False(File.Exists(Path.Join(LastOutput, "proof", "evidence-manifest.json")));
    }

    [Fact]
    public async Task SameChangedPathsWithNewContent_ProduceADifferentBoundLocalPlan()
    {
        var fixture = await CreateFixtureAsync();
        var workflow = new LocalEvidenceWorkflow((_, _) => throw new Xunit.Sdk.XunitException("Planning must not pack."));
        await ChangeAsync(fixture, "docs/guide.md", "first version");
        await workflow.RunAsync(Options(fixture, planOnly: true), CancellationToken.None);
        var first = ReadPlan(LastOutput);
        await ChangeAsync(fixture, "docs/guide.md", "second version");
        await workflow.RunAsync(Options(fixture, planOnly: true), CancellationToken.None);
        var second = ReadPlan(LastOutput);
        Assert.Equal(first.DiffDigest, second.DiffDigest);
        Assert.NotEqual(first.PlanDigest, second.PlanDigest);
    }

    [Fact]
    public async Task CiCollectionEntryPoint_WritesInputsForTheSamePolicyPlanner()
    {
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "docs/guide.md", "committed docs");
        await GitAsync(fixture.Root, "add", ".");
        await GitAsync(fixture.Root, "commit", "-qm", "docs change");
        var head = (await GitAsync(fixture.Root, "rev-parse", "HEAD")).Trim();
        var eventFile = Path.Join(_root, "event.json");
        await File.WriteAllTextAsync(eventFile, JsonSerializer.Serialize(new { before = fixture.Head, after = head }));
        var collection = Path.Join(_root, "collected");
        Assert.Equal(0, await Program.RunAsync(["collect", "--repository", fixture.Root,
            "--event-file", eventFile, "--event-name", "push", "--workflow-sha", head, "--output", collection]));
        var paths = EvidenceCanonicalJson.Deserialize<NormalizedDiffPath[]>(await File.ReadAllBytesAsync(Path.Join(collection, "changed-paths.json")));
        Assert.Equal("docs/guide.md", Assert.Single(paths).Path);
        using var state = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Join(collection, "source-state.json")));
        Assert.Equal(head, state.RootElement.GetProperty("headCommit").GetString());
        var planned = Path.Join(_root, "ci-plan");
        Assert.Equal(0, await Program.RunAsync(["plan", "--policy", TestPathUtils.PathUnder(fixture.Root, PolicyPath),
            "--changed-paths", Path.Join(collection, "changed-paths.json"), "--output", planned]));
        var plan = EvidenceCanonicalJson.Deserialize<EvidencePlan>(await File.ReadAllBytesAsync(Path.Join(planned, "evidence-plan.json")));
        Assert.Equal("no-evidence", plan.Profile.Id);
    }

    [Fact]
    public async Task StorageChange_PacksCandidateAndPersistsOnlySelectedProducerObservation()
    {
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, StoragePath, "// changed storage producer");
        EvidenceCommandRequest? request = null;
        var workflow = new LocalEvidenceWorkflow((command, _) =>
        {
            request = command;
            var outputIndex = command.Arguments.ToList().IndexOf("--output");
            Directory.CreateDirectory(command.Arguments[outputIndex + 1]);
            var version = command.Arguments.Single(argument => argument.StartsWith("/p:PackageVersion=", StringComparison.Ordinal))["/p:PackageVersion=".Length..];
            File.WriteAllText(Path.Join(command.Arguments[outputIndex + 1], $"ForgeTrust.AppSurface.Cli.{version}.nupkg"), "deliberately invalid package");
            return Task.FromResult(new EvidenceCommandResult(0, "pack output", "pack warning", 1));
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() => workflow.RunAsync(Options(fixture, scope: "native"), CancellationToken.None));

        Assert.NotNull(request);
        Assert.Contains("pack", request!.Arguments);
        Assert.Contains("--configuration", request.Arguments);
        var output = LastOutput;
        Assert.Contains("pack warning", await File.ReadAllTextAsync(Path.Join(output, "package-build.log")));
        var manifest = ReadManifest(output);
        Assert.Equal(["packed-storage"], manifest.ProducerResults.Select(item => item.ProducerId));
        Assert.NotEqual(EvidenceExecutionVerdict.Passed, manifest.ExecutionVerdict);
    }

    [Theory]
    [InlineData(1, false, true)]
    [InlineData(0, true, true)]
    [InlineData(0, false, false)]
    public async Task FailedTruncatedOrMissingPackage_RetainsPackageLogAndNoManifest(int exitCode, bool truncated, bool createPackage)
    {
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, StoragePath, "// changed storage producer");
        var workflow = new LocalEvidenceWorkflow((command, _) =>
        {
            var index = command.Arguments.ToList().IndexOf("--output");
            if (createPackage)
            {
                Directory.CreateDirectory(command.Arguments[index + 1]);
                var version = command.Arguments.Single(argument => argument.StartsWith("/p:PackageVersion=", StringComparison.Ordinal))["/p:PackageVersion=".Length..];
                File.WriteAllText(Path.Join(command.Arguments[index + 1], $"ForgeTrust.AppSurface.Cli.{version}.nupkg"), "invalid");
            }
            return Task.FromResult(new EvidenceCommandResult(exitCode, "stdout", "stderr", 1) { OutputTruncated = truncated });
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() => workflow.RunAsync(Options(fixture, scope: "native"), CancellationToken.None));
        var output = LastOutput;
        Assert.Contains("stdout", await File.ReadAllTextAsync(Path.Join(output, "package-build.log")));
        Assert.False(File.Exists(Path.Join(output, "proof", "evidence-manifest.json")));
    }

    [Fact]
    public async Task SourceDriftDuringPackageBuild_RejectsBeforeManifestCreation()
    {
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, StoragePath, "// initial change");
        var workflow = new LocalEvidenceWorkflow((command, _) =>
        {
            File.WriteAllText(TestPathUtils.PathUnder(fixture.Root, StoragePath), "// changed while collecting");
            var index = command.Arguments.ToList().IndexOf("--output");
            Directory.CreateDirectory(command.Arguments[index + 1]);
            var version = command.Arguments.Single(argument => argument.StartsWith("/p:PackageVersion=", StringComparison.Ordinal))["/p:PackageVersion=".Length..];
            File.WriteAllText(Path.Join(command.Arguments[index + 1], $"ForgeTrust.AppSurface.Cli.{version}.nupkg"), "invalid package");
            return Task.FromResult(new EvidenceCommandResult(0, "built", string.Empty, 1));
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() => workflow.RunAsync(Options(fixture, scope: "native"), CancellationToken.None));
        Assert.False(File.Exists(Path.Join(LastOutput, "proof", "evidence-manifest.json")));
    }

    [Fact]
    public async Task OutputCollisionAndCancellationAreRejected()
    {
        var fixture = await CreateFixtureAsync();
        var workflow = new LocalEvidenceWorkflow();
        var collision = TestPathUtils.PathUnder(_root, "existing");
        Directory.CreateDirectory(collision);
        var collisionOptions = Options(fixture);
        collisionOptions = collisionOptions with { Output = collision };
        await Assert.ThrowsAsync<ValidationUsageException>(() => workflow.RunAsync(collisionOptions, CancellationToken.None));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => workflow.RunAsync(Options(fixture), cancelled.Token));
    }

    public void Dispose() => NativeEvidenceTestDirectory.Delete(_root);

    [Fact]
    public async Task ManagedOutput_ArchivesVerifiableProofFromRepositoryWorkflow()
    {
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "docs/guide.md", "local docs change");
        var options = ManagedOptions(fixture);
        var workflow = new LocalEvidenceWorkflow((_, _) => throw new Xunit.Sdk.XunitException("Docs do not select a producer."));

        Assert.Equal(0, await workflow.RunAsync(options, CancellationToken.None));

        var retained = TestPathUtils.PathUnder(fixture.Root, "TestResults", "repository-evidence", "local");
        var extracted = TestPathUtils.PathUnder(_root, "extracted");
        ZipFile.ExtractToDirectory(TestPathUtils.PathUnder(retained, "latest.zip"), extracted);
        Assert.Equal(
            await File.ReadAllBytesAsync(TestPathUtils.PathUnder(extracted, "plan", "evidence-plan.json")),
            await File.ReadAllBytesAsync(TestPathUtils.PathUnder(extracted, "proof", "evidence-plan.json")));
        var summary = await File.ReadAllTextAsync(TestPathUtils.PathUnder(extracted, "proof", "evidence-summary.md"));
        Assert.Contains("Claim: `NoEvidenceRequired`", summary, StringComparison.Ordinal);
        Assert.True(File.Exists(TestPathUtils.PathUnder(extracted, "proof", "selection.json")));
        var manifest = ReadManifest(extracted);
        Assert.Equal(EvidenceClaimKind.NoEvidenceRequired, manifest.ClaimKind);
        await RepositoryEvidenceWorkflow.VerifyAsync(ReadPlan(extracted), manifest,
            TestPathUtils.PathUnder(extracted, "proof", "artifacts"), CancellationToken.None);
    }

    [Fact]
    public async Task ManagedOutput_ReportsRetainedArchivePath()
    {
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "docs/guide.md", "local docs change");
        var options = ManagedOptions(fixture);
        var workflow = new LocalEvidenceWorkflow((_, _) => throw new Xunit.Sdk.XunitException("Docs do not select a producer."));
        var retainedArchive = TestPathUtils.PathUnder(fixture.Root, "TestResults", "repository-evidence", "local", "latest.zip");

        bool? archivePresentAtSuccess = null;
        var result = await CaptureConsoleOutputAsync(() => workflow.RunAsync(options, CancellationToken.None), line =>
        {
            if (line?.StartsWith("Local evidence gate passed:", StringComparison.Ordinal) == true)
                archivePresentAtSuccess ??= File.Exists(retainedArchive);
        });

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(["Local evidence output: " + retainedArchive], LocalEvidenceOutputLines(result.Output));
        Assert.True(archivePresentAtSuccess, "The archive must exist when the workflow first announces success.");
    }

    [Fact]
    public async Task ManagedOutput_ReusesVerifiedPassWithoutExecutingOrRewritingProof()
    {
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "src/feature.cs", "class Feature { }");
        var options = ManagedOptions(fixture, scope: "coverage");
        var workflow = fixture.CreateWorkflow(BuildCompleteFreshProofAsync);
        Assert.Equal(0, await workflow.RunAsync(options, CancellationToken.None));

        var archive = TestPathUtils.PathUnder(fixture.Root, "TestResults", "repository-evidence", "local", "latest.zip");
        var original = await File.ReadAllBytesAsync(archive);
        var originalWrite = File.GetLastWriteTimeUtc(archive);
        await ChangeAsync(fixture, "src/obj/ignored-generated-input", "ordinary build output");
        await ChangeAsync(fixture, "TestResults/repository-evidence/local/.scratch/package-restore/owned-output",
            "validator-owned restore output");
        var cached = fixture.CreateWorkflow((_, _, _) =>
            throw new Xunit.Sdk.XunitException("A matching verified pass must skip producer execution."));
        var result = await CaptureConsoleOutputAsync(() => cached.RunAsync(options, CancellationToken.None));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(["Local evidence output: " + archive], LocalEvidenceOutputLines(result.Output));
        Assert.Contains("reused the verified pass", result.Output, StringComparison.Ordinal);
        Assert.Equal(original, await File.ReadAllBytesAsync(archive));
        Assert.Equal(originalWrite, File.GetLastWriteTimeUtc(archive));
    }

    [Theory]
    [InlineData("true", "false")]
    [InlineData("false", "true")]
    public async Task ManagedCoverage_SettingsPolicyFlipInvalidatesTheOuterArchive(string before, string after)
    {
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "src/feature.cs", "class Feature { }");
        await ChangeAsync(fixture, "Tests/policy.runsettings", Settings(before));
        var options = ManagedOptions(fixture, scope: "coverage");
        var runs = 0;
        var evaluations = 0;
        var workflow = fixture.CreateWorkflow((runOptions, token, _) =>
        {
            runs++;
            return BuildCompleteProofAsync(runOptions, token);
        }, (request, _) =>
        {
            Interlocked.Increment(ref evaluations);
            Assert.Equal(fixture.Root, request.WorkingDirectory);
            Assert.Equal("msbuild", request.Arguments[0]);
            Assert.Contains("-property:Configuration=Release", request.Arguments);
            Assert.Contains(TestPathUtils.PathUnder(fixture.Root, "Tests", "Fixture.Tests.csproj"), request.Arguments);
            Assert.Equal(TimeSpan.FromSeconds(15), request.Timeout);
            Assert.Equal(32 * 1024, request.MaximumOutputBytes);
            return Task.FromResult(fixture.Evaluate(request));
        });

        await VerifyInitialReuseAsync(workflow, options);
        Assert.Equal(1, runs);
        Assert.True(evaluations >= 3);

        await ChangeAsync(fixture, "Tests/policy.runsettings", Settings(after));
        await AssertFreshRunAsync(workflow, options, "validation inputs changed.");
        Assert.Equal(2, runs);
        await AssertReusedRunAsync(workflow, options);
        Assert.Equal(2, runs);
    }

    [Fact]
    public async Task ManagedCoverage_UnstableEvaluationBeforeLaunchRunsFreshWithoutRecordingAReceipt()
    {
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "src/feature.cs", "class Feature { }");
        await ChangeAsync(fixture, "Tests/first.runsettings", Settings("true"));
        await ChangeAsync(fixture, "Tests/second.runsettings", Settings("false"));
        var options = ManagedOptions(fixture, scope: "coverage");
        var runs = 0;
        var evaluations = 0;
        var workflow = fixture.CreateWorkflow((runOptions, token, _) =>
        {
            runs++;
            return BuildCompleteProofAsync(runOptions, token);
        }, (_, _) =>
        {
            var name = Interlocked.Increment(ref evaluations) == 1 ? "first.runsettings" : "second.runsettings";
            return Task.FromResult(Fixture.EvaluationResult("Release", "net10.0",
                TestPathUtils.PathUnder(fixture.Root, "Tests", name)));
        });

        Assert.Equal(0, await workflow.RunAsync(options, CancellationToken.None));
        Assert.Equal(1, runs);
        Assert.False(File.Exists(TestPathUtils.PathUnder(fixture.Root, ".git", "appsurface-local-evidence", "latest-pass.json")));

        await VerifyInitialReuseAsync(workflow, options);
        Assert.Equal(2, runs);
    }

    [Fact]
    public async Task CoverageIdentity_UsesScopedProjectsAndTheirConfigurationAndRejectsUnsafeInputs()
    {
        var fixture = await CreateFixtureAsync();
        var scope = new EvidenceCoverageScope(["Tests/Fixture.Tests.csproj"], [new("src/**", "Fixture")]);
        var producer = ScopedCoverageProducer.Declaration("scoped-fixture", scope) with
        {
            CoverageExecution = new("Release"),
        };
        var profile = new EvidenceProfile("scoped", EvidenceProfileScope.Targeted, [], [producer], []);
        var settlement = new RepositoryCommandSettlement();
        var calls = 0;
        var dotnet = DotnetHost.Resolve(null);
        var sdkBasePath = await GetSdkBasePathAsync(dotnet, fixture.Root);
        Task<EvidenceCommandResult> Evaluate(EvidenceCommandRequest request, CancellationToken token)
        {
            calls++;
            Assert.Contains("-property:Configuration=Release", request.Arguments);
            Assert.Contains(request.Arguments[1], new[]
            {
                TestPathUtils.PathUnder(fixture.Root, "Tests", "Fixture.Tests.csproj"),
                TestPathUtils.PathUnder(fixture.Root, "Tests", "Other.Tests.csproj"),
            });
            return Task.FromResult(fixture.Evaluate(request));
        }

        var original = await LocalCoverageReloadIdentity.CaptureAsync(fixture.Root, dotnet, profile, settlement, Evaluate,
            CancellationToken.None, sdkBasePath);
        Assert.NotNull(original);
        Assert.True(calls > 0);
        var initialCalls = calls;

        // Scoped execution selects explicit projects even when they are outside the solution.
        var outsideSolution = profile with
        {
            Producers = [producer with { CoverageScope = scope with { Projects = ["Tests/Other.Tests.csproj"] } }],
        };
        Assert.NotNull(await LocalCoverageReloadIdentity.CaptureAsync(fixture.Root, dotnet, outsideSolution, settlement, Evaluate,
            CancellationToken.None, sdkBasePath));
        Assert.Equal(initialCalls + 1, calls);

        var missingProject = profile with
        {
            Producers = [producer with { CoverageScope = scope with { Projects = ["Tests/Missing.Tests.csproj"] } }],
        };
        Assert.Null(await LocalCoverageReloadIdentity.CaptureAsync(fixture.Root, dotnet, missingProject, settlement, Evaluate,
            CancellationToken.None, sdkBasePath));
        Assert.Equal(initialCalls + 1, calls);

        var external = TestPathUtils.PathUnder(_root, "external.runsettings");
        await File.WriteAllTextAsync(external, Settings("true"));
        var unsafeIdentity = await LocalCoverageReloadIdentity.CaptureAsync(fixture.Root, dotnet, profile, settlement,
            (_, _) => Task.FromResult(Fixture.EvaluationResult("Release", "net10.0", external)), CancellationToken.None, sdkBasePath);
        Assert.Null(unsafeIdentity);

        var undeclared = TestPathUtils.PathUnder(fixture.Root, ".git", "private.runsettings");
        await File.WriteAllTextAsync(undeclared, Settings("false"));
        Assert.Null(await LocalCoverageReloadIdentity.CaptureAsync(fixture.Root, dotnet, profile, settlement,
            (_, _) => Task.FromResult(Fixture.EvaluationResult("Release", "net10.0", undeclared)), CancellationToken.None, sdkBasePath));

        var missing = TestPathUtils.PathUnder(fixture.Root, "Tests", "missing.runsettings");
        Assert.Null(await LocalCoverageReloadIdentity.CaptureAsync(fixture.Root, dotnet, profile, settlement,
            (_, _) => Task.FromResult(Fixture.EvaluationResult("Release", "net10.0", missing)), CancellationToken.None, sdkBasePath));
    }

    [Fact]
    public async Task CoverageIdentity_BindsSettingsBytesConfigurationAndSolutionSelectionIndependently()
    {
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "Tests/policy.runsettings", Settings("true"));
        var solution = new EvidenceProfile("solution", EvidenceProfileScope.Targeted, [],
            [EvidenceProducerCatalog.Declaration(EvidenceProducerCatalog.SolutionCoverageId)], []);
        var scope = new EvidenceCoverageScope(["Tests/Fixture.Tests.csproj"], [new("src/**", "Fixture")]);
        var scoped = new EvidenceProfile("scoped", EvidenceProfileScope.Targeted, [],
            [ScopedCoverageProducer.Declaration("scoped-fixture", scope)], []);
        var settlement = new RepositoryCommandSettlement();
        var dotnet = DotnetHost.Resolve(null);
        var sdkBasePath = await GetSdkBasePathAsync(dotnet, fixture.Root);
        Task<EvidenceCommandResult> Evaluate(EvidenceCommandRequest request, CancellationToken _) =>
            Task.FromResult(fixture.Evaluate(request));
        Task<string?> Capture(EvidenceProfile profile) =>
            LocalCoverageReloadIdentity.CaptureAsync(fixture.Root, dotnet, profile, settlement, Evaluate, CancellationToken.None, sdkBasePath);

        var initial = await Capture(solution);
        var scopedInitial = await Capture(scoped);
        Assert.NotNull(initial);
        Assert.NotNull(scopedInitial);
        Assert.NotEqual(initial, scopedInitial); // Release solution and default Debug scoped execution.
        Assert.Equal(initial, await Capture(solution));

        await ChangeAsync(fixture, "Tests/policy.runsettings", Settings("false"));
        var changed = await Capture(solution);
        Assert.NotNull(changed);
        Assert.NotEqual(initial, changed);
        await ChangeAsync(fixture, "Tests/policy.runsettings", Settings("true"));
        Assert.Equal(initial, await Capture(solution));

        await ChangeAsync(fixture, "ForgeTrust.AppSurface.slnx",
            "<Solution><Project Path=\"Tests/Fixture.Tests.csproj\" /><Project Path=\"Tests/Other.Tests.csproj\" /></Solution>");
        Assert.NotEqual(initial, await Capture(solution));
        Assert.Equal(scopedInitial, await Capture(scoped));
    }

    [Fact]
    public async Task ManagedCoverage_SettingsChangeDuringArchiveVerificationRejectsTheHit()
    {
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "src/feature.cs", "class Feature { }");
        await ChangeAsync(fixture, "Tests/policy.runsettings", Settings("true"));
        var options = ManagedOptions(fixture, scope: "coverage");
        var workflow = fixture.CreateWorkflow(BuildCompleteFreshProofAsync);
        await VerifyInitialReuseAsync(workflow, options);

        var retained = TestPathUtils.PathUnder(fixture.Root, "TestResults", "repository-evidence", "local");
        var planJson = ReadArchive(retained, "latest.zip", "plan/evidence-plan.json");
        Assert.NotNull(planJson);
        var plan = EvidenceCanonicalJson.Deserialize<EvidencePlan>(System.Text.Encoding.UTF8.GetBytes(planJson));
        var inputs = new LocalEvidenceInputFingerprint.Inputs(fixture.Root, fixture.Head, fixture.Head, plan.PlanDigest,
            EvidenceDigest.Sha256(await File.ReadAllBytesAsync(options.Policy!)), options.Scope, DotnetHost.Resolve(null),
            false, plan.Profile);
        var settlement = new RepositoryCommandSettlement();
        var control = TestPathUtils.PathUnder(fixture.Root, ".git", "appsurface-local-evidence");
        var reuse = new LocalEvidenceReuse(control, TestPathUtils.PathUnder(retained, "latest.zip"));
        var result = await reuse.BeginAsync(token => LocalEvidenceInputFingerprint.CaptureAsync(inputs, settlement, token,
                (request, cancellation) => fixture.ProbeAsync(request, cancellation)), forceFresh: false,
            async _ => await ChangeAsync(fixture, "Tests/policy.runsettings", Settings("false")), CancellationToken.None);

        Assert.Equal(LocalEvidenceReuse.Decision.InputsChanged, result.Decision);
        Assert.False(File.Exists(TestPathUtils.PathUnder(control, "latest-pass.json")));
        await AssertFreshRunAsync(workflow, options, "no retained pass was found.");
        await AssertReusedRunAsync(workflow, options);
    }

    [Fact]
    public async Task OuterArchive_TestProducersRemainFreshOnlyAndDoNotLaunchCoverageProbes()
    {
        var fixture = await CreateFixtureAsync();
        var coverage = EvidenceProducerCatalog.Declaration(EvidenceProducerCatalog.SolutionCoverageId);
        var test = new EvidenceProducerDeclaration("test", EvidenceTestProducerContract.Kind, "1.0.0", [], [], [], 60);
        var profile = new EvidenceProfile("mixed", EvidenceProfileScope.Targeted, [], [coverage, test], []);
        var inputs = new LocalEvidenceInputFingerprint.Inputs(fixture.Root, fixture.Head, fixture.Head, "plan", "policy",
            "coverage", DotnetHost.Resolve(null), false, profile);
        var snapshot = await LocalEvidenceInputFingerprint.CaptureAsync(inputs, new RepositoryCommandSettlement(),
            CancellationToken.None, (_, _) => throw new Xunit.Sdk.XunitException("Fresh-only profiles must not probe."));

        Assert.Null(snapshot.Digest);
        Assert.Equal(LocalEvidenceInputFingerprint.UnavailableReason.FreshProducerRequired, snapshot.Reason);
    }

    [Fact]
    public void CoverageIdentity_OnlyKnownProducerShapesCanReuseAnArchive()
    {
        var profile = new EvidenceProfile("coverage", EvidenceProfileScope.Targeted, [], [], []);
        foreach (var id in new[]
        {
            EvidenceProducerCatalog.SolutionCoverageId,
            EvidenceProducerCatalog.PackageChecksId,
            EvidenceProducerCatalog.PackedStorageId,
            EvidenceProducerCatalog.InstalledConsumerId,
        })
        {
            var producer = EvidenceProducerCatalog.Declaration(id);
            Assert.True(LocalCoverageReloadIdentity.AllowsArchiveReuse(profile with { Producers = [producer] }));
            Assert.False(LocalCoverageReloadIdentity.AllowsArchiveReuse(profile with
            {
                Producers = [producer with { Kind = "unknown" }],
            }));
        }

        var unknown = new EvidenceProducerDeclaration("custom", "repository-validation", "1", [], [], [], 60);
        Assert.False(LocalCoverageReloadIdentity.AllowsArchiveReuse(profile with { Producers = [unknown] }));
    }

    [Fact]
    public void CoverageIdentity_SdkOverridesMustResolveToTheSelectedSdk()
    {
        var sdk = TestPathUtils.PathUnder(_root, "sdk");
        var msbuild = TestPathUtils.PathUnder(sdk, "MSBuild.dll");
        var sdks = TestPathUtils.PathUnder(sdk, "Sdks");
        Assert.True(LocalCoverageReloadIdentity.HasSafeSdkEnvironment(null, new Dictionary<string, string?>()));
        Assert.True(LocalCoverageReloadIdentity.HasSafeSdkEnvironment(sdk, new Dictionary<string, string?>
        {
            ["Path"] = "unrelated",
            ["msbuild_exe_path"] = msbuild,
            ["MSBuildSDKsPath"] = sdks,
        }));

        foreach (var name in new[] { "MSBUILDENABLEALLPROPERTYFUNCTIONS", "msbuildadditionalSdkresolversfolder" })
        {
            Assert.False(LocalCoverageReloadIdentity.HasSafeSdkEnvironment(sdk,
                new Dictionary<string, string?> { [name] = "" }));
        }

        foreach (var name in new[] { "MSBUILD_EXE_PATH", "MSBuildSDKsPath" })
        {
            var expected = name == "MSBUILD_EXE_PATH" ? msbuild : sdks;
            Assert.False(LocalCoverageReloadIdentity.HasSafeSdkEnvironment(null,
                new Dictionary<string, string?> { [name] = expected }));
            foreach (var value in new string?[] { null, "", "relative", TestPathUtils.PathUnder(_root, "other-sdk") })
            {
                Assert.False(LocalCoverageReloadIdentity.HasSafeSdkEnvironment(sdk,
                    new Dictionary<string, string?> { [name] = value }));
            }
        }
    }

    [Fact]
    public async Task CoverageFingerprint_WithoutDotnetCannotProbeOrReuse()
    {
        var fixture = await CreateFixtureAsync();
        var profile = new EvidenceProfile("coverage", EvidenceProfileScope.Targeted, [],
            [EvidenceProducerCatalog.Declaration(EvidenceProducerCatalog.SolutionCoverageId)], []);
        var inputs = new LocalEvidenceInputFingerprint.Inputs(fixture.Root, fixture.Head, fixture.Head,
            "plan", "policy", "coverage", null, false, profile);
        var snapshot = await LocalEvidenceInputFingerprint.CaptureAsync(inputs, new RepositoryCommandSettlement(),
            CancellationToken.None, (_, _) => throw new Xunit.Sdk.XunitException("A missing host must not probe."));

        Assert.Null(snapshot.Digest);
        Assert.Equal(LocalEvidenceInputFingerprint.UnavailableReason.CoverageIdentityUnavailable, snapshot.Reason);
    }

    [Fact]
    public async Task CoverageIdentity_RejectsUnsupportedProfilesAndInvalidSelectionsBeforeProbing()
    {
        var fixture = await CreateFixtureAsync();
        var dotnet = DotnetHost.Resolve(null);
        var sdk = await GetSdkBasePathAsync(dotnet, fixture.Root);
        var settlement = new RepositoryCommandSettlement();
        var solution = EvidenceProducerCatalog.Declaration(EvidenceProducerCatalog.SolutionCoverageId);
        var scope = new EvidenceCoverageScope(["Tests/Fixture.Tests.csproj"], [new("src/**", "Fixture")]);
        var scoped = ScopedCoverageProducer.Declaration("scoped-fixture", scope);
        var profile = new EvidenceProfile("coverage", EvidenceProfileScope.Targeted, [], [solution], []);
        Task<EvidenceCommandResult> Unexpected(EvidenceCommandRequest _, CancellationToken __) =>
            throw new Xunit.Sdk.XunitException("An invalid selection must not probe.");
        Task<string?> Capture(EvidenceProfile selection, string? root = null, string? host = null) =>
            LocalCoverageReloadIdentity.CaptureAsync(root ?? fixture.Root, host ?? dotnet, selection, settlement,
                Unexpected, CancellationToken.None, sdk);

        Assert.Null(await Capture(profile, root: "relative"));
        Assert.Null(await Capture(profile, host: "dotnet"));
        Assert.Null(await Capture(profile, root: TestPathUtils.PathUnder(fixture.Root, "Tests")));
        Assert.Null(await Capture(profile with { Producers = [] }));
        Assert.Null(await Capture(profile with { Producers = [solution with { Kind = "unknown" }] }));
        Assert.Null(await Capture(profile with { Producers = [scoped with { CoverageScope = scope with { Projects = [] } }] }));
        Assert.Null(await Capture(profile with
        {
            Producers = [scoped with { CoverageScope = scope with { Projects = ["Tests/Fixture.Tests.csproj", "tests/fixture.tests.csproj"] } }],
        }));
        Assert.Null(await Capture(profile with
        {
            Producers = [scoped with { CoverageScope = scope with { Projects = ["../Fixture.Tests.csproj"] } }],
        }));
    }

    [Fact]
    public async Task CoverageIdentity_RejectsFailedAmbiguousAndChangingSolutionListings()
    {
        var fixture = await CreateFixtureAsync();
        var dotnet = DotnetHost.Resolve(null);
        var sdk = await GetSdkBasePathAsync(dotnet, fixture.Root);
        var profile = new EvidenceProfile("solution", EvidenceProfileScope.Targeted, [],
            [EvidenceProducerCatalog.Declaration(EvidenceProducerCatalog.SolutionCoverageId)], []);
        var settlement = new RepositoryCommandSettlement();
        var valid = fixture.Evaluate(new EvidenceCommandRequest(dotnet,
            ["sln", TestPathUtils.PathUnder(fixture.Root, "ForgeTrust.AppSurface.slnx"), "list"],
            fixture.Root, TimeSpan.FromSeconds(15)));
        var tooMany = string.Join('\n', Enumerable.Range(0, 1025).Select(i => $"Tests/P{i}.Tests.csproj"));
        foreach (var response in new[]
        {
            valid with { ExitCode = 1 },
            valid with { OutputTruncated = true },
            valid with { StandardError = "warning" },
            valid with { StandardOutput = "Project(s)\nTests/Library.csproj" },
            valid with { StandardOutput = "Tests/Fixture.Tests.csproj\nTests/fixture.Tests.csproj" },
            valid with { StandardOutput = "../Bad.Tests.csproj" },
            valid with { StandardOutput = tooMany },
        })
        {
            var calls = 0;
            var identity = await LocalCoverageReloadIdentity.CaptureAsync(fixture.Root, dotnet, profile, settlement,
                (request, _) =>
                {
                    calls++;
                    Assert.Equal("sln", request.Arguments[0]);
                    return Task.FromResult(response);
                }, CancellationToken.None, sdk);
            Assert.Null(identity);
            Assert.Equal(1, calls);
        }

        var changed = await LocalCoverageReloadIdentity.CaptureAsync(fixture.Root, dotnet, profile, settlement,
            async (request, _) =>
            {
                Assert.Equal("sln", request.Arguments[0]);
                await ChangeAsync(fixture, "ForgeTrust.AppSurface.slnx", "<Solution />");
                return valid;
            }, CancellationToken.None, sdk);
        Assert.Null(changed);
    }

    [Fact]
    public async Task CoverageIdentity_FailedEvaluationsAndRecoverableExceptionsRequireAMiss()
    {
        var fixture = await CreateFixtureAsync();
        var dotnet = DotnetHost.Resolve(null);
        var sdk = await GetSdkBasePathAsync(dotnet, fixture.Root);
        var scope = new EvidenceCoverageScope(["Tests/Fixture.Tests.csproj"], [new("src/**", "Fixture")]);
        var profile = new EvidenceProfile("scoped", EvidenceProfileScope.Targeted, [],
            [ScopedCoverageProducer.Declaration("scoped-fixture", scope)], []);
        var valid = Fixture.EvaluationResult("Debug", "net10.0");
        foreach (var response in new[]
        {
            valid with { ExitCode = 1 },
            valid with { OutputTruncated = true },
            valid with { StandardError = "warning" },
            valid with { StandardOutput = "" },
            valid with { StandardOutput = "{" },
            valid with { StandardOutput = "{}" },
            Fixture.EvaluationResult("Release", "net10.0"),
        })
        {
            Assert.Null(await LocalCoverageReloadIdentity.CaptureAsync(fixture.Root, dotnet, profile,
                new RepositoryCommandSettlement(), (request, _) =>
                {
                    Assert.Equal("msbuild", request.Arguments[0]);
                    Assert.Contains("-property:Configuration=Debug", request.Arguments);
                    return Task.FromResult(response);
                }, CancellationToken.None, sdk));
        }

        foreach (var failure in new Exception[]
        {
            new IOException("unavailable"),
            new UnauthorizedAccessException("unavailable"),
            new ArgumentException("unavailable"),
            new InvalidOperationException("unavailable"),
            new NotSupportedException("unavailable"),
            new EvidenceCommandException("start_failed", "unavailable"),
        })
        {
            Assert.Null(await LocalCoverageReloadIdentity.CaptureAsync(fixture.Root, dotnet, profile,
                new RepositoryCommandSettlement(), (_, _) => Task.FromException<EvidenceCommandResult>(failure),
                CancellationToken.None, sdk));
        }

        var unexpected = new FormatException("unexpected");
        var propagated = await Assert.ThrowsAsync<FormatException>(() =>
            LocalCoverageReloadIdentity.CaptureAsync(fixture.Root, dotnet, profile, new RepositoryCommandSettlement(),
                (request, _) =>
                {
                    Assert.Equal(dotnet, request.FileName);
                    Assert.Equal(fixture.Root, request.WorkingDirectory);
                    Assert.Equal(TimeSpan.FromSeconds(15), request.Timeout);
                    Assert.Equal(32 * 1024, request.MaximumOutputBytes);
                    Assert.Equal(new[]
                    {
                        "msbuild", TestPathUtils.PathUnder(fixture.Root, "Tests", "Fixture.Tests.csproj"),
                        "-getProperty:Configuration,TargetFramework,TargetFrameworks,VSTestSetting,RunSettingsFilePath,VSTestCLIRunSettings",
                        "-property:Configuration=Debug", "-nologo",
                    }, request.Arguments);
                    return Task.FromException<EvidenceCommandResult>(unexpected);
                }, CancellationToken.None, sdk));
        Assert.Same(unexpected, propagated);
    }

    [Fact]
    public async Task CoverageIdentity_CancellationAndUnconfirmedCleanupPropagate()
    {
        var fixture = await CreateFixtureAsync();
        var dotnet = DotnetHost.Resolve(null);
        var sdk = await GetSdkBasePathAsync(dotnet, fixture.Root);
        var scope = new EvidenceCoverageScope(["Tests/Fixture.Tests.csproj"], [new("src/**", "Fixture")]);
        var profile = new EvidenceProfile("scoped", EvidenceProfileScope.Targeted, [],
            [ScopedCoverageProducer.Declaration("scoped-fixture", scope)], []);
        var settlement = new RepositoryCommandSettlement();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Task<EvidenceCommandResult> Unexpected(EvidenceCommandRequest _, CancellationToken __) =>
            throw new Xunit.Sdk.XunitException("A cancelled capture must not probe.");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            LocalCoverageReloadIdentity.CaptureAsync(fixture.Root, dotnet, profile, settlement, Unexpected, cancelled.Token, sdk));

        using var duringProbe = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            LocalCoverageReloadIdentity.CaptureAsync(fixture.Root, dotnet, profile, settlement, (_, token) =>
            {
                duringProbe.Cancel();
                token.ThrowIfCancellationRequested();
                throw new Xunit.Sdk.XunitException("The probe must observe cancellation.");
            }, duringProbe.Token, sdk));

        var failure = new EvidenceCommandException(EvidenceCommandException.CleanupFailedCode, "cleanup unconfirmed");
        var actual = await Assert.ThrowsAsync<EvidenceCommandException>(() =>
            LocalCoverageReloadIdentity.CaptureAsync(fixture.Root, dotnet, profile, settlement,
                (_, _) => Task.FromException<EvidenceCommandResult>(failure), CancellationToken.None, sdk));
        Assert.Same(failure, actual);
        Assert.True(settlement.HasUnconfirmedCleanup);
    }

    [Fact]
    public async Task CoverageIdentity_RejectsLinkedSolutionAndProjectInputs()
    {
        var fixture = await CreateFixtureAsync();
        var dotnet = DotnetHost.Resolve(null);
        var sdk = await GetSdkBasePathAsync(dotnet, fixture.Root);
        var scope = new EvidenceCoverageScope(["Tests/Fixture.Tests.csproj"], [new("src/**", "Fixture")]);
        var profile = new EvidenceProfile("scoped", EvidenceProfileScope.Targeted, [],
            [ScopedCoverageProducer.Declaration("scoped-fixture", scope)], []);
        Task<EvidenceCommandResult> Unexpected(EvidenceCommandRequest _, CancellationToken __) =>
            throw new Xunit.Sdk.XunitException("Linked inputs must not be evaluated.");
        Task<string?> Capture() => LocalCoverageReloadIdentity.CaptureAsync(fixture.Root, dotnet, profile,
            new RepositoryCommandSettlement(), Unexpected, CancellationToken.None, sdk);

        var solution = TestPathUtils.PathUnder(fixture.Root, "ForgeTrust.AppSurface.slnx");
        var savedSolution = TestPathUtils.PathUnder(_root, "saved.slnx");
        File.Copy(solution, savedSolution);
        File.Delete(solution);
        try
        {
            File.CreateSymbolicLink(solution, savedSolution);
        }
        catch (Exception exception) when (OperatingSystem.IsWindows() && exception is IOException or UnauthorizedAccessException)
        {
            return; // Windows can deny creation of symbolic links to the test account.
        }
        Assert.Null(await Capture());

        File.Delete(solution);
        File.Copy(savedSolution, solution);
        var project = TestPathUtils.PathUnder(fixture.Root, "Tests", "Fixture.Tests.csproj");
        var other = TestPathUtils.PathUnder(fixture.Root, "Tests", "Other.Tests.csproj");
        File.Delete(project);
        File.CreateSymbolicLink(project, other);
        Assert.Null(await Capture());
    }

    [Fact]
    public async Task CoverageIdentity_RealSdkEvaluatesSelectedFrameworksWithoutBuilding()
    {
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "Tests/Fixture.Tests.csproj",
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup>"
            + "<TargetFrameworks>net10.0;net9.0</TargetFrameworks>"
            + "<IsTestProject>true</IsTestProject>"
            + "<RunSettingsFilePath>$(MSBuildProjectDirectory)/policy.runsettings</RunSettingsFilePath>"
            + "</PropertyGroup></Project>");
        await ChangeAsync(fixture, "Tests/policy.runsettings", Settings("true"));
        var dotnet = DotnetHost.Resolve(null);
        var sdk = await GetSdkBasePathAsync(dotnet, fixture.Root);
        var profile = new EvidenceProfile("solution", EvidenceProfileScope.Targeted, [],
            [EvidenceProducerCatalog.Declaration(EvidenceProducerCatalog.SolutionCoverageId)], []);
        Task<string?> Capture() => LocalCoverageReloadIdentity.CaptureAsync(fixture.Root, dotnet, profile,
            new RepositoryCommandSettlement(), null, CancellationToken.None, sdk);

        var original = await Capture();
        Assert.NotNull(original);
        Assert.Equal(original, await Capture());
        await ChangeAsync(fixture, "Tests/policy.runsettings", Settings("false"));
        var changed = await Capture();
        Assert.NotNull(changed);
        Assert.NotEqual(original, changed);
        Assert.False(Directory.Exists(TestPathUtils.PathUnder(fixture.Root, "Tests", "obj")));
        Assert.False(Directory.Exists(TestPathUtils.PathUnder(fixture.Root, "Tests", "bin")));
    }

    private static string Settings(string value) =>
        "<RunSettings><RunConfiguration><EnvironmentVariables><DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE>"
        + value + "</DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE></EnvironmentVariables></RunConfiguration></RunSettings>";

    [Fact]
    public async Task ManagedOutput_ArchivePathReplacementDuringHashInvalidatesReceiptAndRunsFresh()
    {
        if (OperatingSystem.IsWindows())
            return;

        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "docs/guide.md", "local docs change");
        var options = ManagedOptions(fixture);
        var producerRuns = 0;
        var workflow = fixture.CreateWorkflow(async (runOptions, token, _) =>
        {
            producerRuns++;
            return await BuildCompleteProofAsync(runOptions, token);
        });

        await VerifyInitialReuseAsync(workflow, options);
        Assert.Equal(1, producerRuns);

        var retained = TestPathUtils.PathUnder(fixture.Root, "TestResults", "repository-evidence", "local");
        var archive = TestPathUtils.PathUnder(retained, "latest.zip");
        var control = TestPathUtils.PathUnder(fixture.Root, ".git", "appsurface-local-evidence");
        var receipt = TestPathUtils.PathUnder(control, "latest-pass.json");
        var plan = ReadArchive(retained, "latest.zip", "plan/evidence-plan.json");
        Assert.NotNull(plan);
        var archivedPlan = EvidenceCanonicalJson.Deserialize<EvidencePlan>(System.Text.Encoding.UTF8.GetBytes(plan));
        var policyBytes = await File.ReadAllBytesAsync(options.Policy!);
        var inputs = new LocalEvidenceInputFingerprint.Inputs(fixture.Root, fixture.Head, fixture.Head,
            archivedPlan.PlanDigest, EvidenceDigest.Sha256(policyBytes), options.Scope, null, false, archivedPlan.Profile);
        var replacements = 0;
        var reuse = new LocalEvidenceReuse(control, archive, async (stream, token) =>
        {
            replacements++;
            var replacement = TestPathUtils.PathUnder(retained, "replacement.zip");
            await File.WriteAllTextAsync(replacement, "replaced archive bytes", token);
            File.Move(replacement, archive, overwrite: true);
            return await ValidationProof.HashAsync(stream, token);
        });
        var settlement = new RepositoryCommandSettlement();
        var decision = await reuse.BeginAsync(token => LocalEvidenceInputFingerprint.CaptureAsync(inputs, settlement, token,
                (request, cancellation) => fixture.ProbeAsync(request, cancellation)),
            forceFresh: false, _ => Task.CompletedTask, CancellationToken.None);

        Assert.Equal(LocalEvidenceReuse.Decision.ProofUnusable, decision.Decision);
        Assert.Equal(1, replacements);
        Assert.False(File.Exists(receipt));
        Assert.False(File.Exists(TestPathUtils.PathUnder(control, "latest-pass.revoked")));

        await AssertFreshRunAsync(workflow, options, "no retained pass was found.");
        Assert.Equal(2, producerRuns);
        var repairedPlanJson = ReadArchive(retained, "latest.zip", "plan/evidence-plan.json");
        var repairedManifestJson = ReadArchive(retained, "latest.zip", "proof/evidence-manifest.json");
        Assert.NotNull(repairedPlanJson);
        Assert.NotNull(repairedManifestJson);
        var repairedPlan = EvidenceCanonicalJson.Deserialize<EvidencePlan>(System.Text.Encoding.UTF8.GetBytes(repairedPlanJson));
        var repairedManifest = EvidenceCanonicalJson.Deserialize<EvidenceManifest>(System.Text.Encoding.UTF8.GetBytes(repairedManifestJson));
        Assert.Equal(EvidenceClaimKind.NoEvidenceRequired, repairedManifest.ClaimKind);
        Assert.True(EvidenceManifestBuilder.Verify(repairedPlan, repairedManifest));

        await AssertReusedRunAsync(workflow, options);
        Assert.Equal(2, producerRuns);
    }

    [Fact]
    public async Task ManagedCoverage_ArchiveReplacementDuringSecondIdentityProbeFallsBackToFreshProof()
    {
        if (OperatingSystem.IsWindows())
            return;

        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "src/feature.cs", "class Feature { }");
        var hook = TestPathUtils.PathUnder(_root, "identity-probe-hook", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(hook);
        var archive = TestPathUtils.PathUnder(fixture.Root, "TestResults", "repository-evidence", "local", "latest.zip");
        var wrapper = TestPathUtils.PathUnder(hook, "dotnet-probe");
        var counter = TestPathUtils.PathUnder(hook, "count");
        var armed = TestPathUtils.PathUnder(hook, "armed");
        var replacement = TestPathUtils.PathUnder(hook, "replacement");
        var host = DotnetHost.Resolve(null);
        await File.WriteAllTextAsync(counter, "0\n");
        var script = "#!/bin/sh\nset -eu\n"
            + "if [ \"$#\" -eq 1 ] && [ \"$1\" = '--info' ] && [ -f " + ShellLiteral(armed) + " ]; then\n"
            + "  count=$(cat " + ShellLiteral(counter) + ")\n"
            + "  count=$((count + 1))\n"
            + "  printf '%s\\n' \"$count\" > " + ShellLiteral(counter) + "\n"
            + "  if [ \"$count\" -eq 2 ]; then\n"
            + "    printf 'replacement without a ZIP central directory\\n' > " + ShellLiteral(replacement) + "\n"
            + "    mv " + ShellLiteral(replacement) + " " + ShellLiteral(archive) + "\n"
            + "  fi\n"
            + "fi\n"
            + "exec " + ShellLiteral(host) + " \"$@\"\n";
        await File.WriteAllTextAsync(wrapper, script);
        File.SetUnixFileMode(wrapper, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var options = ManagedOptions(fixture, scope: "coverage");
        options = options with { Dotnet = wrapper };
        var producerRuns = 0;
        var workflow = fixture.CreateWorkflow((runOptions, token, _) =>
        {
            producerRuns++;
            return BuildCompleteProofAsync(runOptions, token);
        });

        await AssertFreshRunAsync(workflow, options, "no retained pass was found.");
        Assert.Equal(1, producerRuns);
        Assert.True(File.Exists(archive));
        await File.WriteAllTextAsync(counter, "0\n");
        await File.WriteAllTextAsync(armed, "armed\n");

        await AssertFreshRunAsync(workflow, options, "the retained proof or its receipt is unusable.");

        Assert.Equal(2, producerRuns);
        Assert.Equal("4", (await File.ReadAllTextAsync(counter)).Trim());
        var retained = Path.GetDirectoryName(archive)!;
        var archivedPlanJson = ReadArchive(retained, "latest.zip", "plan/evidence-plan.json");
        var archivedManifestJson = ReadArchive(retained, "latest.zip", "proof/evidence-manifest.json");
        Assert.NotNull(archivedPlanJson);
        Assert.NotNull(archivedManifestJson);
        var plan = EvidenceCanonicalJson.Deserialize<EvidencePlan>(System.Text.Encoding.UTF8.GetBytes(archivedPlanJson));
        var manifest = EvidenceCanonicalJson.Deserialize<EvidenceManifest>(System.Text.Encoding.UTF8.GetBytes(archivedManifestJson));
        Assert.Equal(EvidenceClaimKind.TargetedComplete, manifest.ClaimKind);
        Assert.True(EvidenceManifestBuilder.Verify(plan, manifest));

        await AssertReusedRunAsync(workflow, options);
        Assert.Equal(2, producerRuns);
    }

    [Theory]
    [InlineData(".gstack/BuildInput.props")]
    [InlineData("vendor/node_modules/BuildInput.props")]
    [InlineData("TestResults/repository-evidence/local/manual/BuildInput.props")]
    public async Task ManagedCoverage_IgnoredImportedPropsInvalidatePassAndThenReuse(string importedProps)
    {
        var fixture = await CreateFixtureAsync();
        var ignoredDirectory = Path.GetDirectoryName(importedProps)!.Replace('\\', '/');
        if (!importedProps.StartsWith("TestResults/", StringComparison.Ordinal))
            await File.AppendAllTextAsync(TestPathUtils.PathUnder(fixture.Root, ".git", "info", "exclude"), $"/{ignoredDirectory}/\n");
        var projectPath = "src/Tracked.csproj";
        var importPath = Path.GetRelativePath(Path.GetDirectoryName(TestPathUtils.PathUnder(fixture.Root, projectPath))!,
            TestPathUtils.PathUnder(fixture.Root, importedProps)).Replace('\\', '/');
        await ChangeAsync(fixture, importedProps,
            "<Project><PropertyGroup><ImportedEvidenceValue>first</ImportedEvidenceValue></PropertyGroup></Project>");
        await ChangeAsync(fixture, projectPath, $"<Project Sdk=\"Microsoft.NET.Sdk\"><Import Project=\"{importPath}\" /></Project>");
        await GitAsync(fixture.Root, "add", projectPath);
        await GitAsync(fixture.Root, "commit", "-qm", "add tracked SDK project");
        fixture = fixture with { Head = (await GitAsync(fixture.Root, "rev-parse", "HEAD")).Trim() };
        Assert.Equal(projectPath, (await GitAsync(fixture.Root, "ls-files", "--error-unmatch", projectPath)).Trim());
        var ignoreRule = await GitAsync(fixture.Root, "check-ignore", "--verbose", importedProps);
        Assert.Contains(importedProps, ignoreRule, StringComparison.Ordinal);
        if (importedProps.StartsWith("TestResults/", StringComparison.Ordinal))
            Assert.Contains(".gitignore:1:TestResults/", ignoreRule, StringComparison.Ordinal);
        else
            Assert.Contains(ignoredDirectory, ignoreRule, StringComparison.Ordinal);
        await ChangeAsync(fixture, "src/feature.cs", "class Feature { }");

        var options = ManagedOptions(fixture, scope: "coverage");
        var observedValues = new List<string>();
        var workflow = fixture.CreateWorkflow(async (runOptions, token, _) =>
        {
            Assert.NotNull(runOptions.Dotnet);
            var evaluation = await new EvidenceCommandRunner().RunAsync(new EvidenceCommandRequest(
                runOptions.Dotnet, ["msbuild", TestPathUtils.PathUnder(fixture.Root, projectPath), "-nologo", "-getProperty:ImportedEvidenceValue"],
                fixture.Root, TimeSpan.FromSeconds(20))
            {
                MaximumOutputBytes = 16 * 1024,
            }, token);
            Assert.Equal(0, evaluation.ExitCode);
            Assert.False(evaluation.OutputTruncated);
            observedValues.Add(evaluation.StandardOutput.Trim());
            return await BuildCompleteProofAsync(runOptions, token);
        });

        await VerifyInitialReuseAsync(workflow, options);
        Assert.Equal(["first"], observedValues);

        await ChangeAsync(fixture, importedProps,
            "<Project><PropertyGroup><ImportedEvidenceValue>second</ImportedEvidenceValue></PropertyGroup></Project>");
        await AssertFreshRunAsync(workflow, options, "validation inputs changed.");
        Assert.Equal(["first", "second"], observedValues);

        await AssertReusedRunAsync(workflow, options);
        Assert.Equal(["first", "second"], observedValues);
    }

    [Fact]
    public async Task ManagedOutput_HashesAnIgnoredPackageOnceAndTracksAliasTargets()
    {
        if (OperatingSystem.IsWindows())
            return; // Creating symbolic links may require privileges on Windows.

        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "src/feature.cs", "class Feature { }");
        await File.AppendAllTextAsync(TestPathUtils.PathUnder(fixture.Root, ".git", "info", "exclude"), "\nnode_modules/\n");
        var modules = Directory.CreateDirectory(TestPathUtils.PathUnder(fixture.Root, "node_modules")).FullName;
        var first = CreatePackage("first");
        var second = CreatePackage("second");
        var alias = TestPathUtils.PathUnder(modules, "package");
        Directory.CreateSymbolicLink(alias, first);
        Directory.CreateSymbolicLink(TestPathUtils.PathUnder(modules, "another-alias"), first);

        var options = ManagedOptions(fixture, scope: "coverage");
        var workflow = fixture.CreateWorkflow(BuildCompleteFreshProofAsync);
        await VerifyInitialReuseAsync(workflow, options);

        Directory.Delete(alias);
        Directory.CreateSymbolicLink(alias, second);
        await AssertFreshRunAsync(workflow, options, "validation inputs changed.");
        await AssertReusedRunAsync(workflow, options);

        string CreatePackage(string name)
        {
            var directory = Directory.CreateDirectory(TestPathUtils.PathUnder(modules, ".pnpm", name)).FullName;
            using var file = File.Create(TestPathUtils.PathUnder(directory, "large-dependency"));
            file.SetLength(40 * 1024 * 1024);
            return directory;
        }
    }

    [Fact]
    public async Task ManagedOutput_IgnoresBuildOutputReachedThroughDependencyAlias()
    {
        if (OperatingSystem.IsWindows())
            return; // Creating symbolic links may require privileges on Windows.

        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "src/feature.cs", "class Feature { }");
        var project = Directory.CreateDirectory(TestPathUtils.PathUnder(fixture.Root, "src", "web")).FullName;
        var modules = Directory.CreateDirectory(TestPathUtils.PathUnder(fixture.Root, "node_modules")).FullName;
        await File.AppendAllTextAsync(TestPathUtils.PathUnder(fixture.Root, ".git", "info", "exclude"), "\nnode_modules/\n");
        Directory.CreateSymbolicLink(TestPathUtils.PathUnder(modules, "workspace-package"), project);
        var generatedFile = "src/web/obj/first/generated.nuspec";
        await ChangeAsync(fixture, generatedFile, "first generated file");
        await ChangeAsync(fixture, "src/web/obj/second/generated.nuspec", "updated generated package output");
        var outputAlias = TestPathUtils.PathUnder(modules, "generated-output");
        var alternateCase = TestPathUtils.PathUnder(project, "oBJ", "first");
        Directory.CreateSymbolicLink(outputAlias, Directory.Exists(alternateCase)
            ? alternateCase
            : TestPathUtils.PathUnder(project, "obj", "first"));

        var dependencyBin = Directory.CreateDirectory(TestPathUtils.PathUnder(modules, "registry-package", "bin")).FullName;
        var dependency = TestPathUtils.PathUnder(dependencyBin, "verify.js");
        await File.WriteAllTextAsync(dependency, "console.log('before');");
        var options = ManagedOptions(fixture, scope: "coverage");
        var workflow = fixture.CreateWorkflow(BuildCompleteFreshProofAsync);
        await VerifyInitialReuseAsync(workflow, options);

        await ChangeAsync(fixture, "src/web/bin/compiled.dll", "generated build output");
        await ChangeAsync(fixture, generatedFile, "updated generated package output");
        await AssertReusedRunAsync(workflow, options);

        Directory.Delete(outputAlias);
        Directory.CreateSymbolicLink(outputAlias, TestPathUtils.PathUnder(project, "obj", "second"));
        await AssertFreshRunAsync(workflow, options, "validation inputs changed.");
        await AssertReusedRunAsync(workflow, options);

        await File.WriteAllTextAsync(dependency, "console.log('after');");
        await AssertFreshRunAsync(workflow, options, "validation inputs changed.");
        await AssertReusedRunAsync(workflow, options);
    }

    [Fact]
    public async Task ManagedPackageOutput_IgnoresGeneratedProjectsReachedThroughWorkspaceLinks()
    {
        if (OperatingSystem.IsWindows())
            return; // Creating symbolic links may require privileges on Windows.

        var fixture = await CreateFixtureAsync();
        await GitAsync(fixture.Root, "config", "core.ignorecase", "false");
        await File.AppendAllTextAsync(TestPathUtils.PathUnder(fixture.Root, ".git", "info", "exclude"), "\nnode_modules/\n");
        await ChangeAsync(fixture, "src/feature.cs", "class Feature { }");
        const string visibleProject = "src/web/Cli/Input.csproj";
        await ChangeAsync(fixture, visibleProject, "<Project />");
        await ChangeAsync(fixture, "src/web/Bin/nested/Generated.csproj", "<Project />");

        var modules = Directory.CreateDirectory(TestPathUtils.PathUnder(fixture.Root, "node_modules")).FullName;
        Directory.CreateSymbolicLink(TestPathUtils.PathUnder(modules, "workspace"), "../src/web");
        var alternateCase = TestPathUtils.PathUnder(fixture.Root, "src", "wEb", "bIN", "nested");
        Directory.CreateSymbolicLink(TestPathUtils.PathUnder(modules, "generated"),
            Directory.Exists(alternateCase) ? alternateCase : "../src/web/Bin/nested");
        var ignored = await RepositoryGitChanges.ReadIgnoredBuildDirectoriesAsync(fixture.Root, CancellationToken.None);
        Assert.Contains("src/web/Bin", ignored);

        var options = ManagedOptions(fixture, scope: "packages");
        var workflow = fixture.CreateWorkflow(BuildCompleteFreshProofAsync);
        await VerifyInitialReuseAsync(workflow, options);
        var original = await LocalEvidenceInputFingerprint.CapturePackageProjectsAsync(fixture.Root, CancellationToken.None);
        Assert.True(original.IsCaptured);

        await ChangeAsync(fixture, "node_modules/generated/Generated.csproj", "<Project><ItemGroup /></Project>");
        var afterBuild = await LocalEvidenceInputFingerprint.CapturePackageProjectsAsync(fixture.Root, CancellationToken.None);
        Assert.Equal(original.Digest, afterBuild.Digest);
        await AssertReusedRunAsync(workflow, options);

        await ChangeAsync(fixture, visibleProject, "<Project><ItemGroup /></Project>");
        var afterEdit = await LocalEvidenceInputFingerprint.CapturePackageProjectsAsync(fixture.Root, CancellationToken.None);
        Assert.True(afterEdit.IsCaptured);
        Assert.NotEqual(original.Digest, afterEdit.Digest);
        await AssertFreshRunAsync(workflow, options, "validation inputs changed.");
        await AssertReusedRunAsync(workflow, options);
    }

    [Fact]
    public async Task ManagedPackageOutput_ReusesVerifiedPassWhenGitComposesGeneratedDirectoryName()
    {
        if (!OperatingSystem.IsMacOS())
            return; // Git's precomposition support is specific to macOS.

        const string decomposed = "cafe\u0301";
        const string composed = "caf\u00e9";
        var fixture = await CreateFixtureAsync();
        await GitAsync(fixture.Root, "config", "core.precomposeunicode", "true");
        await ChangeAsync(fixture, "src/feature.cs", "class Feature { }");
        var generatedProject = $"src/{decomposed}/Bin/Generated.csproj";
        await ChangeAsync(fixture, generatedProject, "<Project />");
        if (!Directory.Exists(TestPathUtils.PathUnder(fixture.Root, "src", composed, "Bin")))
            return; // This volume stores the two spellings as distinct paths.

        await File.AppendAllTextAsync(TestPathUtils.PathUnder(fixture.Root, ".git", "info", "exclude"), "\nnode_modules/\n");
        var modules = Directory.CreateDirectory(TestPathUtils.PathUnder(fixture.Root, "node_modules")).FullName;
        Directory.CreateSymbolicLink(TestPathUtils.PathUnder(modules, "generated"),
            TestPathUtils.PathUnder(fixture.Root, "src", decomposed, "Bin"));
        var ignored = await RepositoryGitChanges.ReadIgnoredBuildDirectoriesAsync(fixture.Root, CancellationToken.None);
        Assert.Contains($"src/{composed}/Bin", ignored);
        Assert.DoesNotContain($"src/{decomposed}/Bin", ignored);

        var options = ManagedOptions(fixture, scope: "packages");
        var workflow = fixture.CreateWorkflow(BuildCompleteFreshProofAsync);
        await VerifyInitialReuseAsync(workflow, options);
        var original = await LocalEvidenceInputFingerprint.CapturePackageProjectsAsync(fixture.Root, CancellationToken.None);
        Assert.True(original.IsCaptured);

        await ChangeAsync(fixture, generatedProject, "<Project><ItemGroup /></Project>");
        var afterBuild = await LocalEvidenceInputFingerprint.CapturePackageProjectsAsync(fixture.Root, CancellationToken.None);
        Assert.True(afterBuild.IsCaptured);
        Assert.Equal(original.Digest, afterBuild.Digest);
        await AssertReusedRunAsync(workflow, options);
    }

    [Theory]
    [InlineData(false, "Bin", "Obj")]
    [InlineData(true, "BIN", "oBJ")]
    public async Task ManagedPackageOutput_GitIgnoredBinAndObjPreserveReuse(bool ignoreCase, string bin, string obj)
    {
        var fixture = await CreateFixtureAsync();
        await GitAsync(fixture.Root, "config", "core.ignorecase", ignoreCase ? "true" : "false");
        await ChangeAsync(fixture, "src/feature.cs", "class Feature { }");
        var options = ManagedOptions(fixture, scope: "packages");
        var workflow = fixture.CreateWorkflow(BuildCompleteFreshProofAsync);
        await VerifyInitialReuseAsync(workflow, options);

        var binProject = $"src/{bin}/Cli/Generated.csproj";
        var objProject = $"src/{obj}/Cli/Generated.csproj.template";
        await ChangeAsync(fixture, binProject, "<Project />");
        await ChangeAsync(fixture, objProject, "<Project />");
        var ignored = await GitAsync(fixture.Root, "check-ignore", binProject, objProject);
        Assert.Contains(binProject, ignored, StringComparison.Ordinal);
        Assert.Contains(objProject, ignored, StringComparison.Ordinal);

        await AssertReusedRunAsync(workflow, options);
    }

    [Theory]
    [InlineData(false, false, "BIN")]
    [InlineData(true, false, "BIN")]
    [InlineData(true, true, "BIN")]
    [InlineData(false, true, "Bin")]
    public async Task ManagedPackageOutput_RetainsGitVisibleUppercaseProjectInputs(bool ignoreCase, bool tracked, string directory)
    {
        var fixture = await CreateFixtureAsync();
        await GitAsync(fixture.Root, "config", "core.ignorecase", ignoreCase ? "true" : "false");
        await ChangeAsync(fixture, "src/feature.cs", "class Feature { }");
        var project = $"src/{directory}/Cli/Input.csproj";
        await ChangeAsync(fixture, project, "<Project />");
        if (tracked)
            await GitAsync(fixture.Root, "add", "-f", project);
        else if (ignoreCase)
            await File.AppendAllTextAsync(TestPathUtils.PathUnder(fixture.Root, ".gitignore"), $"!src/{directory}/\n");

        var visible = await GitAsync(fixture.Root, "ls-files", "--cached", "--others", "--exclude-standard", "--", project);
        Assert.Contains(project, visible, StringComparison.Ordinal);
        var original = await LocalEvidenceInputFingerprint.CapturePackageProjectsAsync(fixture.Root, CancellationToken.None);
        Assert.True(original.IsCaptured);

        var options = ManagedOptions(fixture, scope: "packages");
        var workflow = fixture.CreateWorkflow(BuildCompleteFreshProofAsync);
        await VerifyInitialReuseAsync(workflow, options);

        await ChangeAsync(fixture, project, "<Project><ItemGroup /></Project>");
        var changed = await LocalEvidenceInputFingerprint.CapturePackageProjectsAsync(fixture.Root, CancellationToken.None);
        Assert.True(changed.IsCaptured);
        Assert.NotEqual(original.Digest, changed.Digest);
        await AssertFreshRunAsync(workflow, options, "validation inputs changed.");
        await AssertReusedRunAsync(workflow, options);
    }

    [Fact]
    public async Task ManagedOutput_UnsupportedIgnoredDirectoryRunsFreshAndReportsRepositoryRelativePath()
    {
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "src/feature.cs", "class Feature { }");
        var options = ManagedOptions(fixture, scope: "coverage");
        var producerRuns = 0;
        var workflow = fixture.CreateWorkflow((runOptions, token, _) =>
        {
            producerRuns++;
            return BuildCompleteProofAsync(runOptions, token);
        });
        await VerifyInitialReuseAsync(workflow, options);
        Assert.Equal(1, producerRuns);

        await File.AppendAllTextAsync(TestPathUtils.PathUnder(fixture.Root, ".git", "info", "exclude"), "/local-scratch/\n");
        await ChangeAsync(fixture, "local-scratch/temporary-input.txt", "unsupported ignored input");

        var result = await CaptureConsoleOutputAsync(() => workflow.RunAsync(options, CancellationToken.None));

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Local evidence reuse skipped: validation inputs could not be fingerprinted. Ignored directory 'local-scratch' is outside the supported input inventory.",
            result.Output, StringComparison.Ordinal);
        Assert.Contains("Local evidence gate passed:", result.Output, StringComparison.Ordinal);
        Assert.Equal(2, producerRuns);
    }

    [Fact]
    public async Task ManagedOutput_IgnoredUnixFifoFallsBackFreshWithoutBlockingAndRegularInputsReuse()
    {
        if (OperatingSystem.IsWindows())
            return;

        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "src/feature.cs", "class Feature { }");
        await File.AppendAllTextAsync(TestPathUtils.PathUnder(fixture.Root, ".git", "info", "exclude"), "/.gstack/\n");
        await ChangeAsync(fixture, ".gstack/notes.txt", "Regular ignored input.");
        var options = ManagedOptions(fixture, scope: "coverage");
        var producerRuns = 0;
        var workflow = fixture.CreateWorkflow((runOptions, token, _) =>
        {
            producerRuns++;
            return BuildCompleteProofAsync(runOptions, token);
        });

        await VerifyInitialReuseAsync(workflow, options);
        Assert.Equal(1, producerRuns);

        var fifoPath = TestPathUtils.PathUnder(fixture.Root, ".gstack", "local-output-pipe");
        var createFifo = await new EvidenceCommandRunner().RunAsync(
            new EvidenceCommandRequest("mkfifo", [fifoPath], fixture.Root, TimeSpan.FromSeconds(5)), CancellationToken.None);
        Assert.Equal(0, createFifo.ExitCode);

        var (result, completedPromptly) = await CompleteFifoSensitiveRunAsync(
            CaptureConsoleOutputAsync(() => workflow.RunAsync(options, CancellationToken.None)), fifoPath);
        Assert.True(completedPromptly, "Fingerprinting an ignored FIFO must complete without waiting for a writer.");
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("validation inputs could not be fingerprinted", result.Output, StringComparison.Ordinal);
        Assert.Contains("Could not read worktree input", result.Output, StringComparison.Ordinal);
        Assert.Contains(".gstack/local-output-pipe", result.Output, StringComparison.Ordinal);
        Assert.Contains("Local evidence gate passed:", result.Output, StringComparison.Ordinal);
        Assert.Equal(2, producerRuns);

        File.Delete(fifoPath);
        await AssertFreshRunAsync(workflow, options, "no retained pass was found.");
        Assert.Equal(3, producerRuns);
        await AssertReusedRunAsync(workflow, options);
        Assert.Equal(3, producerRuns);
    }

    [Theory]
    [InlineData("receipt")]
    [InlineData("archive")]
    public async Task ManagedOutput_UnixFifoInRetainedProofFallsBackFreshWithoutBlockingAndThenReuses(string fifoTarget)
    {
        if (OperatingSystem.IsWindows())
            return;

        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "src/feature.cs", "class Feature { }");
        var options = ManagedOptions(fixture, scope: "coverage");
        var producerRuns = 0;
        var workflow = fixture.CreateWorkflow((runOptions, token, _) =>
        {
            producerRuns++;
            return BuildCompleteProofAsync(runOptions, token);
        });
        await VerifyInitialReuseAsync(workflow, options);
        Assert.Equal(1, producerRuns);

        var receipt = TestPathUtils.PathUnder(fixture.Root, ".git", "appsurface-local-evidence", "latest-pass.json");
        var archive = TestPathUtils.PathUnder(fixture.Root, "TestResults", "repository-evidence", "local", "latest.zip");
        var target = fifoTarget == "receipt" ? receipt : archive;
        var backup = TestPathUtils.PathUnder(fixture.Root, ".git", "local-evidence-test-backup", fifoTarget);
        Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
        File.Move(target, backup);

        var createFifo = await new EvidenceCommandRunner().RunAsync(
            new EvidenceCommandRequest("mkfifo", [target], fixture.Root, TimeSpan.FromSeconds(5)), CancellationToken.None);
        Assert.Equal(0, createFifo.ExitCode);

        var (result, completedPromptly) = await CompleteFifoSensitiveRunAsync(
            CaptureConsoleOutputAsync(() => workflow.RunAsync(options, CancellationToken.None)), target);

        Assert.True(completedPromptly, $"Reading the retained {fifoTarget} FIFO must complete without waiting for a writer.");
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Local evidence reuse skipped: the retained proof or its receipt is unusable.", result.Output, StringComparison.Ordinal);
        Assert.Contains("Local evidence gate passed:", result.Output, StringComparison.Ordinal);
        Assert.Equal(2, producerRuns);
        Assert.True(new FileInfo(receipt).Length > 0);
        Assert.NotNull(ReadArchive(Path.GetDirectoryName(archive)!, "latest.zip", "proof/evidence-manifest.json"));

        await AssertReusedRunAsync(workflow, options);
        Assert.Equal(2, producerRuns);
    }

    [Theory]
    [InlineData("Directory.Build.props")]
    [InlineData("NuGet.Config")]
    public async Task ManagedOutput_InheritedUnixFifoConfigFallsBackFreshWithoutBlocking(string configuration)
    {
        if (OperatingSystem.IsWindows())
            return;

        var parent = TestPathUtils.PathUnder(_root, "inherited-config-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(parent);
        var fixture = await CreateFixtureAsync(parent);
        await ChangeAsync(fixture, "src/feature.cs", "class Feature { }");

        var configPath = TestPathUtils.PathUnder(parent, configuration);
        var createFifo = await new EvidenceCommandRunner().RunAsync(
            new EvidenceCommandRequest("mkfifo", [configPath], parent, TimeSpan.FromSeconds(5)), CancellationToken.None);
        Assert.Equal(0, createFifo.ExitCode);

        var options = ManagedOptions(fixture, scope: "coverage");
        var producerRuns = 0;
        var workflow = fixture.CreateWorkflow((runOptions, token, _) =>
        {
            producerRuns++;
            return BuildCompleteProofAsync(runOptions, token);
        });
        var (result, completedPromptly) = await CompleteFifoSensitiveRunAsync(
            CaptureConsoleOutputAsync(() => workflow.RunAsync(options, CancellationToken.None)), configPath);

        Assert.True(completedPromptly, "Fingerprinting an inherited FIFO config must complete without waiting for a writer.");
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Local evidence reuse skipped: validation inputs could not be fingerprinted.", result.Output, StringComparison.Ordinal);
        Assert.Contains("Local evidence gate passed:", result.Output, StringComparison.Ordinal);
        Assert.Equal(1, producerRuns);
    }

    [Fact]
    public async Task ManagedOutput_IgnoredExecutableModeChangeInvalidatesPassAndThenReuses()
    {
        if (OperatingSystem.IsWindows())
            return;

        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "src/feature.cs", "class Feature { }");
        await File.AppendAllTextAsync(TestPathUtils.PathUnder(fixture.Root, ".git", "info", "exclude"), "/.gstack/\n");
        var executablePath = TestPathUtils.PathUnder(fixture.Root, ".gstack", "local-tool");
        Directory.CreateDirectory(Path.GetDirectoryName(executablePath)!);
        await File.WriteAllTextAsync(executablePath, "#!/bin/sh\nexit 0\n");
        File.SetUnixFileMode(executablePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        var options = ManagedOptions(fixture, scope: "coverage");
        var producerRuns = 0;
        var workflow = fixture.CreateWorkflow((runOptions, token, _) =>
        {
            producerRuns++;
            return BuildCompleteProofAsync(runOptions, token);
        });

        await VerifyInitialReuseAsync(workflow, options);
        Assert.Equal(1, producerRuns);

        var originalBytes = await File.ReadAllBytesAsync(executablePath);
        File.SetUnixFileMode(executablePath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(executablePath));

        await AssertFreshRunAsync(workflow, options, "validation inputs changed.");
        Assert.Equal(2, producerRuns);
        await AssertReusedRunAsync(workflow, options);
        Assert.Equal(2, producerRuns);
    }

    [Fact]
    public async Task ManagedPackageOutput_IgnoredFileOverReuseBudgetStillAllowsFreshPackageProof()
    {
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "src/feature.cs", "class Feature { }");
        await File.AppendAllTextAsync(TestPathUtils.PathUnder(fixture.Root, ".git", "info", "exclude"), "/.gstack/\n");
        await ChangeAsync(fixture, ".gstack/large.txt", string.Empty);
        using (var file = File.OpenWrite(TestPathUtils.PathUnder(fixture.Root, ".gstack", "large.txt")))
            file.SetLength(129L * 1024 * 1024);

        var options = ManagedOptions(fixture, scope: "packages");
        var workflow = new LocalEvidenceWorkflow(workflow: BuildCompleteFreshProofAsync);

        await AssertFreshRunAsync(workflow, options,
            "validation inputs could not be fingerprinted. The input inventory limit was reached at '.gstack/large.txt'.");

        var retained = TestPathUtils.PathUnder(fixture.Root, "TestResults", "repository-evidence", "local");
        var evidence = ReadArchive(retained, "latest.zip", "proof/evidence-manifest.json");
        Assert.NotNull(evidence);
        Assert.Equal(EvidenceClaimKind.TargetedComplete,
            EvidenceCanonicalJson.Deserialize<EvidenceManifest>(System.Text.Encoding.UTF8.GetBytes(evidence)).ClaimKind);
        Assert.False(File.Exists(TestPathUtils.PathUnder(fixture.Root, ".git", "appsurface-local-evidence", "latest-pass.json")));
    }

    [Theory]
    [InlineData("source")]
    [InlineData("comparison")]
    [InlineData("policy")]
    [InlineData("scope")]
    [InlineData("environment")]
    [InlineData("ignored-input")]
    [InlineData("archive")]
    [InlineData("receipt")]
    public async Task ManagedOutput_RunsValidationWhenThePriorPassCannotBeUsed(string reason)
    {
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "src/feature.cs", "class Feature { }");
        var options = ManagedOptions(fixture, scope: "coverage");
        await GitAsync(fixture.Root, "branch", "comparison");
        options = options with { Base = "comparison" };
        var runs = 0;
        var workflow = fixture.CreateWorkflow((runOptions, token, _) =>
        {
            runs++;
            return BuildCompleteProofAsync(runOptions, token);
        });
        await VerifyInitialReuseAsync(workflow, options);
        Assert.Equal(1, runs);

        const string environmentName = "APPSURFACE_TEST_LOCAL_EVIDENCE_INPUT";
        var previous = Environment.GetEnvironmentVariable(environmentName);
        try
        {
            switch (reason)
            {
                case "source":
                    await ChangeAsync(fixture, "src/feature.cs", "class Feature { int Updated; }");
                    break;
                case "comparison":
                    await GitAsync(fixture.Root, "checkout", "--quiet", "comparison");
                    await GitAsync(fixture.Root, "commit", "--allow-empty", "--quiet", "-m", "comparison advanced");
                    await GitAsync(fixture.Root, "checkout", "--quiet", "--detach", fixture.Head);
                    break;
                case "policy":
                    await File.AppendAllTextAsync(options.Policy!, "\n");
                    break;
                case "scope":
                    options = options with { Scope = "all" };
                    break;
                case "environment":
                    Environment.SetEnvironmentVariable(environmentName, previous + "-changed");
                    break;
                case "ignored-input":
                    await File.AppendAllTextAsync(TestPathUtils.PathUnder(fixture.Root, ".git", "info", "exclude"), "\nlocal.props\n");
                    await ChangeAsync(fixture, "local.props", "<Project />");
                    break;
                case "archive":
                    var archive = TestPathUtils.PathUnder(fixture.Root, "TestResults", "repository-evidence", "local", "latest.zip");
                    await File.AppendAllTextAsync(archive, "unexpected archive bytes");
                    break;
                case "receipt":
                    File.Delete(TestPathUtils.PathUnder(fixture.Root, ".git", "appsurface-local-evidence", "latest-pass.json"));
                    break;
            }

            var skipReason = reason switch
            {
                "archive" => "the retained proof or its receipt is unusable.",
                "receipt" => "no retained pass was found.",
                _ => "validation inputs changed.",
            };
            await AssertFreshRunAsync(workflow, options, skipReason);
            Assert.Equal(2, runs);
        }
        finally
        {
            Environment.SetEnvironmentVariable(environmentName, previous);
        }
    }

    [Fact]
    public async Task ManagedOutput_ReusesPassAcrossCodexToolCalls()
    {
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "docs/guide.md", "local docs change");
        var options = ManagedOptions(fixture);
        var workflow = new LocalEvidenceWorkflow();
        const string environmentName = "CODEX_TOOL_CALL_ID";
        var previous = Environment.GetEnvironmentVariable(environmentName);

        try
        {
            Environment.SetEnvironmentVariable(environmentName, "first-tool-call");
            await AssertFreshRunAsync(workflow, options, "no retained pass was found.");

            Environment.SetEnvironmentVariable(environmentName, "second-tool-call");
            await AssertReusedRunAsync(workflow, options);
        }
        finally
        {
            Environment.SetEnvironmentVariable(environmentName, previous);
        }
    }

    [Fact]
    public async Task ManagedOutput_ForcedExecutionSkipsReuseForMatchingInputs()
    {
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "src/feature.cs", "class Feature { }");
        var options = ManagedOptions(fixture, scope: "coverage");
        var workflow = fixture.CreateWorkflow(BuildCompleteFreshProofAsync);
        await VerifyInitialReuseAsync(workflow, options);

        options = options with { Fresh = true };
        await AssertFreshRunAsync(workflow, options, "--fresh true was requested.");
    }

    [Fact]
    public async Task LocalCommand_BindsFreshOverrideAndReusesWhenFalse()
    {
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "docs/guide.md", "local docs change");

        await RunAsync("false");
        Assert.Contains("reused the verified pass", await RunAsync("false"), StringComparison.Ordinal);
        Assert.Contains("--fresh true was requested.", await RunAsync("true"), StringComparison.Ordinal);

        async Task<string> RunAsync(string fresh)
        {
            using var console = new FakeInMemoryConsole();
            Assert.Equal(0, await Program.RunAsync(
                ["local", "--repository", fixture.Root, "--base", fixture.Head, "--fresh", fresh], console: console));
            return console.ReadOutputString();
        }
    }

    [Fact]
    public async Task ExplicitOutput_ExecutesFreshWhenTheManagedPassMatches()
    {
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "src/feature.cs", "class Feature { }");
        var explicitOptions = Options(fixture, scope: "coverage");
        var managedOptions = ManagedOptions(fixture, scope: "coverage");
        var workflow = fixture.CreateWorkflow(BuildCompleteFreshProofAsync);
        await VerifyInitialReuseAsync(workflow, managedOptions);

        await AssertFreshRunAsync(workflow, explicitOptions);
        Assert.Equal(EvidenceClaimKind.TargetedComplete, ReadManifest(explicitOptions.Output!).ClaimKind);
    }

    [Theory]
    [InlineData(".gstack", "unpacked/Cli/Archived.csproj")]
    [InlineData("vendor/node_modules", "ignored/Cli/Archived.csproj.template")]
    [InlineData("TestResults", "extracted/UnpackedLibrary.csproj")]
    [InlineData("TestResults", "repository-evidence/local/unpacked/Cli/Archived.csproj")]
    public async Task ManagedOutput_IgnoredPackageProjectInvalidatesAndThenReusesPackagePass(string directory, string file)
    {
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "src/feature.cs", "class Feature { }");
        await ChangeAsync(fixture, "vendor/README.md", "Parent of the ignored dependency directory.");
        var exclude = TestPathUtils.PathUnder(fixture.Root, ".git", "info", "exclude");
        await File.AppendAllTextAsync(exclude, $"/{directory}/\n");
        await ChangeAsync(fixture, $"{directory}/notes.txt", "Non-project content.");

        var options = ManagedOptions(fixture, scope: "packages");
        var producerRuns = 0;
        var workflow = fixture.CreateWorkflow(async (runOptions, token, _) =>
        {
            producerRuns++;
            var plan = EvidenceCanonicalJson.Deserialize<EvidencePlan>(await File.ReadAllBytesAsync(runOptions.Plan!, token));
            Assert.Equal("package-checks", Assert.Single(plan.Profile.Producers).Id);
            return await BuildCompleteProofAsync(runOptions, token);
        });
        await VerifyInitialReuseAsync(workflow, options);
        Assert.Equal(1, producerRuns);

        var retained = TestPathUtils.PathUnder(fixture.Root, "TestResults", "repository-evidence", "local");
        var previousSourceState = ReadArchive(retained, "latest.zip", "source-state.json");
        var projectPath = $"{directory}/{file}";
        await ChangeAsync(fixture, projectPath, """<Project Sdk="Microsoft.NET.Sdk" />""");
        var ignored = (await GitAsync(fixture.Root, "ls-files", "--others", "--ignored", "--exclude-standard", "--directory"))
            .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains(directory + "/", ignored);
        Assert.DoesNotContain(projectPath, ignored);

        await AssertFreshRunAsync(workflow, options, "validation inputs changed.");
        Assert.Equal(2, producerRuns);
        Assert.Equal(previousSourceState, ReadArchive(retained, "latest.zip", "source-state.json"));

        await AssertReusedRunAsync(workflow, options);
        Assert.Equal(2, producerRuns);

        await ChangeAsync(fixture, projectPath, """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><Version>2</Version></PropertyGroup></Project>""");
        await AssertFreshRunAsync(workflow, options, "validation inputs changed.");
        Assert.Equal(3, producerRuns);
    }

    [Fact]
    public async Task ManagedOutput_RetargetedPackageProjectAliasInvalidatesPackagePass()
    {
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "src/feature.cs", "class Feature { }");
        var exclude = TestPathUtils.PathUnder(fixture.Root, ".git", "info", "exclude");
        await File.AppendAllTextAsync(exclude, "/.gstack/\n");
        await ChangeAsync(fixture, ".gstack/first-projects/Archived.csproj", "<Project />");
        await ChangeAsync(fixture, ".gstack/second-projects/Archived.csproj", "<Project />");
        const string unpackedProject = "TestResults/repository-evidence/local/unpacked/Cli/Unpacked.csproj.template";
        await ChangeAsync(fixture, unpackedProject, "<Project />");
        var alias = TestPathUtils.PathUnder(fixture.Root, ".gstack", "Cli");
        var first = Directory.CreateDirectory(TestPathUtils.PathUnder(fixture.Root, ".gstack", "first")).FullName;
        var second = Directory.CreateDirectory(TestPathUtils.PathUnder(fixture.Root, ".gstack", "second")).FullName;
        try
        {
            Directory.CreateSymbolicLink(alias, "first");
            Directory.CreateSymbolicLink(TestPathUtils.PathUnder(first, "nested"), "../first-projects");
            Directory.CreateSymbolicLink(TestPathUtils.PathUnder(second, "nested"), "../second-projects");
        }
        catch (Exception exception) when (OperatingSystem.IsWindows()
            && exception is (IOException or UnauthorizedAccessException))
        {
            return;
        }

        var options = ManagedOptions(fixture, scope: "packages");
        var workflow = fixture.CreateWorkflow(BuildCompleteFreshProofAsync);
        await VerifyInitialReuseAsync(workflow, options);

        var initialInventory = await LocalEvidenceInputFingerprint.CapturePackageProjectsAsync(fixture.Root, CancellationToken.None);
        Assert.True(initialInventory.IsCaptured);

        const string scratchProject = "TestResults/repository-evidence/local/.scratch/Cli/Generated.csproj";
        await ChangeAsync(fixture, scratchProject, "<Project />");
        var ignoredBuildDirectories = await RepositoryGitChanges.ReadIgnoredBuildDirectoriesAsync(fixture.Root, CancellationToken.None);
        var discovered = RepositoryPackageProjectPaths.EnumerateProofProjects(fixture.Root, ignoredBuildDirectories)
            .Select(project => Path.GetRelativePath(fixture.Root, project.LogicalPath).Replace(Path.DirectorySeparatorChar, '/'))
            .ToArray();
        Assert.Contains(".gstack/Cli/nested/Archived.csproj", discovered);
        Assert.Contains(unpackedProject, discovered);
        Assert.DoesNotContain(scratchProject, discovered);
        var withScratch = await LocalEvidenceInputFingerprint.CapturePackageProjectsAsync(fixture.Root, CancellationToken.None);
        Assert.Equal(initialInventory.Digest, withScratch.Digest);
        await AssertReusedRunAsync(workflow, options);

        await ChangeAsync(fixture, unpackedProject, "<Project><ItemGroup /></Project>");
        var changedUnpacked = await LocalEvidenceInputFingerprint.CapturePackageProjectsAsync(fixture.Root, CancellationToken.None);
        Assert.True(changedUnpacked.IsCaptured);
        Assert.NotEqual(initialInventory.Digest, changedUnpacked.Digest);
        await AssertFreshRunAsync(workflow, options, "validation inputs changed.");

        Directory.Delete(alias);
        Directory.CreateSymbolicLink(alias, "second");
        var retargeted = await LocalEvidenceInputFingerprint.CapturePackageProjectsAsync(fixture.Root, CancellationToken.None);
        Assert.True(retargeted.IsCaptured);
        Assert.NotEqual(changedUnpacked.Digest, retargeted.Digest);
        await AssertFreshRunAsync(workflow, options, "validation inputs changed.");
        await AssertReusedRunAsync(workflow, options);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LocalPackageOutput_ProjectDriftRetainsObservationAndRequiresFreshRun(bool managed)
    {
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "src/feature.cs", "class Feature { }");
        var exclude = TestPathUtils.PathUnder(fixture.Root, ".git", "info", "exclude");
        await File.AppendAllTextAsync(exclude, "/.gstack/\n");
        const string project = ".gstack/unpacked/Cli/Archived.csproj";
        await ChangeAsync(fixture, project, "<Project />");
        var options = managed
            ? ManagedOptions(fixture, scope: "packages")
            : Options(fixture, scope: "packages");
        var explicitOutput = options.Output;

        var changeAfterCollection = false;
        var workflow = fixture.CreateWorkflow(async (runOptions, token, _) =>
        {
            var manifest = await BuildCompleteProofAsync(runOptions, token);
            if (changeAfterCollection)
                await ChangeAsync(fixture, project, "<Project><ItemGroup /></Project>");
            return manifest;
        });

        var retained = TestPathUtils.PathUnder(fixture.Root, "TestResults", "repository-evidence", "local");
        var archive = TestPathUtils.PathUnder(retained, "latest.zip");
        byte[]? previous = null;
        if (managed)
        {
            await VerifyInitialReuseAsync(workflow, options);
            previous = await File.ReadAllBytesAsync(archive);
            options = options with { Fresh = true };
        }

        changeAfterCollection = true;
        var failure = await Assert.ThrowsAsync<PackageProjectSnapshot.VerificationException>(() => workflow.RunAsync(options, CancellationToken.None));
        Assert.Contains("local package project inputs changed or could not be verified during evidence", failure.Message, StringComparison.Ordinal);

        if (managed)
        {
            Assert.Equal(previous, await File.ReadAllBytesAsync(archive));
            var provisional = ReadArchive(retained, "latest-failure.zip", "proof/evidence-manifest.json");
            Assert.NotNull(provisional);
            Assert.Equal(EvidenceClaimKind.ObservationOnly,
                EvidenceCanonicalJson.Deserialize<EvidenceManifest>(System.Text.Encoding.UTF8.GetBytes(provisional)).ClaimKind);
            Assert.False(File.Exists(TestPathUtils.PathUnder(fixture.Root, ".git", "appsurface-local-evidence", "latest-pass.json")));

            changeAfterCollection = false;
            options = options with { Fresh = false };
            await AssertFreshRunAsync(workflow, options, "no retained pass was found.");
            await AssertReusedRunAsync(workflow, options);
        }
        else
        {
            Assert.Equal(EvidenceClaimKind.ObservationOnly, ReadManifest(explicitOutput!).ClaimKind);
        }
    }

    [Fact]
    public async Task ManagedPackageOutput_UnavailableInitialSnapshotRunsProducerAndPreservesPriorArchive()
    {
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "src/feature.cs", "class Feature { }");
        const string secondProject = ".gstack/Another.csproj";
        await ChangeAsync(fixture, secondProject, "<Project />");
        var options = ManagedOptions(fixture, scope: "packages");
        var producerRuns = 0;
        var mutateAfterProducer = false;
        var workflow = fixture.CreateWorkflow(async (runOptions, token, _) =>
        {
            producerRuns++;
            var manifest = await BuildCompleteProofAsync(runOptions, token);
            if (mutateAfterProducer)
                await ChangeAsync(fixture, secondProject, "<Project><PropertyGroup><Version>2</Version></PropertyGroup></Project>");
            return manifest;
        });

        await AssertFreshRunAsync(workflow, options, "no retained pass was found.");
        Assert.Equal(1, producerRuns);
        var retained = TestPathUtils.PathUnder(fixture.Root, "TestResults", "repository-evidence", "local");
        var archive = TestPathUtils.PathUnder(retained, "latest.zip");
        var priorArchive = await File.ReadAllBytesAsync(archive);
        Assert.True(File.Exists(TestPathUtils.PathUnder(fixture.Root, ".git", "appsurface-local-evidence", "latest-pass.json")));

        if (!await CreateExternalPackageDirectoryLinkAsync(fixture))
            return;

        mutateAfterProducer = true;
        var failure = await Assert.ThrowsAsync<PackageProjectSnapshot.VerificationException>(() =>
            workflow.RunAsync(options, CancellationToken.None));

        Assert.Contains("local package project inputs could not be captured before evidence", failure.Message, StringComparison.Ordinal);
        Assert.Contains("Could not resolve worktree link '.gstack/unpacked' within the checkout.", failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(_root, failure.Message, StringComparison.Ordinal);
        Assert.Equal(2, producerRuns);
        Assert.Equal(priorArchive, await File.ReadAllBytesAsync(archive));
        Assert.False(File.Exists(TestPathUtils.PathUnder(fixture.Root, ".git", "appsurface-local-evidence", "latest-pass.json")));
        var provisional = ReadArchive(retained, "latest-failure.zip", "proof/evidence-manifest.json");
        Assert.NotNull(provisional);
        Assert.Equal(EvidenceClaimKind.ObservationOnly,
            EvidenceCanonicalJson.Deserialize<EvidenceManifest>(System.Text.Encoding.UTF8.GetBytes(provisional)).ClaimKind);
        Assert.Contains("Could not resolve worktree link '.gstack/unpacked' within the checkout.",
            ReadArchive(retained, "latest-failure.zip", "run-status.txt"), StringComparison.Ordinal);
        var summary = ReadArchive(retained, "latest-failure.zip", "proof/evidence-summary.md");
        Assert.Contains("\n    " + failure.Diagnostic + "\n\nClaim downgraded to ObservationOnly", summary, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, "Could not resolve worktree link '.gstack/unpacked' within the checkout.")]
    [InlineData(true, "The input inventory limit was reached at '.gstack/[draft](old).csproj'.")]
    public async Task ExplicitPackageOutput_UnavailableInitialSnapshotRunsProducerAndPersistsObservationOnly(
        bool exceedsBudget, string diagnostic)
    {
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "src/feature.cs", "class Feature { }");
        const string secondProject = ".gstack/Another.csproj";
        await ChangeAsync(fixture, secondProject, "<Project />");
        var options = Options(fixture, scope: "packages");
        var output = options.Output!;
        var producerRuns = 0;
        var workflow = fixture.CreateWorkflow(async (runOptions, token, _) =>
        {
            producerRuns++;
            var manifest = await BuildCompleteProofAsync(runOptions, token);
            await ChangeAsync(fixture, secondProject, "<Project><PropertyGroup><Version>2</Version></PropertyGroup></Project>");
            return manifest;
        });

        if (exceedsBudget)
        {
            await File.AppendAllTextAsync(TestPathUtils.PathUnder(fixture.Root, ".git", "info", "exclude"), "/.gstack/\n");
            using var oversizedProject = File.Create(TestPathUtils.PathUnder(fixture.Root, ".gstack", "[draft](old).csproj"));
            oversizedProject.SetLength(128L * 1024 * 1024 + 1);
        }
        else if (!await CreateExternalPackageDirectoryLinkAsync(fixture))
        {
            return;
        }

        var failure = await Assert.ThrowsAsync<PackageProjectSnapshot.VerificationException>(() =>
            workflow.RunAsync(options, CancellationToken.None));

        Assert.Contains("local package project inputs could not be captured before evidence", failure.Message, StringComparison.Ordinal);
        Assert.Contains(diagnostic, failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(_root, failure.Message, StringComparison.Ordinal);
        Assert.Equal(1, producerRuns);
        Assert.Equal(EvidenceClaimKind.ObservationOnly, ReadManifest(output).ClaimKind);
        var summary = await File.ReadAllTextAsync(TestPathUtils.PathUnder(output, "proof", "evidence-summary.md"));
        Assert.Contains(diagnostic, summary, StringComparison.Ordinal);
        Assert.Contains("\n    " + failure.Diagnostic + "\n\nClaim downgraded to ObservationOnly", summary, StringComparison.Ordinal);
        Assert.DoesNotContain(_root, summary, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManagedOutput_UnusableReceiptPreservesDirectoryAndAllowsFreshValidation(bool forceFresh)
    {
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "src/feature.cs", "class Feature { }");
        var options = ManagedOptions(fixture, scope: "coverage");
        var workflow = fixture.CreateWorkflow(BuildCompleteFreshProofAsync);
        await VerifyInitialReuseAsync(workflow, options);

        var control = TestPathUtils.PathUnder(fixture.Root, ".git", "appsurface-local-evidence");
        var receipt = TestPathUtils.PathUnder(control, "latest-pass.json");
        File.Delete(receipt);
        Directory.CreateDirectory(receipt);
        var sentinel = TestPathUtils.PathUnder(receipt, "sentinel");
        await File.WriteAllTextAsync(sentinel, "preserve this data");

        if (forceFresh)
            options = options with { Fresh = true };
        var fresh = await AssertFreshRunAsync(workflow, options, forceFresh
            ? "--fresh true was requested."
            : "the retained proof or its receipt is unusable.");

        Assert.Contains("Could not record the local evidence reuse receipt:", fresh.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("Could not record the local evidence reuse receipt:", fresh.Output, StringComparison.Ordinal);
        Assert.Equal("preserve this data", await File.ReadAllTextAsync(sentinel));
        Assert.True(File.Exists(TestPathUtils.PathUnder(control, "latest-pass.revoked")));
        var retained = TestPathUtils.PathUnder(fixture.Root, "TestResults", "repository-evidence", "local");
        var manifest = ReadArchive(retained, "latest.zip", "proof/evidence-manifest.json");
        Assert.NotNull(manifest);
        Assert.Equal(EvidenceClaimKind.TargetedComplete,
            EvidenceCanonicalJson.Deserialize<EvidenceManifest>(System.Text.Encoding.UTF8.GetBytes(manifest)).ClaimKind);
    }

    [Fact]
    public async Task ManagedOutput_FailedFreshRunLeavesRestoredReceiptRevokedUntilNextPass()
    {
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "src/feature.cs", "class Feature { }");
        var options = ManagedOptions(fixture, scope: "coverage");
        var fail = false;
        var workflow = fixture.CreateWorkflow((runOptions, token, _) =>
            BuildCompleteProofAsync(runOptions, token, failed: fail));
        await VerifyInitialReuseAsync(workflow, options);

        var control = TestPathUtils.PathUnder(fixture.Root, ".git", "appsurface-local-evidence");
        var receipt = TestPathUtils.PathUnder(control, "latest-pass.json");
        var previousReceipt = await File.ReadAllBytesAsync(receipt);
        var archive = TestPathUtils.PathUnder(fixture.Root, "TestResults", "repository-evidence", "local", "latest.zip");
        var previousArchive = await File.ReadAllBytesAsync(archive);
        File.Delete(receipt);
        Directory.CreateDirectory(receipt);

        fail = true;
        options = options with { Fresh = true };
        await Assert.ThrowsAsync<InvalidOperationException>(() => workflow.RunAsync(options, CancellationToken.None));
        Assert.Equal(previousArchive, await File.ReadAllBytesAsync(archive));
        var revocation = TestPathUtils.PathUnder(control, "latest-pass.revoked");
        Assert.True(File.Exists(revocation));

        Directory.Delete(receipt);
        await File.WriteAllBytesAsync(receipt, previousReceipt);
        options = options with { Fresh = false };
        fail = false;
        await AssertFreshRunAsync(workflow, options, "the retained proof or its receipt is unusable.");

        Assert.False(File.Exists(revocation));
        await AssertReusedRunAsync(workflow, options);
    }

    [Fact]
    public async Task ManagedOutput_PendingCleanupBlocksAnOtherwiseReusablePassAndAllowsPlanning()
    {
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "src/feature.cs", "class Feature { }");
        var options = ManagedOptions(fixture, scope: "coverage");
        var workflow = fixture.CreateWorkflow(BuildCompleteFreshProofAsync);
        Assert.Equal(0, await workflow.RunAsync(options, CancellationToken.None));
        var marker = TestPathUtils.PathUnder(fixture.Root, ".git", "appsurface-local-evidence", "run.pending-cleanup");
        await File.WriteAllTextAsync(marker, "Previous run has not confirmed cleanup.");

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => workflow.RunAsync(options, CancellationToken.None));
        Assert.Contains(marker, failure.Message, StringComparison.Ordinal);
        options = options with { PlanOnly = true };
        Assert.Equal(0, await workflow.RunAsync(options, CancellationToken.None));
        Assert.True(File.Exists(marker));
    }

    [Fact]
    public async Task ExplicitOutput_ReportsRawPath()
    {
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "docs/guide.md", "local docs change");
        var options = Options(fixture);
        var outputPath = options.Output!;
        var workflow = new LocalEvidenceWorkflow();

        var result = await CaptureConsoleOutputAsync(() => workflow.RunAsync(options, CancellationToken.None));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(["Local evidence output: " + outputPath], LocalEvidenceOutputLines(result.Output));
        Assert.Contains("Local evidence gate passed:", result.Output, StringComparison.Ordinal);
        var summary = await File.ReadAllTextAsync(TestPathUtils.PathUnder(outputPath, "proof", "evidence-summary.md"));
        Assert.Contains("Claim: `NoEvidenceRequired`", summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LocalPlan_UsesThePolicySnapshotCapturedBeforeOutputAnnouncement()
    {
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "docs/guide.md", "local docs change");
        var options = Options(fixture, planOnly: true);
        var policyPath = options.Policy!;
        var originalPolicy = EvidenceCanonicalJson.Deserialize<EvidencePolicy>(await File.ReadAllBytesAsync(policyPath));
        var replacementPolicy = originalPolicy with { Id = "replacement-policy" };
        var replacementBytes = EvidenceCanonicalJson.Serialize(replacementPolicy);
        var announcement = "Local evidence output: " + options.Output!;
        var policyReplaced = false;
        var workflow = new LocalEvidenceWorkflow();

        var result = await CaptureConsoleOutputAsync(() => workflow.RunAsync(options, CancellationToken.None), line =>
        {
            if (line != announcement) return;
            File.WriteAllBytes(policyPath, replacementBytes);
            policyReplaced = true;
        });

        Assert.Equal(0, result.ExitCode);
        Assert.True(policyReplaced);
        Assert.Equal([announcement], LocalEvidenceOutputLines(result.Output));
        using var sourceState = JsonDocument.Parse(await File.ReadAllTextAsync(TestPathUtils.PathUnder(options.Output!, "source-state.json")));
        var sourceDigest = sourceState.RootElement.GetProperty("sourceDigest").GetString();
        Assert.Equal(originalPolicy.Id + "-local-" + sourceDigest, ReadPlan(options.Output!).PolicyId);
    }

    [Fact]
    public async Task LocalPlan_RejectsOversizedPolicyBeforeCreatingOutput()
    {
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "docs/guide.md", "local docs change");
        var options = Options(fixture, planOnly: true);
        var policy = TestPathUtils.PathUnder(_root, "oversized-policy.json");
        using (var stream = File.Create(policy))
        {
            stream.SetLength(EvidenceCanonicalJson.MaximumInputBytes + 1L);
        }
        options = options with { Policy = policy };

        var exception = await Assert.ThrowsAsync<InvalidDataException>(() =>
            new LocalEvidenceWorkflow().RunAsync(options, CancellationToken.None));

        Assert.Contains("size limit", exception.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(LastOutput));
    }

    [Fact]
    public async Task ManagedOutput_ReplacesSuccessAndPreservesSeparateFailureAndPlan()
    {
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "src/feature.cs", "class Feature { }");
        var options = ManagedOptions(fixture, scope: "coverage");
        var run = 0;
        var workflow = fixture.CreateWorkflow(async (runOptions, token, _) =>
        {
            run++;
            var output = runOptions.Output!;
            Assert.False(Directory.Exists(output));
            var result = await BuildCompleteProofAsync(runOptions, token, failed: run == 2);
            var coverage = TestPathUtils.PathUnder(output, "coverage");
            Directory.CreateDirectory(coverage);
            await File.WriteAllTextAsync(TestPathUtils.PathUnder(coverage, "coverage.cobertura.xml"), $"run {run}", token);
            await File.WriteAllTextAsync(TestPathUtils.PathUnder(coverage, "coverage-run.log"), $"log {run}", token);
            await File.WriteAllTextAsync(TestPathUtils.PathUnder(coverage, "generated.bin"), "scratch", token);
            var packageChecks = TestPathUtils.PathUnder(output, "package-checks");
            Directory.CreateDirectory(packageChecks);
            await File.WriteAllTextAsync(TestPathUtils.PathUnder(packageChecks, "generated.md"), "scratch", token);
            return result;
        });
        var retained = TestPathUtils.PathUnder(fixture.Root, "TestResults", "repository-evidence", "local");

        Assert.Equal(0, await workflow.RunAsync(options, CancellationToken.None));
        Assert.Equal("run 1", ReadArchive(retained, "latest.zip", "proof/coverage/coverage.cobertura.xml"));
        await ChangeAsync(fixture, "src/feature.cs", "class Feature { int Changed; }");
        await Assert.ThrowsAsync<InvalidOperationException>(() => workflow.RunAsync(options, CancellationToken.None));
        Assert.Equal("run 1", ReadArchive(retained, "latest.zip", "proof/coverage/coverage.cobertura.xml"));
        Assert.Equal("log 2", ReadArchive(retained, "latest-failure.zip", "proof/coverage/coverage-run.log"));

        options = options with { PlanOnly = true };
        Assert.Equal(0, await workflow.RunAsync(options, CancellationToken.None));
        Assert.NotNull(ReadArchive(retained, "latest-plan.zip", "plan/evidence-plan.json"));
        Assert.Equal(2, run);

        options = options with { PlanOnly = false };
        Assert.Equal(0, await workflow.RunAsync(options, CancellationToken.None));
        Assert.Equal("run 3", ReadArchive(retained, "latest.zip", "proof/coverage/coverage.cobertura.xml"));
        Assert.Equal("log 2", ReadArchive(retained, "latest-failure.zip", "proof/coverage/coverage-run.log"));
        var extracted = TestPathUtils.PathUnder(_root, "extracted");
        ZipFile.ExtractToDirectory(TestPathUtils.PathUnder(retained, "latest.zip"), extracted);
        await RepositoryEvidenceWorkflow.VerifyAsync(ReadPlan(extracted), ReadManifest(extracted),
            TestPathUtils.PathUnder(extracted, "proof", "artifacts"), CancellationToken.None);
        Assert.Null(ReadArchive(retained, "latest.zip", "proof/coverage/generated.bin"));
        Assert.Null(ReadArchive(retained, "latest.zip", "proof/package-checks/generated.md"));
        Assert.Empty(Directory.EnumerateFileSystemEntries(TestPathUtils.PathUnder(retained, ".scratch")));
    }

    [Theory]
    [InlineData("local-policy.json", false)]
    [InlineData("local-policy.json", true)]
    [InlineData("source-state.json", false)]
    [InlineData("source-state.json", true)]
    public async Task ManagedOutput_RejectsChangedReplayInputBeforeReplacingProof(string inputName, bool removeInput)
    {
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "src/feature.cs", "class Feature { }");
        var options = ManagedOptions(fixture, scope: "coverage");
        var replaceInput = false;
        var workflow = fixture.CreateWorkflow(async (runOptions, token, _) =>
        {
            var result = await BuildCompleteProofAsync(runOptions, token);
            if (replaceInput)
            {
                var output = Path.GetDirectoryName(runOptions.Policy!)!;
                var input = TestPathUtils.PathUnder(output, inputName);
                if (removeInput)
                    File.Delete(input);
                else
                {
                    var bytes = await File.ReadAllBytesAsync(input, token);
                    bytes[0] = (byte)'[';
                    await File.WriteAllBytesAsync(input, bytes, token);
                }
            }
            return result;
        });
        var retained = TestPathUtils.PathUnder(fixture.Root, "TestResults", "repository-evidence", "local");
        var proof = TestPathUtils.PathUnder(retained, "latest.zip");
        Assert.Equal(0, await workflow.RunAsync(options, CancellationToken.None));
        var prior = await File.ReadAllBytesAsync(proof);

        options = options with { Fresh = true };
        replaceInput = true;
        var successAnnounced = false;
        var failure = await Assert.ThrowsAsync<InvalidDataException>(() =>
            CaptureConsoleOutputAsync(() => workflow.RunAsync(options, CancellationToken.None), line =>
                successAnnounced |= line?.StartsWith("Local evidence gate passed:", StringComparison.Ordinal) == true));

        Assert.False(successAnnounced, "The workflow announced success before reporting the archive failure.");

        Assert.Equal(removeInput
            ? $"Local evidence archive is missing the verified bytes for {inputName}"
            : $"Local evidence archive digest mismatch for {inputName}", failure.Message);
        Assert.Equal(prior, await File.ReadAllBytesAsync(proof));
        Assert.Contains(failure.Message, ReadArchive(retained, "latest-failure.zip", "run-status.txt"));
        Assert.Null(ReadArchive(retained, "latest-failure.zip", "proof/evidence-manifest.json"));
    }

    [Fact]
    public async Task ManagedOutput_BlockedArchiveReplacementRetainsDiagnosticsWithoutFinalizedManifest()
    {
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "src/feature.cs", "class Feature { }");
        var options = ManagedOptions(fixture, scope: "coverage");
        var retained = TestPathUtils.PathUnder(fixture.Root, "TestResults", "repository-evidence", "local");
        var destination = TestPathUtils.PathUnder(retained, "latest.zip");
        var workflow = fixture.CreateWorkflow(async (runOptions, token, _) =>
        {
            var manifest = await BuildCompleteProofAsync(runOptions, token);
            Directory.CreateDirectory(destination);
            return manifest;
        });

        var successAnnounced = false;
        var failure = await Record.ExceptionAsync(() =>
            CaptureConsoleOutputAsync(() => workflow.RunAsync(options, CancellationToken.None), line =>
                successAnnounced |= line?.StartsWith("Local evidence gate passed:", StringComparison.Ordinal) == true));

        Assert.False(successAnnounced, "The workflow announced success before reporting the archive failure.");

        Assert.True(failure is IOException or UnauthorizedAccessException, $"Expected a blocked archive move, got: {failure}");
        Assert.True(Directory.Exists(destination));
        using var diagnostics = ZipFile.OpenRead(TestPathUtils.PathUnder(retained, "latest-failure.zip"));
        Assert.NotNull(diagnostics.GetEntry("plan/evidence-plan.json"));
        Assert.NotNull(diagnostics.GetEntry("proof/artifacts/solution-coverage/proof/result.json"));
        Assert.Null(diagnostics.GetEntry("proof/evidence-manifest.json"));
        var summary = ReadArchive(retained, "latest-failure.zip", "proof/evidence-summary.md");
        Assert.Contains("Producer results collected.", summary, StringComparison.Ordinal);
        Assert.Contains("Archive publication failed after manifest finalization.", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("Claim:", summary, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(TestPathUtils.PathUnder(retained, ".scratch")));
    }

    [Fact]
    public async Task ManagedOutput_CancellationRetainsOnlyAnObservationAlongsideThePriorProof()
    {
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "src/feature.cs", "class Feature { }");
        var options = ManagedOptions(fixture, scope: "coverage");
        using var cancellation = new CancellationTokenSource();
        var cancelAfterCollection = false;
        var workflow = fixture.CreateWorkflow(async (runOptions, token, _) =>
        {
            var result = await BuildCompleteProofAsync(runOptions, token);
            if (cancelAfterCollection)
                cancellation.Cancel();
            return result;
        });
        var retained = TestPathUtils.PathUnder(fixture.Root, "TestResults", "repository-evidence", "local");
        var proof = TestPathUtils.PathUnder(retained, "latest.zip");
        Assert.Equal(0, await workflow.RunAsync(options, CancellationToken.None));
        var prior = await File.ReadAllBytesAsync(proof);

        options = options with { Fresh = true };
        cancelAfterCollection = true;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => workflow.RunAsync(options, cancellation.Token));

        Assert.Equal(prior, await File.ReadAllBytesAsync(proof));
        var manifest = ReadArchive(retained, "latest-cancelled.zip", "proof/evidence-manifest.json");
        Assert.NotNull(manifest);
        Assert.Equal(EvidenceClaimKind.ObservationOnly,
            EvidenceCanonicalJson.Deserialize<EvidenceManifest>(System.Text.Encoding.UTF8.GetBytes(manifest)).ClaimKind);
        var summary = ReadArchive(retained, "latest-cancelled.zip", "proof/evidence-summary.md");
        Assert.Contains("Claim downgraded to ObservationOnly", summary, StringComparison.Ordinal);
        Assert.False(File.Exists(TestPathUtils.PathUnder(fixture.Root, ".git", "appsurface-local-evidence", "run.pending-cleanup")));
    }

    [Fact]
    public async Task ManagedOutput_ForwardsCacheAndRetainsScratchWhenExecutorReportsUnconfirmedCleanup()
    {
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "src/feature.cs", "class Feature { }");
        var options = ManagedOptions(fixture, scope: "coverage");
        var retained = TestPathUtils.PathUnder(fixture.Root, "TestResults", "repository-evidence", "local");
        var workflow = fixture.CreateWorkflow(async (runOptions, token, execution) =>
        {
            var managed = execution.ManagedRun;
            Assert.Equal(TestPathUtils.PathUnder(retained, ".scratch", "package-restore"), managed.PackageRestoreCache);
            await execution.VerifySourceAsync(token);

            var failure = new EvidenceCommandException("cleanup_failed", "The child did not exit.");
            var command = managed.Settlement.Track((_, _) => Task.FromException<EvidenceCommandResult>(failure));
            var request = new EvidenceCommandRequest("test-command", [], fixture.Root, TimeSpan.FromSeconds(1));
            Assert.Same(failure, await Assert.ThrowsAsync<EvidenceCommandException>(() => command(request, token)));

            return await BuildCompleteProofAsync(runOptions, token);
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() => workflow.RunAsync(options, CancellationToken.None));

        Assert.False(File.Exists(TestPathUtils.PathUnder(retained, "latest.zip")));
        var scratch = Assert.Single(Directory.EnumerateDirectories(TestPathUtils.PathUnder(retained, ".scratch")));
        Assert.Equal(EvidenceClaimKind.ObservationOnly, ReadManifest(TestPathUtils.PathUnder(scratch, "run")).ClaimKind);
        var marker = TestPathUtils.PathUnder(fixture.Root, ".git", "appsurface-local-evidence", "run.pending-cleanup");
        Assert.True(File.Exists(marker));
        var retry = await Assert.ThrowsAsync<InvalidOperationException>(() => workflow.RunAsync(options, CancellationToken.None));
        Assert.Contains(marker, retry.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            workflow.RunAsync(Options(fixture, scope: "coverage"), CancellationToken.None));
        Assert.False(Directory.Exists(LastOutput));

        options = options with { PlanOnly = true };
        Assert.Equal(0, await workflow.RunAsync(options, CancellationToken.None));
        Assert.True(File.Exists(marker));
        Assert.NotNull(ReadArchive(retained, "latest-plan.zip", "plan/evidence-plan.json"));

        var explicitPlan = Options(fixture, planOnly: true);
        Assert.Equal(0, await workflow.RunAsync(explicitPlan, CancellationToken.None));
        Assert.True(File.Exists(marker));
        Assert.Contains(ReadPlan(explicitPlan.Output!).Profile.Producers, producer => producer.Id == "solution-coverage");
    }

    [Fact]
    public async Task ExplicitRun_RejectsANestedDirectoryBeforeCreatingOutput()
    {
        var fixture = await CreateFixtureAsync();
        var nested = Directory.CreateDirectory(TestPathUtils.PathUnder(fixture.Root, "nested")).FullName;
        var options = Options(fixture);
        options = options with { Repository = nested };

        var failure = await Assert.ThrowsAsync<ValidationUsageException>(() =>
            new LocalEvidenceWorkflow().RunAsync(options, CancellationToken.None));

        Assert.Contains("Git worktree root", failure.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(LastOutput));
    }

    [Fact]
    public async Task ManagedEmptyInventory_PreservesTheSuccessAndPlanArchives()
    {
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "docs/guide.md", "local docs change");
        var workflow = new LocalEvidenceWorkflow();
        var options = ManagedOptions(fixture);
        var planOptions = options with { PlanOnly = true };
        var retained = TestPathUtils.PathUnder(fixture.Root, "TestResults", "repository-evidence", "local");
        var proof = TestPathUtils.PathUnder(retained, "latest.zip");
        var plan = TestPathUtils.PathUnder(retained, "latest-plan.zip");
        Assert.Equal(0, await workflow.RunAsync(options, CancellationToken.None));
        Assert.Equal(0, await workflow.RunAsync(planOptions, CancellationToken.None));
        var previousProof = await File.ReadAllBytesAsync(proof);
        var previousPlan = await File.ReadAllBytesAsync(plan);

        File.Delete(TestPathUtils.PathUnder(fixture.Root, "docs", "guide.md"));
        Assert.Equal(0, await workflow.RunAsync(options, CancellationToken.None));
        Assert.Equal(0, await workflow.RunAsync(planOptions, CancellationToken.None));

        Assert.Equal(previousProof, await File.ReadAllBytesAsync(proof));
        Assert.Equal(previousPlan, await File.ReadAllBytesAsync(plan));
        Assert.Empty(Directory.EnumerateDirectories(TestPathUtils.PathUnder(retained, ".scratch")));
    }

    [Fact]
    public async Task LinkedWorktree_UsesItsOwnCleanupMarker()
    {
        var fixture = await CreateFixtureAsync();
        var linked = new Fixture(TestPathUtils.PathUnder(_root, "linked"), fixture.Head, fixture.NuGetConfigPath);
        await GitAsync(fixture.Root, "worktree", "add", "--detach", "--quiet", linked.Root, fixture.Head);
        var policy = TestPathUtils.PathUnder(linked.Root, ".github", "evidence.policy.json");
        Assert.True(File.Exists(policy));
        var marker = TestPathUtils.PathUnder(fixture.Root, ".git", "appsurface-local-evidence", "run.pending-cleanup");
        Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
        await File.WriteAllTextAsync(marker, "primary worktree needs cleanup");
        await ChangeAsync(linked, "src/feature.cs", "class Feature { }");
        var options = ManagedOptions(linked, scope: "coverage");
        var workflow = linked.CreateWorkflow(BuildCompleteFreshProofAsync);

        await VerifyInitialReuseAsync(workflow, options);

        var retained = TestPathUtils.PathUnder(linked.Root, "TestResults", "repository-evidence", "local");
        Assert.NotNull(ReadArchive(retained, "latest.zip", "proof/evidence-manifest.json"));
        Assert.True(File.Exists(marker));
        Assert.False(Directory.Exists(TestPathUtils.PathUnder(fixture.Root, "TestResults")));
    }

    [Fact]
    public async Task ManagedOutput_RejectsOverlappingRunInTheSameWorktree()
    {
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "src/feature.cs", "class Feature { }");
        var options = ManagedOptions(fixture, scope: "coverage");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workflow = fixture.CreateWorkflow(async (runOptions, token, _) =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(20), token);
            return await BuildCompleteProofAsync(runOptions, token);
        });

        var active = workflow.RunAsync(options, CancellationToken.None);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(20));
            await Assert.ThrowsAsync<IOException>(() => workflow.RunAsync(options, CancellationToken.None));
            var explicitPlan = Options(fixture, planOnly: true);
            await Assert.ThrowsAsync<IOException>(() => workflow.RunAsync(explicitPlan, CancellationToken.None));
            Assert.False(Directory.Exists(explicitPlan.Output!));
        }
        finally
        {
            release.TrySetResult();
            Assert.Equal(0, await active);
        }
    }

    private async Task VerifyInitialReuseAsync(LocalEvidenceWorkflow workflow, LocalEvidenceRequest options)
    {
        await AssertFreshRunAsync(workflow, options, "no retained pass was found.");
        await AssertReusedRunAsync(workflow, options);
    }

    private async Task<CapturedRun> AssertFreshRunAsync(LocalEvidenceWorkflow workflow, LocalEvidenceRequest options,
        string? expectedReuseSkipReason = null)
    {
        var result = await CaptureConsoleOutputAsync(() => workflow.RunAsync(options, CancellationToken.None));
        AssertSuccessfulRunOutput(result, "Local evidence gate passed:");
        if (expectedReuseSkipReason is not null)
            AssertSuccessfulRunOutput(result, "Local evidence reuse skipped: " + expectedReuseSkipReason);
        return result;
    }

    private async Task AssertReusedRunAsync(LocalEvidenceWorkflow workflow, LocalEvidenceRequest options)
    {
        var result = await CaptureConsoleOutputAsync(() => workflow.RunAsync(options, CancellationToken.None));
        AssertSuccessfulRunOutput(result, "Local evidence gate reused the verified pass");
    }

    private static void AssertSuccessfulRunOutput(CapturedRun result, string expected)
    {
        if (result.ExitCode != 0 || !result.Output.Contains(expected, StringComparison.Ordinal))
            Assert.Fail($"Expected successful local evidence with '{expected}', got exit code {result.ExitCode}.\n{result.Output}");
    }

    private static async Task<(CapturedRun Result, bool CompletedPromptly)> CompleteFifoSensitiveRunAsync(
        Task<CapturedRun> pendingRun, string fifoPath)
    {
        var finished = await Task.WhenAny(pendingRun, Task.Delay(TimeSpan.FromSeconds(15)));
        if (finished != pendingRun)
        {
            // Release a legacy blocking open so a regression can fail without holding the worktree lock.
            using var unblockReader = new Process
            {
                StartInfo = new ProcessStartInfo("/bin/sh")
                {
                    UseShellExecute = false,
                },
            };
            unblockReader.StartInfo.ArgumentList.Add("-c");
            unblockReader.StartInfo.ArgumentList.Add("printf x > \"$1\"");
            unblockReader.StartInfo.ArgumentList.Add("fifo-writer");
            unblockReader.StartInfo.ArgumentList.Add(fifoPath);
            unblockReader.Start();
            var writerExit = unblockReader.WaitForExitAsync();
            if (await Task.WhenAny(writerExit, Task.Delay(TimeSpan.FromSeconds(2))) != writerExit)
            {
                unblockReader.Kill(entireProcessTree: true);
                await unblockReader.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2));
            }
            else
            {
                await writerExit;
            }
        }

        return (await pendingRun.WaitAsync(TimeSpan.FromSeconds(10)), finished == pendingRun);
    }

    private static string? ReadArchive(string root, string archiveName, string entryName)
    {
        using var archive = ZipFile.OpenRead(TestPathUtils.PathUnder(root, archiveName));
        var entry = archive.GetEntry(entryName);
        if (entry is null) return null;
        using var reader = new StreamReader(entry.Open());
        return reader.ReadToEnd();
    }

    private string LastOutput => _lastOutput ?? throw new InvalidOperationException("Test output path was not initialized.");

    private static string[] LocalEvidenceOutputLines(string output) => output
        .Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
        .Where(line => line.StartsWith("Local evidence output:", StringComparison.Ordinal))
        .ToArray();

    private async Task<CapturedRun> CaptureConsoleOutputAsync(Func<Task<int>> run, Action<string?>? afterWriteLine = null)
    {
        using var output = new CallbackTextWriter(afterWriteLine ?? (_ => { }));
        using var error = new StringWriter();
        ValidationConsole.Use(output, error);
        try
        {
            var exitCode = await run();
            return new(exitCode, output.ToString(), error.ToString());
        }
        finally
        {
            // Keep diagnostics from an earlier fresh run with the test if a later reuse assertion fails.
            if (error.GetStringBuilder().Length > 0)
                testOutput.WriteLine(error.ToString());
        }
    }

    private static async Task<string> GetSdkBasePathAsync(string dotnet, string directory)
    {
        var request = new EvidenceCommandRequest(dotnet, ["--info"], directory, TimeSpan.FromSeconds(15))
        {
            Environment = new Dictionary<string, string> { ["DOTNET_CLI_UI_LANGUAGE"] = "en-US" },
            MaximumOutputBytes = 16 * 1024,
        };
        var result = await new EvidenceCommandRunner().RunAsync(request, CancellationToken.None);
        Assert.Equal(0, result.ExitCode);
        return Assert.IsType<DotnetToolchainReport.SdkIdentity>(DotnetToolchainReport.ReadIdentity(result.StandardOutput)).BasePath;
    }

    private async Task<Fixture> CreateFixtureAsync(string? parent = null)
    {
        var root = TestPathUtils.PathUnder(parent ?? _root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        TestSdkSelection.CopyTo(root);
        await File.WriteAllTextAsync(TestPathUtils.PathUnder(root, ".gitignore"), "TestResults/\n[Bb]in/\n[Oo]bj/\n");
        var tests = Directory.CreateDirectory(TestPathUtils.PathUnder(root, "Tests")).FullName;
        await File.WriteAllTextAsync(TestPathUtils.PathUnder(tests, "Fixture.Tests.csproj"),
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework><IsTestProject>true</IsTestProject></PropertyGroup></Project>");
        await File.WriteAllTextAsync(TestPathUtils.PathUnder(tests, "Other.Tests.csproj"),
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework><IsTestProject>true</IsTestProject></PropertyGroup></Project>");
        await File.WriteAllTextAsync(TestPathUtils.PathUnder(root, "ForgeTrust.AppSurface.slnx"),
            "<Solution><Project Path=\"Tests/Fixture.Tests.csproj\" /></Solution>");
        var policy = TestPathUtils.PathUnder(root, ".github", "evidence.policy.json");
        Directory.CreateDirectory(Path.GetDirectoryName(policy)!);
        File.Copy(TestPathUtils.PathUnder(_repo, ".github", "evidence.policy.json"), policy);
        await GitAsync(root, "init", "-q");
        await GitAsync(root, "config", "user.email", "evidence-tests@example.invalid");
        await GitAsync(root, "config", "user.name", "Evidence Tests");
        await GitAsync(root, "add", ".");
        await GitAsync(root, "commit", "-qm", "baseline");
        var head = await GitAsync(root, "rev-parse", "HEAD");
        var nuGetConfigPath = TestPathUtils.PathUnder(root, ".git", "fixture-nuget.config");
        await File.WriteAllTextAsync(nuGetConfigPath, "<configuration />");
        return new Fixture(root, head.Trim(), nuGetConfigPath);
    }

    private async Task<bool> CreateExternalPackageDirectoryLinkAsync(Fixture fixture)
    {
        var exclude = TestPathUtils.PathUnder(fixture.Root, ".git", "info", "exclude");
        await File.AppendAllTextAsync(exclude, "/.gstack/\n");
        var link = TestPathUtils.PathUnder(fixture.Root, ".gstack", "unpacked");
        var target = TestPathUtils.PathUnder(_root, "external-package-input", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        var project = TestPathUtils.PathUnder(target, "Cli", "Archived.csproj");
        Directory.CreateDirectory(Path.GetDirectoryName(project)!);
        await File.WriteAllTextAsync(project, "<Project />");
        try
        {
            Directory.CreateSymbolicLink(link, target);
            return true;
        }
        catch (Exception exception) when (OperatingSystem.IsWindows()
            && exception is (IOException or UnauthorizedAccessException))
        {
            return false;
        }
    }

    private static string ShellLiteral(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    private static async Task ChangeAsync(Fixture fixture, string relativePath, string content)
    {
        var path = TestPathUtils.PathUnder(fixture.Root, relativePath.Split('/'));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, content);
    }

    private LocalEvidenceRequest Options(Fixture fixture, bool planOnly = false, string scope = "all")
    {
        _lastOutput = TestPathUtils.PathUnder(_root, "output", Guid.NewGuid().ToString("N"));
        return ManagedOptions(fixture, planOnly, scope) with { Output = _lastOutput };
    }

    private static LocalEvidenceRequest ManagedOptions(Fixture fixture, bool planOnly = false, string scope = "all") =>
        new(planOnly)
        {
            Repository = fixture.Root,
            Base = fixture.Head,
            Policy = TestPathUtils.PathUnder(fixture.Root, ".github", "evidence.policy.json"),
            Scope = scope,
        };

    private static EvidencePlan ReadPlan(string output) => EvidenceCanonicalJson.Deserialize<EvidencePlan>(File.ReadAllBytes(Path.Join(output, "plan", "evidence-plan.json")));
    private static EvidenceManifest ReadManifest(string output) => EvidenceCanonicalJson.Deserialize<EvidenceManifest>(File.ReadAllBytes(Path.Join(output, "proof", "evidence-manifest.json")));

    private static Task<EvidenceManifest> BuildCompleteFreshProofAsync(RepositoryEvidenceRequest options,
        CancellationToken cancellationToken, RepositoryEvidenceWorkflow.LocalExecutionContext _) =>
        BuildCompleteProofAsync(options, cancellationToken);

    private static async Task<EvidenceManifest> BuildCompleteProofAsync(RepositoryEvidenceRequest options,
        CancellationToken cancellationToken, bool failed = false)
    {
        var plan = EvidenceCanonicalJson.Deserialize<EvidencePlan>(await File.ReadAllBytesAsync(options.Plan!, cancellationToken));
        var output = options.Output!;
        Directory.CreateDirectory(output);
        await File.WriteAllBytesAsync(TestPathUtils.PathUnder(output, "evidence-plan.json"), EvidenceCanonicalJson.Serialize(plan), cancellationToken);
        var results = new List<EvidenceProducerResult>();
        foreach (var producer in plan.Profile.Producers)
        {
            var writer = new EvidenceArtifactWriter(producer, TestPathUtils.PathUnder(output, "artifacts", producer.Id));
            foreach (var slot in producer.ArtifactSlots.Where(slot => slot.Required))
            {
                await writer.WriteAsync(slot.LogicalName, $"proof/{slot.LogicalName}.json", "{}"u8.ToArray(), cancellationToken);
            }

            var outcome = failed ? EvidenceProducerOutcome.Failed : EvidenceProducerOutcome.Passed;
            results.Add(new EvidenceProducerResult(producer.Id, outcome,
                failed ? [] : producer.AssertionIds, Artifacts: writer.WrittenArtifacts));
        }

        await File.WriteAllTextAsync(TestPathUtils.PathUnder(output, "evidence-summary.md"), "Producer results collected.\n", cancellationToken);
        return EvidenceManifestBuilder.Build(plan, results);
    }

    private static async Task<string> GitAsync(string workingDirectory, params string[] arguments)
    {
        using var process = new Process { StartInfo = new ProcessStartInfo("git") { WorkingDirectory = workingDirectory, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false } };
        foreach (var argument in arguments) process.StartInfo.ArgumentList.Add(argument);
        process.Start();
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0) throw new InvalidOperationException(await stderr);
        return await stdout;
    }

    private sealed record Fixture(string Root, string Head, string NuGetConfigPath)
    {
        internal LocalEvidenceWorkflow CreateWorkflow(
            Func<RepositoryEvidenceRequest, CancellationToken, RepositoryEvidenceWorkflow.LocalExecutionContext, Task<EvidenceManifest>> workflow,
            Func<EvidenceCommandRequest, CancellationToken, Task<EvidenceCommandResult>>? evaluate = null)
            => new(workflow: workflow, probeCommand: (request, token) => ProbeAsync(request, token, evaluate));

        internal Task<EvidenceCommandResult> ProbeAsync(EvidenceCommandRequest request, CancellationToken token,
            Func<EvidenceCommandRequest, CancellationToken, Task<EvidenceCommandResult>>? evaluate = null)
        {
            var runner = new EvidenceCommandRunner();
            // Keep the real SDK identity probe and use a deterministic evaluation response for this fixture.
            return request.Arguments switch
            {
                ["--info"] => runner.RunAsync(request, token),
                ["nuget", "config", "paths"] => Task.FromResult(new EvidenceCommandResult(0, NuGetConfigPath + "\n", string.Empty, 0)),
                ["sln", _, "list"] => Task.FromResult(Evaluate(request)),
                ["msbuild", ..] => evaluate is null ? Task.FromResult(Evaluate(request)) : evaluate(request, token),
                _ => throw new Xunit.Sdk.XunitException($"Unexpected local evidence probe arguments ({string.Join(" ", request.Arguments)})."),
            };
        }

        internal EvidenceCommandResult Evaluate(EvidenceCommandRequest request)
        {
            if (request.Arguments is ["sln", var solution, "list"])
            {
                // This fixture models the selected SDK's solution listing without starting an SDK process.
                var paths = System.Xml.Linq.XDocument.Load(solution).Descendants("Project")
                    .Select(project => project.Attribute("Path")!.Value);
                return new(0, "Project(s)\n----------\n" + string.Join('\n', paths), string.Empty, 0);
            }
            var configuration = request.Arguments.Single(argument => argument.StartsWith("-property:Configuration=", StringComparison.Ordinal))
                ["-property:Configuration=".Length..];
            var framework = request.Arguments.FirstOrDefault(argument => argument.StartsWith("-property:TargetFramework=", StringComparison.Ordinal))
                ?["-property:TargetFramework=".Length..] ?? "net10.0";
            var settings = TestPathUtils.PathUnder(Root, "Tests", "policy.runsettings");
            return EvaluationResult(configuration, framework, File.Exists(settings) ? settings : null);
        }

        internal static EvidenceCommandResult EvaluationResult(string configuration, string framework, string? settings = null)
        {
            var json = JsonSerializer.Serialize(new
            {
                Properties = new
                {
                    Configuration = configuration,
                    TargetFramework = framework,
                    TargetFrameworks = "",
                    VSTestSetting = "",
                    RunSettingsFilePath = settings ?? "",
                    VSTestCLIRunSettings = "",
                }
            });
            return new(0, json, string.Empty, 0);
        }
    }

    private sealed record CapturedRun(int ExitCode, string Output, string Error);

    private sealed class CallbackTextWriter(Action<string?> afterWriteLine) : StringWriter
    {
        public override void WriteLine(string? value)
        {
            base.WriteLine(value);
            afterWriteLine(value);
        }
    }
}
