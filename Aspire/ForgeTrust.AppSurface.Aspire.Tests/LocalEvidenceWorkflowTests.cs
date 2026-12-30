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
using static ForgeTrust.AppSurface.Aspire.Tests.LocalEvidenceTestRepository;

namespace ForgeTrust.AppSurface.Aspire.Tests;

[Collection("Native evidence program")]
[Trait("TestHost", "native-consumer")]
public sealed class LocalEvidenceWorkflowTests(
    ITestOutputHelper testOutput,
    LocalEvidenceWorkflowTests.RepositoryTemplate repositoryTemplate)
    : IClassFixture<LocalEvidenceWorkflowTests.RepositoryTemplate>, IDisposable
{
    private const string PolicyPath = ".github/evidence.policy.json";
    private const string StoragePath = "tools/ForgeTrust.AppSurface.Evidence.Validation/PackedStorageProducer.cs";
    private readonly string _root = Directory.CreateTempSubdirectory("local-evidence-workflow-").FullName;
    private string? _lastOutput;

    [Fact]
    public async Task SdkReport_SharedOnlyByUnchangedCopiesOfTheTemplatePin()
    {
        var first = await CreateFixtureAsync();
        var second = await CreateFixtureAsync();
        var host = DotnetHost.Resolve(null);
        var request = new EvidenceCommandRequest(host, ["--info"], first.Root, TimeSpan.FromSeconds(15))
        {
            Environment = new Dictionary<string, string>(new RepositoryCheckSettings(first.Root, host, first.Root).CommandEnvironment)
            {
                ["DOTNET_CLI_UI_LANGUAGE"] = "en-US",
            },
            MaximumOutputBytes = 16 * 1024,
        };
        var report = await first.SharedSdkProbe(request, CancellationToken.None);
        Assert.NotNull(DotnetToolchainReport.ReadIdentity(report.StandardOutput));
        var copy = request with { WorkingDirectory = second.Root };
        Assert.Same(report, await second.SharedSdkProbe(copy, CancellationToken.None));

        // Even a valid edit that preserves the file length must bypass the cache on every read.
        var pin = TestPathUtils.PathUnder(second.Root, "global.json");
        var bytes = await File.ReadAllBytesAsync(pin);
        var space = Array.IndexOf(bytes, (byte)' ');
        Assert.True(space >= 0);
        bytes[space] = (byte)'\t';
        await File.WriteAllBytesAsync(pin, bytes);
        var changed = await second.SharedSdkProbe(copy, CancellationToken.None);
        Assert.Equal(0, changed.ExitCode);
        Assert.NotSame(report, changed);
        Assert.NotSame(changed, await second.SharedSdkProbe(copy, CancellationToken.None));

        File.Move(pin, TestPathUtils.PathUnder(_root, "global.json"));
        Assert.NotSame(report, await second.SharedSdkProbe(copy, CancellationToken.None));
        Assert.Same(report, await first.SharedSdkProbe(request, CancellationToken.None));
    }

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
        var workflow = fixture.CreateWorkflow(async (options, cancellationToken, execution) =>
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

    [Fact]
    public async Task ExplicitOutput_FinalizationNeverWritesDiagnosticsToAReplacement()
    {
        if (OperatingSystem.IsWindows()) return; // The retained handle prevents renaming on Windows.
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "src/new-feature.cs", "class Feature { }");
        var request = Options(fixture, scope: "coverage");
        var output = request.Output!;
        var proof = TestPathUtils.PathUnder(output, "proof");
        var summary = TestPathUtils.PathUnder(proof, "evidence-summary.md");
        var workflow = fixture.CreateWorkflow(async (options, token, _) =>
        {
            var result = await BuildCompleteProofAsync(options, token);
            Directory.Move(output, TestPathUtils.PathUnder(_root, "moved-output"));
            Directory.CreateDirectory(proof);
            await File.WriteAllTextAsync(summary, "caller data", token);
            return result;
        });

        await Assert.ThrowsAnyAsync<IOException>(() => workflow.RunAsync(request, CancellationToken.None));
        Assert.Equal("caller data", await File.ReadAllTextAsync(summary));
        Assert.Equal(summary, Assert.Single(Directory.GetFileSystemEntries(proof)));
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
        var workflow = fixture.CreateWorkflow(async (options, cancellationToken, _) =>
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
        var workflow = fixture.CreateWorkflow((_, _, _) => throw new InvalidOperationException("producer startup failed"));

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
            WriteInvalidCandidate(command);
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
            if (createPackage)
                WriteInvalidCandidate(command);
            return Task.FromResult(new EvidenceCommandResult(exitCode, "stdout", "stderr", 1) { OutputTruncated = truncated });
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() => workflow.RunAsync(Options(fixture, scope: "native"), CancellationToken.None));
        var output = LastOutput;
        Assert.Contains("stdout", await File.ReadAllTextAsync(Path.Join(output, "package-build.log")));
        Assert.False(File.Exists(Path.Join(output, "proof", "evidence-manifest.json")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SourceDriftDuringPackageBuild_RejectsBeforeManifestCreation(bool includeCoverage)
    {
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, StoragePath, "// initial change");
        var options = includeCoverage ? ManagedOptions(fixture) : Options(fixture, scope: "native");
        var coverageProbed = false;
        var packed = false;
        var workflow = new LocalEvidenceWorkflow(PackAsync,
            workflow: (_, _, _) => throw new Xunit.Sdk.XunitException("Source drift must stop producer launch."),
            probeCommand: ProbeAsync);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => workflow.RunAsync(options, CancellationToken.None));
        Assert.True(packed);
        Assert.Contains("local source or policy changed", error.Message, StringComparison.Ordinal);
        if (options.Output is { } output)
            Assert.False(File.Exists(TestPathUtils.PathUnder(output, "proof", "evidence-manifest.json")));

        Task<EvidenceCommandResult> PackAsync(EvidenceCommandRequest command, CancellationToken _)
        {
            Assert.Equal(includeCoverage, coverageProbed);
            File.WriteAllText(TestPathUtils.PathUnder(fixture.Root, StoragePath), "// changed while collecting");
            WriteInvalidCandidate(command);
            packed = true;
            return Task.FromResult(new EvidenceCommandResult(0, "built", string.Empty, 1));
        }

        Task<EvidenceCommandResult> ProbeAsync(EvidenceCommandRequest request, CancellationToken token)
        {
            Assert.False(packed, "Source drift must stop the second coverage probe.");
            if (request.Arguments is ["msbuild", ..]) coverageProbed = true;
            return fixture.ProbeAsync(request, token);
        }
    }

    private static void WriteInvalidCandidate(EvidenceCommandRequest command)
    {
        var output = command.Arguments[command.Arguments.ToList().IndexOf("--output") + 1];
        Directory.CreateDirectory(output);
        const string prefix = "/p:PackageVersion=";
        var version = command.Arguments.Single(argument => argument.StartsWith(prefix, StringComparison.Ordinal))[prefix.Length..];
        File.WriteAllText(TestPathUtils.PathUnder(output, $"ForgeTrust.AppSurface.Cli.{version}.nupkg"), "deliberately invalid package");
    }

    [Fact]
    public async Task OutputCollisionAndCancellationAreRejected()
    {
        var fixture = await CreateFixtureAsync();
        var workflow = new LocalEvidenceWorkflow();
        var collision = TestPathUtils.PathUnder(_root, "existing");
        Directory.CreateDirectory(collision);
        LocalEvidenceWorkflow.RequireFreshOutputPath(TestPathUtils.PathUnder(_root, "fresh-output"));
        Assert.Throws<ValidationUsageException>(() => LocalEvidenceWorkflow.RequireFreshOutputPath(collision));
        var collisionOptions = Options(fixture);
        collisionOptions = collisionOptions with { Output = collision };
        await Assert.ThrowsAsync<ValidationUsageException>(() => workflow.RunAsync(collisionOptions, CancellationToken.None));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => workflow.RunAsync(Options(fixture), cancelled.Token));
    }

    [Fact]
    public void LocalAdmissionGuardsRejectDriftAndKeepUnavailableFingerprintsOptional()
    {
        static LocalEvidenceInputFingerprint.Snapshot Snapshot(string? digest,
            LocalEvidenceInputFingerprint.UnavailableReason reason = LocalEvidenceInputFingerprint.UnavailableReason.None) =>
            new(digest, PackageProjectSnapshot.NotSelected, reason);

        LocalEvidenceWorkflow.RequireComparisonAvailable(Snapshot(null, LocalEvidenceInputFingerprint.UnavailableReason.SdkUnavailable));
        Assert.Contains("comparison changed", Assert.Throws<InvalidOperationException>(() =>
            LocalEvidenceWorkflow.RequireComparisonAvailable(Snapshot(null,
                LocalEvidenceInputFingerprint.UnavailableReason.ComparisonChanged))).Message, StringComparison.Ordinal);

        Assert.Equal("stable", LocalEvidenceWorkflow.RequireInputsUnchanged(Snapshot("stable"), Snapshot("stable")));
        Assert.Null(LocalEvidenceWorkflow.RequireInputsUnchanged(Snapshot(null), Snapshot(null)));
        Assert.Null(LocalEvidenceWorkflow.RequireInputsUnchanged(Snapshot(null), Snapshot("available-after-admission")));
        Assert.Null(LocalEvidenceWorkflow.RequireInputsUnchanged(Snapshot("available-before-admission"), Snapshot(null)));
        Assert.Contains("inputs changed", Assert.Throws<InvalidOperationException>(() =>
            LocalEvidenceWorkflow.RequireInputsUnchanged(Snapshot("sdk-or-execution-identity-a"),
                Snapshot("sdk-or-execution-identity-b"))).Message, StringComparison.Ordinal);
        Assert.Contains("inputs changed", Assert.Throws<InvalidOperationException>(() =>
            LocalEvidenceWorkflow.RequireInputsUnchanged(Snapshot("same"), Snapshot(null,
                LocalEvidenceInputFingerprint.UnavailableReason.ComparisonChanged))).Message, StringComparison.Ordinal);

        LocalEvidenceWorkflow.RequireSameDotnetHost("host-a", "host-a");
        Assert.Contains(".NET host changed", Assert.Throws<InvalidOperationException>(() =>
            LocalEvidenceWorkflow.RequireSameDotnetHost("host-a", "host-b")).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void RepositoryPreHostCheckCoversOptionalOutputClaimAndScratchParent(bool claimOutput, bool provideScratchParent)
    {
        var output = TestPathUtils.PathUnder(_root, "pre-host", claimOutput.ToString(), provideScratchParent.ToString(), "output");
        if (!claimOutput) Directory.CreateDirectory(output);
        var scratchParent = provideScratchParent ? TestPathUtils.PathUnder(_root, "pre-host-scratch") : null;
        if (scratchParent is not null) Directory.CreateDirectory(scratchParent);
        var checkedPaths = new List<string>();
        using var managedRun = new LocalEvidenceOutput.ManagedRun(null)
        {
            ReadAvailableBytes = path =>
            {
                checkedPaths.Add(path);
                return long.MaxValue;
            },
        };
        if (claimOutput) managedRun.ClaimOutput(output);

        RepositoryEvidenceWorkflow.VerifyBeforeHostExecution(managedRun, output, scratchParent);

        Assert.Equal([Path.GetFullPath(output), Path.GetFullPath(scratchParent ?? Path.GetTempPath())], checkedPaths);
    }

    [Fact]
    public void RepositoryPreHostSpaceFailureRetainsCandidate()
    {
        var output = TestPathUtils.PathUnder(_root, "pre-host-space-failure");
        Directory.CreateDirectory(output);
        using var managedRun = new LocalEvidenceOutput.ManagedRun(null) { ReadAvailableBytes = _ => 0 };

        Assert.Throws<IOException>(() => RepositoryEvidenceWorkflow.VerifyBeforeHostExecution(managedRun, output, null));

        Assert.True(managedRun.RetainCandidate);
    }

    [Fact]
    public async Task UnavailableFingerprintAtAdmissionStillRunsTheSelectedProducer()
    {
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "src/new-feature.cs", "class Feature { }");
        var producerRuns = 0;
        var workflow = new LocalEvidenceWorkflow(
            workflow: async (runOptions, token, _) =>
            {
                producerRuns++;
                return await BuildCompleteProofAsync(runOptions, token);
            },
            probeCommand: (request, _) =>
            {
                Assert.Equal(["--info"], request.Arguments);
                return Task.FromResult(new EvidenceCommandResult(1, string.Empty, "SDK identity unavailable", 1));
            });
        var options = Options(fixture, scope: "coverage") with { Dotnet = DotnetHost.Resolve(null) };

        Assert.Equal(0, await workflow.RunAsync(options, CancellationToken.None));

        Assert.Equal(1, producerRuns);
        Assert.Equal(EvidenceClaimKind.TargetedComplete, ReadManifest(LastOutput).ClaimKind);
    }

    [Fact]
    public async Task InvalidPolicyBeforeAdmissionPreservesPriorDiagnostics()
    {
        var fixture = await CreateFixtureAsync();
        var options = ManagedOptions(fixture);
        var results = TestPathUtils.PathUnder(fixture.Root, "TestResults", "repository-evidence", "local");
        Directory.CreateDirectory(results);
        var failure = TestPathUtils.PathUnder(results, "latest-failure.zip");
        await File.WriteAllTextAsync(failure, "prior diagnostics");
        await File.WriteAllTextAsync(options.Policy!, "{");

        await Assert.ThrowsAsync<JsonException>(() => new LocalEvidenceWorkflow().RunAsync(options, default));

        Assert.Equal("prior diagnostics", await File.ReadAllTextAsync(failure));
        Assert.False(Directory.Exists(options.ProducerGateName));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SettlementFailure_WithVerifiedProofDoesNotAnnounceSuccess(bool managed)
    {
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "src/new-feature.cs", "class Feature { }");
        var options = managed ? ManagedOptions(fixture, scope: "coverage") : Options(fixture, scope: "coverage");
        var snapshot = TestPathUtils.PathUnder(options.ProducerGateName, "queue.json");
        var workflow = fixture.CreateWorkflow(async (run, token, _) =>
        {
            var proof = await BuildCompleteProofAsync(run, token);
            await File.WriteAllTextAsync(snapshot, "{", token);
            return proof;
        });

        var announced = false;
        var error = await Assert.ThrowsAsync<IOException>(() =>
            CaptureConsoleOutputAsync(() => workflow.RunAsync(options, default), line =>
                announced |= line?.StartsWith("Local evidence gate passed:", StringComparison.Ordinal) == true));

        Assert.Contains("validation queue", error.Message, StringComparison.Ordinal);
        Assert.False(announced);
        Assert.Equal("{", await File.ReadAllTextAsync(snapshot));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task PolicyDriftDuringFingerprintCaptureStopsProducerAfterAdmission(int changeOnProbe)
    {
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "src/new-feature.cs", "class Feature { }");
        var policy = TestPathUtils.PathUnder(fixture.Root, ".github", "evidence.policy.json");
        var probes = 0;
        var producerRuns = 0;
        var workflow = new LocalEvidenceWorkflow(
            workflow: async (runOptions, token, _) =>
            {
                producerRuns++;
                return await BuildCompleteProofAsync(runOptions, token);
            },
            probeCommand: async (request, token) =>
            {
                Assert.Equal(["--info"], request.Arguments);
                if (++probes == changeOnProbe)
                {
                    await File.AppendAllTextAsync(policy, "\n", token);
                }
                return new EvidenceCommandResult(1, string.Empty, "SDK identity unavailable", 1);
            });
        var options = Options(fixture, scope: "coverage") with { Dotnet = DotnetHost.Resolve(null) };

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => workflow.RunAsync(options, CancellationToken.None));

        Assert.Contains("source or policy changed", failure.Message, StringComparison.Ordinal);
        Assert.Equal(0, producerRuns);
        Assert.False(File.Exists(TestPathUtils.PathUnder(LastOutput, "proof", "evidence-manifest.json")));
    }

    [Theory]
    [InlineData("sdk")]
    [InlineData("nuget-configuration")]
    public async Task SdkOrExecutionIdentityDriftAfterAdmissionStopsProducer(string changedIdentity)
    {
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "src/new-feature.cs", "class Feature { }");
        var alternateConfig = TestPathUtils.PathUnder(fixture.Root, ".git", "alternate-nuget.config");
        await File.WriteAllTextAsync(alternateConfig, "<configuration><packageSources /></configuration>");
        var host = DotnetHost.Resolve(null);
        var runner = new EvidenceCommandRunner();
        var sdkReads = 0;
        var configReads = 0;
        var producerRuns = 0;
        async Task<EvidenceCommandResult> ProbeAsync(EvidenceCommandRequest request, CancellationToken token)
        {
            if (request.Arguments.SequenceEqual(["--info"]))
            {
                sdkReads++;
                var result = await runner.RunAsync(request, token);
                return changedIdentity == "sdk" && sdkReads == 2 ? ChangeReportedHostVersion(result) : result;
            }
            if (request.Arguments.SequenceEqual(["nuget", "config", "paths"]))
            {
                configReads++;
                var path = changedIdentity == "nuget-configuration" && configReads == 2
                    ? alternateConfig
                    : fixture.NuGetConfigPath;
                return new EvidenceCommandResult(0, path + "\n", string.Empty, 1);
            }
            return await fixture.ProbeAsync(request, token);
        }
        var workflow = new LocalEvidenceWorkflow(
            workflow: async (runOptions, token, _) =>
            {
                producerRuns++;
                return await BuildCompleteProofAsync(runOptions, token);
            },
            probeCommand: ProbeAsync);
        var options = Options(fixture, scope: "coverage") with { Dotnet = host };

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => workflow.RunAsync(options, CancellationToken.None));

        Assert.Contains("inputs changed", failure.Message, StringComparison.Ordinal);
        Assert.Equal(0, producerRuns);
        Assert.Equal(2, sdkReads);
        Assert.Equal(2, configReads);
        Assert.False(File.Exists(TestPathUtils.PathUnder(LastOutput, "proof", "evidence-manifest.json")));
    }

    private static EvidenceCommandResult ChangeReportedHostVersion(EvidenceCommandResult result)
    {
        var lines = result.StandardOutput.Split('\n');
        var hostHeading = Array.FindIndex(lines, line => line.Trim() == "Host:");
        var versionLine = hostHeading < 0 ? -1
            : Array.FindIndex(lines, hostHeading + 1, line => line.TrimStart().StartsWith("Version:", StringComparison.Ordinal));
        if (versionLine < 0)
            throw new Xunit.Sdk.XunitException("The SDK report did not contain a host version to vary.");

        var label = lines[versionLine].IndexOf("Version:", StringComparison.Ordinal);
        lines[versionLine] = lines[versionLine][..label] + "Version: 999.0.0";
        return result with { StandardOutput = string.Join('\n', lines) };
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
    public async Task ManagedOutput_ReusesVerifiedPassUnlessExplicitOutputOrFreshIsRequested()
    {
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "src/feature.cs", "class Feature { }");
        var options = ManagedOptions(fixture, scope: "coverage");
        var runs = 0;
        var workflow = fixture.CreateWorkflow((runOptions, token, _) =>
        {
            runs++;
            return BuildCompleteProofAsync(runOptions, token);
        });
        await CreateInitialPassAsync(workflow, options);
        Assert.Equal(1, runs);

        var archive = TestPathUtils.PathUnder(fixture.Root, "TestResults", "repository-evidence", "local", "latest.zip");
        var receipt = TestPathUtils.PathUnder(fixture.Root, ".git", "appsurface-local-evidence", "latest-pass.json");
        var originalReceipt = await File.ReadAllBytesAsync(receipt);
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
        await AssertManagedPassUnchangedAsync();

        // The explicit run writes elsewhere, so the forced run still starts with the matching pass.
        var explicitOptions = Options(fixture, scope: "coverage");
        await AssertFreshRunAsync(workflow, explicitOptions);
        Assert.Equal(2, runs);
        Assert.Equal(EvidenceClaimKind.TargetedComplete, ReadManifest(explicitOptions.Output!).ClaimKind);
        await AssertManagedPassUnchangedAsync();

        await AssertFreshRunAsync(workflow, options with { Fresh = true }, "--fresh true was requested.");
        Assert.Equal(3, runs);

        async Task AssertManagedPassUnchangedAsync()
        {
            Assert.Equal(original, await File.ReadAllBytesAsync(archive));
            Assert.Equal(originalWrite, File.GetLastWriteTimeUtc(archive));
            Assert.Equal(originalReceipt, await File.ReadAllBytesAsync(receipt));
        }
    }

    [Fact]
    public async Task ManagedCoverage_SettingsPolicyFlipInvalidatesTheOuterArchiveInBothDirections()
    {
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "src/feature.cs", "class Feature { }");
        await ChangeAsync(fixture, "Tests/policy.runsettings", Settings("true"));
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

        // The verified replacement for the first flip is the starting pass for the reverse flip.
        await FlipAsync("false", expectedRuns: 2);
        await FlipAsync("true", expectedRuns: 3);

        async Task FlipAsync(string value, int expectedRuns)
        {
            var before = evaluations;
            await ChangeAsync(fixture, "Tests/policy.runsettings", Settings(value));
            await AssertFreshRunAsync(workflow, options, "validation inputs changed.");
            Assert.Equal(expectedRuns, runs);
            await AssertReusedRunAsync(workflow, options);
            Assert.Equal(expectedRuns, runs);
            Assert.True(evaluations >= before + 3);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ManagedCoverage_SettingsDriftRejectsAdmissionOrWithholdsTheLaunchReceipt(bool changesDuringAdmission)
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
            var lastStableRead = changesDuringAdmission ? 1 : 2;
            var name = Interlocked.Increment(ref evaluations) <= lastStableRead ? "first.runsettings" : "second.runsettings";
            return Task.FromResult(EvaluationResult("Release", "net10.0",
                TestPathUtils.PathUnder(fixture.Root, "Tests", name)));
        });

        if (changesDuringAdmission)
        {
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => workflow.RunAsync(options, CancellationToken.None));
            Assert.Contains("inputs changed", failure.Message, StringComparison.Ordinal);
            Assert.Equal(0, runs);
        }
        else
        {
            Assert.Equal(0, await workflow.RunAsync(options, CancellationToken.None));
            Assert.Equal(1, runs);
        }
        Assert.False(File.Exists(TestPathUtils.PathUnder(fixture.Root, ".git", "appsurface-local-evidence", "latest-pass.json")));

        await VerifyInitialReuseAsync(workflow, options);
        Assert.Equal(changesDuringAdmission ? 1 : 2, runs);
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
            EvidenceDigest.Sha256(await File.ReadAllBytesAsync(options.Policy!)), options.Scope, DotnetHost.Resolve(null), plan.Profile);
        var settlement = new RepositoryCommandSettlement();
        var control = TestPathUtils.PathUnder(fixture.Root, ".git", "appsurface-local-evidence");
        var reuse = new LocalEvidenceReuse(control, TestPathUtils.PathUnder(retained, "latest.zip"));
        var result = await reuse.LookupAsync(token => LocalEvidenceInputFingerprint.CaptureAsync(inputs, settlement, token,
                (request, cancellation) => fixture.ProbeAsync(request, cancellation)), forceFresh: false,
            async _ => await ChangeAsync(fixture, "Tests/policy.runsettings", Settings("false")), CancellationToken.None);

        Assert.Equal(LocalEvidenceReuse.Decision.InputsChanged, result.Decision);
        Assert.True(File.Exists(TestPathUtils.PathUnder(control, "latest-pass.json")));
        reuse.CommitFresh(CancellationToken.None);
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
            "coverage", DotnetHost.Resolve(null), profile);
        var snapshot = await LocalEvidenceInputFingerprint.CaptureAsync(inputs, new RepositoryCommandSettlement(),
            CancellationToken.None, (_, _) => throw new Xunit.Sdk.XunitException("Fresh-only profiles must not probe."));

        Assert.Null(snapshot.Digest);
        Assert.Equal(LocalEvidenceInputFingerprint.UnavailableReason.FreshProducerRequired, snapshot.Reason);
        Assert.NotNull(snapshot.IgnoredBuildDirectories);
    }

    [Fact]
    public async Task CoverageFingerprint_WithoutDotnetCannotProbeOrReuse()
    {
        var fixture = await CreateFixtureAsync();
        var profile = new EvidenceProfile("coverage", EvidenceProfileScope.Targeted, [],
            [EvidenceProducerCatalog.Declaration(EvidenceProducerCatalog.SolutionCoverageId)], []);
        var inputs = new LocalEvidenceInputFingerprint.Inputs(fixture.Root, fixture.Head, fixture.Head,
            "plan", "policy", "coverage", null, profile);
        var snapshot = await LocalEvidenceInputFingerprint.CaptureAsync(inputs, new RepositoryCommandSettlement(),
            CancellationToken.None, (_, _) => throw new Xunit.Sdk.XunitException("A missing host must not probe."));

        Assert.Null(snapshot.Digest);
        Assert.Equal(LocalEvidenceInputFingerprint.UnavailableReason.CoverageIdentityUnavailable, snapshot.Reason);
    }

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
            archivedPlan.PlanDigest, EvidenceDigest.Sha256(policyBytes), options.Scope, null, archivedPlan.Profile);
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
        var decision = await reuse.LookupAsync(token => LocalEvidenceInputFingerprint.CaptureAsync(inputs, settlement, token,
                (request, cancellation) => fixture.ProbeAsync(request, cancellation)),
            forceFresh: false, _ => Task.CompletedTask, CancellationToken.None);

        Assert.Equal(LocalEvidenceReuse.Decision.ProofUnusable, decision.Decision);
        Assert.Equal(1, replacements);
        Assert.True(File.Exists(receipt));
        reuse.CommitFresh(CancellationToken.None);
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
        }, probeEverySdkRead: true);

        await AssertFreshRunAsync(workflow, options, "no retained pass was found.");
        Assert.Equal(1, producerRuns);
        Assert.True(File.Exists(archive));
        await File.WriteAllTextAsync(counter, "0\n");
        await File.WriteAllTextAsync(armed, "armed\n");

        await AssertFreshRunAsync(workflow, options, "the retained proof or its receipt is unusable.");

        Assert.Equal(2, producerRuns);
        // Two reuse probes, fresh admission, pre-launch coverage settings and final verification.
        Assert.Equal("5", (await File.ReadAllTextAsync(counter)).Trim());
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

    [Fact]
    public async Task ManagedCoverage_IgnoredImportedPropsInvalidatePassAndThenReuse()
    {
        var fixture = await CreateFixtureAsync();
        const string projectPath = "src/Tracked.csproj";
        const string tool = ".gstack/BuildInput.props";
        const string dependency = "vendor/node_modules/BuildInput.props";
        const string manual = "TestResults/repository-evidence/local/manual/BuildInput.props";
        await File.AppendAllTextAsync(TestPathUtils.PathUnder(fixture.Root, ".git", "info", "exclude"),
            "/.gstack/\n/vendor/node_modules/\n");
        await ChangeAsync(fixture, tool, Props("a"));
        await ChangeAsync(fixture, dependency, Props("b"));
        await ChangeAsync(fixture, manual, Props("c"));
        await ChangeAsync(fixture, projectPath, $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><ImportedEvidenceValue /></PropertyGroup>
              <Import Project="../{tool}" />
              <Import Project="../{dependency}" />
              <Import Project="../{manual}" />
            </Project>
            """);
        await GitAsync(fixture.Root, "add", projectPath);
        await GitAsync(fixture.Root, "commit", "-qm", "add tracked SDK project");
        fixture = fixture with { Head = (await GitAsync(fixture.Root, "rev-parse", "HEAD")).Trim() };
        Assert.Equal(projectPath, (await GitAsync(fixture.Root, "ls-files", "--error-unmatch", projectPath)).Trim());
        var rules = (await GitAsync(fixture.Root, "check-ignore", "--verbose", tool, dependency, manual))
            .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains(rules, line => line.EndsWith("/.gstack/\t" + tool, StringComparison.Ordinal));
        Assert.Contains(rules, line => line.EndsWith("/vendor/node_modules/\t" + dependency, StringComparison.Ordinal));
        Assert.Contains(".gitignore:1:TestResults/\t" + manual, rules);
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

        // Each real MSBuild evaluation observes all three imports in order. Flip only one
        // value between passes so a missed path cannot hide behind another changed input.
        await CreateInitialPassAsync(workflow, options);
        Assert.Equal(["abc"], observedValues);
        await ChangeImportAsync(tool, "A", "Abc");
        await ChangeImportAsync(dependency, "B", "ABc");
        await ChangeImportAsync(manual, "C", "ABC");

        static string Props(string value) => $"""
            <Project>
              <PropertyGroup><ImportedEvidenceValue>$(ImportedEvidenceValue){value}</ImportedEvidenceValue></PropertyGroup>
            </Project>
            """;

        async Task ChangeImportAsync(string path, string value, string expected)
        {
            var before = observedValues.Count;
            await ChangeAsync(fixture, path, Props(value));
            await AssertFreshRunAsync(workflow, options, "validation inputs changed.");
            Assert.Equal(expected, Assert.Single(observedValues.Skip(before)));
            await AssertReusedRunAsync(workflow, options);
            Assert.Equal(before + 1, observedValues.Count);
        }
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

        // Two distinct one-byte files must fit exactly, even when their contents are identical.
        // Following an alias twice would exhaust this budget. Deduplicating by digest would fit in one.
        var ignored = await RepositoryGitChanges.ReadIgnoredBuildDirectoriesAsync(fixture.Root, CancellationToken.None);
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        await LocalEvidenceInputFingerprint.CaptureIgnoredFilesAsync(fixture.Root, files, ignored, 2, CancellationToken.None);
        Assert.Equal(files[TestPathUtils.PathUnder(alias, "dependency")],
            files[TestPathUtils.PathUnder(modules, "another-alias", "dependency")]);
        await Assert.ThrowsAnyAsync<IOException>(() => LocalEvidenceInputFingerprint.CaptureIgnoredFilesAsync(
            fixture.Root, new Dictionary<string, string>(), ignored, 1, CancellationToken.None));

        var options = ManagedOptions(fixture, scope: "coverage");
        var workflow = fixture.CreateWorkflow(BuildCompleteFreshProofAsync);
        await CreateInitialPassAsync(workflow, options);

        Directory.Delete(alias);
        Directory.CreateSymbolicLink(alias, second);
        await AssertFreshRunAsync(workflow, options, "validation inputs changed.");
        await AssertReusedRunAsync(workflow, options);

        string CreatePackage(string name)
        {
            var directory = Directory.CreateDirectory(TestPathUtils.PathUnder(modules, ".pnpm", name)).FullName;
            File.WriteAllBytes(TestPathUtils.PathUnder(directory, "dependency"), [1]);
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
        await CreateInitialPassAsync(workflow, options);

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
        await CreateInitialPassAsync(workflow, options);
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
        await CreateInitialPassAsync(workflow, options);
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
    public async Task ManagedPackageOutput_DistinguishesIgnoredOutputsFromGitVisibleProjectInputs(
        bool ignoreCase, string bin, string obj)
    {
        var fixture = await CreateFixtureAsync();
        await GitAsync(fixture.Root, "config", "core.ignorecase", ignoreCase ? "true" : "false");
        await ChangeAsync(fixture, "src/feature.cs", "class Feature { }");

        // Distinct parents keep Bin and BIN independent even on case-insensitive filesystems.
        var tracked = $"tracked/{bin}/Cli/Input.csproj";
        const string untracked = "untracked/BIN/Cli/Input.csproj";
        await ChangeAsync(fixture, tracked, "<Project />");
        await ChangeAsync(fixture, untracked, "<Project />");
        if (ignoreCase)
            await File.AppendAllTextAsync(TestPathUtils.PathUnder(fixture.Root, ".gitignore"), "!untracked/BIN/\n");
        // Commit just the tracked input and ignore rules. Rechecking the same staged patch
        // during every admission would obscure the cost of the ignored-directory inventory.
        await GitAsync(fixture.Root, "add", "-f", "--", tracked, ".gitignore");
        await GitAsync(fixture.Root, "commit", "-qm", "track project below build directory");
        fixture = fixture with { Head = (await GitAsync(fixture.Root, "rev-parse", "HEAD")).Trim() };

        var visible = await GitAsync(fixture.Root, "ls-files", "--cached", "--others", "--exclude-standard", "--",
            tracked, untracked);
        Assert.Contains(tracked, visible, StringComparison.Ordinal);
        Assert.Contains(untracked, visible, StringComparison.Ordinal);
        var original = await LocalEvidenceInputFingerprint.CapturePackageProjectsAsync(fixture.Root, CancellationToken.None);
        Assert.True(original.IsCaptured);

        var options = ManagedOptions(fixture, scope: "packages");
        var workflow = fixture.CreateWorkflow(BuildCompleteFreshProofAsync);
        await CreateInitialPassAsync(workflow, options);

        var binProject = $"src/{bin}/Cli/Generated.csproj";
        var objProject = $"src/{obj}/Cli/Generated.csproj.template";
        await ChangeAsync(fixture, binProject, "<Project />");
        await ChangeAsync(fixture, objProject, "<Project />");
        var ignored = await GitAsync(fixture.Root, "check-ignore", binProject, objProject);
        Assert.Contains(binProject, ignored, StringComparison.Ordinal);
        Assert.Contains(objProject, ignored, StringComparison.Ordinal);
        // Only project bytes change below. Share this inventory for the digest assertions.
        // Each real workflow still asks Git which build directories are ignored.
        var ignoredBuildDirectories = await RepositoryGitChanges.ReadIgnoredBuildDirectoriesAsync(fixture.Root, CancellationToken.None);
        var afterBuild = await LocalEvidenceInputFingerprint.CapturePackageProjectsAsync(
            fixture.Root, CancellationToken.None, ignoredBuildDirectories);
        Assert.True(afterBuild.IsCaptured);
        Assert.Equal(original.Digest, afterBuild.Digest);
        await AssertReusedRunAsync(workflow, options);

        // Leave the tracked edit until last so only that transition needs a worktree diff.
        foreach (var project in new[] { untracked, tracked })
        {
            await ChangeAsync(fixture, project, "<Project><ItemGroup /></Project>");
            var changed = await LocalEvidenceInputFingerprint.CapturePackageProjectsAsync(
                fixture.Root, CancellationToken.None, ignoredBuildDirectories);
            Assert.True(changed.IsCaptured);
            Assert.NotEqual(original.Digest, changed.Digest);
            await AssertFreshRunAsync(workflow, options, "validation inputs changed.");
            await AssertReusedRunAsync(workflow, options);
            original = changed;
        }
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

        await CreateInitialPassAsync(workflow, options);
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

    [Fact]
    public async Task ManagedOutput_UnixFifoInRetainedProofFallsBackFreshWithoutBlockingAndThenReuses()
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
        await CreateInitialPassAsync(workflow, options);
        Assert.Equal(1, producerRuns);

        var receipt = TestPathUtils.PathUnder(fixture.Root, ".git", "appsurface-local-evidence", "latest-pass.json");
        var archive = TestPathUtils.PathUnder(fixture.Root, "TestResults", "repository-evidence", "local", "latest.zip");
        // A successful repair and reuse leaves a real, verified pair for the next replacement.
        await ReplaceAndRepairAsync("receipt", receipt, 2);
        await ReplaceAndRepairAsync("archive", archive, 3);

        async Task ReplaceAndRepairAsync(string fifoTarget, string target, int expectedRuns)
        {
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
            Assert.Equal(expectedRuns, producerRuns);
            Assert.True(new FileInfo(receipt).Length > 0);
            Assert.NotNull(ReadArchive(Path.GetDirectoryName(archive)!, "latest.zip", "proof/evidence-manifest.json"));

            await AssertReusedRunAsync(workflow, options);
            Assert.Equal(expectedRuns, producerRuns);
        }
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

        await CreateInitialPassAsync(workflow, options);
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

    [Fact]
    public async Task ManagedOutput_RevalidatesEachChangeToSourceIgnoredInputAndPolicy()
    {
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "src/feature.cs", "class Feature { }");
        var options = ManagedOptions(fixture, scope: "coverage");
        var runs = 0;
        var workflow = fixture.CreateWorkflow((runOptions, token, _) =>
        {
            runs++;
            return BuildCompleteProofAsync(runOptions, token);
        });

        // Change one input at a time. A hit on the preceding pass proves that the next miss
        // cannot be explained by an unusable receipt left behind by an earlier step.
        await VerifyInitialReuseAsync(workflow, options);
        Assert.Equal(1, runs);
        await ChangeAsync(fixture, "src/feature.cs", "class Feature { int Updated; }");
        await VerifyReplacementAsync(2);

        await File.AppendAllTextAsync(TestPathUtils.PathUnder(fixture.Root, ".git", "info", "exclude"), "\nlocal.props\n");
        await ChangeAsync(fixture, "local.props", "<Project />");
        await VerifyReplacementAsync(3);

        await File.AppendAllTextAsync(options.Policy!, "\n");
        await AssertFreshRunAsync(workflow, options, "validation inputs changed.");
        Assert.Equal(4, runs);

        async Task VerifyReplacementAsync(int expectedRuns)
        {
            await AssertFreshRunAsync(workflow, options, "validation inputs changed.");
            Assert.Equal(expectedRuns, runs);
            await AssertReusedRunAsync(workflow, options);
            Assert.Equal(expectedRuns, runs);
        }
    }

    [Fact]
    public async Task ManagedOutput_RepairsACorruptArchiveAndThenAMissingReceipt()
    {
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "src/feature.cs", "class Feature { }");
        var options = ManagedOptions(fixture, scope: "coverage");
        var runs = 0;
        var workflow = fixture.CreateWorkflow((runOptions, token, _) =>
        {
            runs++;
            return BuildCompleteProofAsync(runOptions, token);
        });

        await VerifyInitialReuseAsync(workflow, options);
        Assert.Equal(1, runs);
        var archive = TestPathUtils.PathUnder(fixture.Root, "TestResults", "repository-evidence", "local", "latest.zip");
        await File.AppendAllTextAsync(archive, "unexpected archive bytes");
        await AssertFreshRunAsync(workflow, options, "the retained proof or its receipt is unusable.");
        await AssertReusedRunAsync(workflow, options);
        Assert.Equal(2, runs);

        File.Delete(TestPathUtils.PathUnder(fixture.Root, ".git", "appsurface-local-evidence", "latest-pass.json"));
        await AssertFreshRunAsync(workflow, options, "no retained pass was found.");
        Assert.Equal(3, runs);
    }

    [Fact]
    public async Task ManagedOutput_RevalidatesWhenComparisonEnvironmentOrScopeChanges()
    {
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "src/feature.cs", "class Feature { }");
        await GitAsync(fixture.Root, "branch", "comparison");
        var options = ManagedOptions(fixture, scope: "coverage") with { Base = "comparison" };
        var runs = 0;
        var workflow = fixture.CreateWorkflow((runOptions, token, _) =>
        {
            runs++;
            return BuildCompleteProofAsync(runOptions, token);
        });
        await VerifyInitialReuseAsync(workflow, options);
        Assert.Equal(1, runs);

        // Move the comparison without changing HEAD, source bytes or the merge base.
        await GitAsync(fixture.Root, "update-ref", "refs/heads/comparison", repositoryTemplate.ComparisonTip, fixture.Head);
        await AssertFreshRunAsync(workflow, options, "validation inputs changed.");
        await AssertReusedRunAsync(workflow, options);
        Assert.Equal(2, runs);

        const string environmentName = "APPSURFACE_TEST_LOCAL_EVIDENCE_INPUT";
        var previous = Environment.GetEnvironmentVariable(environmentName);
        try
        {
            Environment.SetEnvironmentVariable(environmentName, previous + "-changed");
            await AssertFreshRunAsync(workflow, options, "validation inputs changed.");
            await AssertReusedRunAsync(workflow, options);
            Assert.Equal(3, runs);

            await AssertFreshRunAsync(workflow, options with { Scope = "all" }, "validation inputs changed.");
            Assert.Equal(4, runs);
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
    public async Task ManagedOutput_IgnoredPackageProjectsIndividuallyInvalidateAndThenReusePackagePass()
    {
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "src/feature.cs", "class Feature { }");
        await ChangeAsync(fixture, "vendor/README.md", "Parent of the ignored dependency directory.");
        var exclude = TestPathUtils.PathUnder(fixture.Root, ".git", "info", "exclude");
        foreach (var directory in new[] { ".gstack", "vendor/node_modules", "TestResults" })
        {
            await File.AppendAllTextAsync(exclude, $"/{directory}/\n");
            await ChangeAsync(fixture, $"{directory}/notes.txt", "Non-project content.");
        }

        var options = ManagedOptions(fixture, scope: "packages");
        var producerRuns = 0;
        var workflow = fixture.CreateWorkflow(async (runOptions, token, _) =>
        {
            producerRuns++;
            var plan = EvidenceCanonicalJson.Deserialize<EvidencePlan>(await File.ReadAllBytesAsync(runOptions.Plan!, token));
            Assert.Equal("package-checks", Assert.Single(plan.Profile.Producers).Id);
            return await BuildCompleteProofAsync(runOptions, token);
        });
        await CreateInitialPassAsync(workflow, options);
        Assert.Equal(1, producerRuns);

        var retained = TestPathUtils.PathUnder(fixture.Root, "TestResults", "repository-evidence", "local");
        var previousSourceState = ReadArchive(retained, "latest.zip", "source-state.json");
        Assert.NotNull(previousSourceState);
        // Each successful edit supplies the baseline for the next addition. Keep the original
        // Git source state constant so the package inventory alone must invalidate each pass.
        await AddAndEditAsync(".gstack", "unpacked/Cli/Archived.csproj");
        await AddAndEditAsync("vendor/node_modules", "ignored/Cli/Archived.csproj.template");
        await AddAndEditAsync("TestResults", "extracted/UnpackedLibrary.csproj");
        await AddAndEditAsync("TestResults", "repository-evidence/local/unpacked/Cli/Archived.csproj");

        async Task AddAndEditAsync(string directory, string file)
        {
            var before = producerRuns;
            var projectPath = $"{directory}/{file}";
            await ChangeAsync(fixture, projectPath, """<Project Sdk="Microsoft.NET.Sdk" />""");
            var ignored = (await GitAsync(fixture.Root, "ls-files", "--others", "--ignored", "--exclude-standard", "--directory"))
                .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            Assert.Contains(directory + "/", ignored);
            Assert.DoesNotContain(projectPath, ignored);

            await AssertFreshRunAsync(workflow, options, "validation inputs changed.");
            Assert.Equal(before + 1, producerRuns);
            Assert.Equal(previousSourceState, ReadArchive(retained, "latest.zip", "source-state.json"));
            await AssertReusedRunAsync(workflow, options);
            Assert.Equal(before + 1, producerRuns);

            await ChangeAsync(fixture, projectPath, """
                <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><Version>2</Version></PropertyGroup></Project>
                """);
            await AssertFreshRunAsync(workflow, options, "validation inputs changed.");
            Assert.Equal(before + 2, producerRuns);
            Assert.Equal(previousSourceState, ReadArchive(retained, "latest.zip", "source-state.json"));
        }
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
        await CreateInitialPassAsync(workflow, options);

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
            await CreateInitialPassAsync(workflow, options);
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
        await CreateInitialPassAsync(workflow, options);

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
        await CreateInitialPassAsync(workflow, options);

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

    [Theory]
    [InlineData("changed-paths.json")]
    [InlineData("source-state.json")]
    [InlineData("evidence-summary.md")]
    public async Task LocalPlan_PreservesFilesAddedAfterTheOutputClaim(string name)
    {
        var fixture = await CreateFixtureAsync();
        var options = Options(fixture, planOnly: true);
        var file = TestPathUtils.PathUnder(options.Output!, name);
        var workflow = new LocalEvidenceWorkflow();

        await Assert.ThrowsAnyAsync<IOException>(() => CaptureConsoleOutputAsync(
            () => workflow.RunAsync(options, CancellationToken.None), line =>
            {
                if (line == "Local evidence output: " + options.Output)
                    File.WriteAllText(file, "caller data");
            }));

        Assert.Equal("caller data", await File.ReadAllTextAsync(file));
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

    [Fact]
    public async Task ManagedOutput_RejectsChangedReplayInputsBeforeReplacingProof()
    {
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "src/feature.cs", "class Feature { }");
        var options = ManagedOptions(fixture, scope: "coverage");
        var retained = TestPathUtils.PathUnder(fixture.Root, "TestResults", "repository-evidence", "local");
        var proof = TestPathUtils.PathUnder(retained, "latest.zip");
        await CreateInitialPassAsync(fixture.CreateWorkflow(BuildCompleteFreshProofAsync), options);
        var prior = await File.ReadAllBytesAsync(proof);

        // Fresh execution creates new scratch inputs each time. The successful archive must
        // survive every failure byte for byte, while the failure archive must name this fault.
        foreach (var name in new[] { "local-policy.json", "source-state.json" })
        {
            await RejectAsync(name, remove: false);
            await RejectAsync(name, remove: true);
        }

        async Task RejectAsync(string inputName, bool remove)
        {
            var workflow = fixture.CreateWorkflow(async (runOptions, token, _) =>
            {
                var result = await BuildCompleteProofAsync(runOptions, token);
                var input = TestPathUtils.PathUnder(Path.GetDirectoryName(runOptions.Policy!)!, inputName);
                if (remove)
                    File.Delete(input);
                else
                {
                    var bytes = await File.ReadAllBytesAsync(input, token);
                    bytes[0] = (byte)'[';
                    await File.WriteAllBytesAsync(input, bytes, token);
                }
                return result;
            });
            var successAnnounced = false;
            var failure = await Assert.ThrowsAsync<InvalidDataException>(() =>
                CaptureConsoleOutputAsync(() => workflow.RunAsync(options with { Fresh = true }, CancellationToken.None), line =>
                    successAnnounced |= line?.StartsWith("Local evidence gate passed:", StringComparison.Ordinal) == true));

            Assert.False(successAnnounced, "The workflow announced success before reporting the archive failure.");
            Assert.Equal(remove
                ? $"Local evidence archive is missing the verified bytes for {inputName}"
                : $"Local evidence archive digest mismatch for {inputName}", failure.Message);
            Assert.Equal(prior, await File.ReadAllBytesAsync(proof));
            Assert.Contains(failure.Message, ReadArchive(retained, "latest-failure.zip", "run-status.txt"));
            Assert.Null(ReadArchive(retained, "latest-failure.zip", "proof/evidence-manifest.json"));
        }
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
        var linked = new Fixture(TestPathUtils.PathUnder(_root, "linked"), fixture.Head, fixture.NuGetConfigPath, fixture.SharedSdkProbe);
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
    public async Task ProducerQueue_AllowsManagedAndExplicitProducersToOverlapWithSeparateCaches()
    {
        var first = await CreateFixtureAsync();
        var second = await CreateFixtureAsync();
        var third = await CreateFixtureAsync();
        await ChangeAsync(first, "src/change.cs", "class First { }");
        await ChangeAsync(second, "src/change.cs", "class Second { }");
        await ChangeAsync(third, "src/change.cs", "class Third { }");
        var requests = new[]
        {
            ManagedOptions(first, scope: "coverage"),
            ManagedOptions(second, scope: "coverage"),
            Options(third, scope: "coverage"),
        };
        var entered = Enumerable.Range(0, requests.Length)
            .Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var caches = new string?[requests.Length];
        var fixtures = new[] { first, second, third };
        var runs = fixtures.Select((fixture, index) => fixture.CreateWorkflow(async (run, token, execution) =>
        {
            caches[index] = execution.ManagedRun.PackageRestoreCache;
            Assert.True(File.Exists(TestPathUtils.PathUnder(fixture.Root, ".git", "appsurface-local-evidence", "run.pending-cleanup")));
            await execution.VerifySourceAsync(token);
            entered[index].TrySetResult();
            await release.Task.WaitAsync(token);
            return await BuildCompleteProofAsync(run, token);
        }).RunAsync(requests[index], deadline.Token)).ToArray();
        try
        {
            var allEntered = Task.WhenAll(entered.Select(signal => signal.Task));
            var firstFinished = Task.WhenAny(runs);
            if (await Task.WhenAny(allEntered, firstFinished).WaitAsync(deadline.Token) == firstFinished)
            {
                await await firstFinished;
                throw new Xunit.Sdk.XunitException("A producer completed before all producers entered.");
            }
            await allEntered;
            Assert.Equal(TestPathUtils.PathUnder(first.Root, "TestResults", "repository-evidence", "local", ".scratch", "package-restore"), caches[0]);
            Assert.Equal(TestPathUtils.PathUnder(second.Root, "TestResults", "repository-evidence", "local", ".scratch", "package-restore"), caches[1]);
            Assert.NotEqual(caches[0], caches[1]);
            Assert.Null(caches[2]);
        }
        finally
        {
            release.TrySetResult();
            var results = await Task.WhenAll(runs).WaitAsync(TimeSpan.FromSeconds(30));
            Assert.All(results, result => Assert.Equal(0, result));
        }
    }

    [Fact]
    public async Task ProducerQueue_WaitingCancellationPreservesProofAndAllowsPlansAndReuse()
    {
        var fixture = await CreateFixtureAsync();
        var empty = await CreateFixtureAsync();
        var bypass = await CreateFixtureAsync();
        await ChangeAsync(fixture, "src/change.cs", "class Change { }");
        await ChangeAsync(bypass, "src/change.cs", "class Bypass { }");
        var options = ManagedOptions(fixture, scope: "coverage");
        var workflow = fixture.CreateWorkflow(BuildCompleteFreshProofAsync);
        var bypassOptions = ManagedOptions(bypass, scope: "coverage");
        var bypassWorkflow = bypass.CreateWorkflow(BuildCompleteFreshProofAsync);
        // Exercise the bypass hit while both slots are occupied. The cancelled run below
        // must leave the other freshly verified archive and its receipt byte-for-byte intact.
        await CreateInitialPassAsync(workflow, options);
        await CreateInitialPassAsync(bypassWorkflow, bypassOptions);

        var control = TestPathUtils.PathUnder(fixture.Root, ".git", "appsurface-local-evidence");
        var results = TestPathUtils.PathUnder(fixture.Root, "TestResults", "repository-evidence", "local");
        var archive = TestPathUtils.PathUnder(results, "latest.zip");
        var receipt = TestPathUtils.PathUnder(control, "latest-pass.json");
        var failure = TestPathUtils.PathUnder(results, "latest-failure.zip");
        var cache = TestPathUtils.PathUnder(results, ".scratch", "package-restore");
        var marker = TestPathUtils.PathUnder(control, "run.pending-cleanup");
        var revoked = TestPathUtils.PathUnder(control, "latest-pass.revoked");
        Directory.CreateDirectory(cache);
        var package = TestPathUtils.PathUnder(cache, "isolated.nupkg");
        await File.WriteAllTextAsync(package, "warm restore");
        await File.WriteAllTextAsync(failure, "prior diagnostics");
        var proofBytes = await File.ReadAllBytesAsync(archive);
        var receiptBytes = await File.ReadAllBytesAsync(receipt);
        var failureBytes = await File.ReadAllBytesAsync(failure);
        var packageBytes = await File.ReadAllBytesAsync(package);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var slots = await FillProducerSlotsAsync(options.ProducerGateName, deadline.Token);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = CaptureConsoleOutputAsync(
            () => workflow.RunAsync(options with { Fresh = true }, cancellation.Token),
            line => SignalWait(line, waiting));
        try
        {
            await WaitForQueueAsync(waiting.Task, pending, deadline.Token);
            Assert.False(File.Exists(marker));
            await Assert.ThrowsAsync<IOException>(() => workflow.RunAsync(options, deadline.Token));
            Assert.Equal(0, await bypassWorkflow.RunAsync(bypassOptions with { PlanOnly = true }, deadline.Token));
            var reused = await CaptureConsoleOutputAsync(() => bypassWorkflow.RunAsync(bypassOptions, deadline.Token));
            AssertSuccessfulRunOutput(reused, "Local evidence gate reused the verified pass");
            Assert.Equal(0, await empty.CreateWorkflow(BuildCompleteFreshProofAsync)
                .RunAsync(ManagedOptions(empty), deadline.Token));
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        }
        finally
        {
            cancellation.Cancel();
            try { await ObserveCancelledRunAsync(pending, cancellation.Token); }
            finally { foreach (var slot in slots) slot.Dispose(); }
        }
        Assert.Equal(proofBytes, await File.ReadAllBytesAsync(archive));
        Assert.Equal(receiptBytes, await File.ReadAllBytesAsync(receipt));
        Assert.Equal(failureBytes, await File.ReadAllBytesAsync(failure));
        Assert.Equal(packageBytes, await File.ReadAllBytesAsync(package));
        Assert.False(File.Exists(marker));
        Assert.False(File.Exists(revoked));
        await AssertFreshRunAsync(workflow, options with { Fresh = true });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProducerQueue_ReleasesAfterCancelledOrFailedExecution(bool managed)
    {
        var fixture = await CreateFixtureAsync();
        await ChangeAsync(fixture, "src/change.cs", "class Change { }");
        var options = managed ? ManagedOptions(fixture, scope: "coverage") : Options(fixture, scope: "coverage");
        var workflow = fixture.CreateWorkflow(async (_, _, _) =>
        {
            await Task.Yield();
            if (managed) throw new OperationCanceledException();
            throw new InvalidOperationException("startup failed");
        });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        if (managed)
            await Assert.ThrowsAsync<OperationCanceledException>(() => workflow.RunAsync(options, deadline.Token));
        else
            await Assert.ThrowsAsync<InvalidOperationException>(() => workflow.RunAsync(options, deadline.Token));
        var slots = await FillProducerSlotsAsync(options.ProducerGateName, deadline.Token);
        foreach (var slot in slots) slot.Dispose();
    }

    [Fact]
    public void ProducerQueue_UsesStablePlatformDirectoryAndPrivateTestPaths()
    {
        var request = new LocalEvidenceRequest(false);
        var parent = OperatingSystem.IsWindows() ? Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)
            : OperatingSystem.IsMacOS() ? "/Users/Shared" : "/var/tmp";
        Assert.Equal(TestPathUtils.PathUnder(parent, "ForgeTrust.AppSurface.LocalEvidence"), request.ProducerGateName);
        Assert.Equal(request.ProducerGateName, new LocalEvidenceRequest(false) { Output = _root }.ProducerGateName);
        var privateRequest = ManagedOptions(new Fixture(_root, "", "", repositoryTemplate.ProbeSdkAsync));
        Assert.Equal(TestPathUtils.PathUnder(_root, "producer-queue"), privateRequest.ProducerGateName);
        Assert.NotEqual(request.ProducerGateName, privateRequest.ProducerGateName);
    }

    private const string ComparisonRef = "refs/heads/evidence-base";

    [Fact]
    public async Task ProducerQueue_FetchDuringProductionPreservesPinnedProofWithoutReusingItForTheNewTip()
    {
        var fixture = await CreateFixtureAsync();
        await GitAsync(fixture.Root, "update-ref", ComparisonRef, fixture.Head);
        await ChangeAsync(fixture, "src/change.cs", "class Change { }");
        var options = ManagedOptions(fixture, scope: "coverage") with { Base = ComparisonRef };
        var workflow = fixture.CreateWorkflow(async (run, token, execution) =>
        {
            await GitAsync(fixture.Root, "update-ref", ComparisonRef, repositoryTemplate.ComparisonTip, fixture.Head);
            await execution.VerifySourceAsync(token);
            return await BuildCompleteProofAsync(run, token);
        });

        await AssertFreshRunAsync(workflow, options);
        var retained = TestPathUtils.PathUnder(fixture.Root, "TestResults", "repository-evidence", "local");
        var proof = ReadArchive(retained, "latest.zip", "proof/evidence-manifest.json");
        Assert.NotNull(proof);
        Assert.Equal(EvidenceClaimKind.TargetedComplete,
            EvidenceCanonicalJson.Deserialize<EvidenceManifest>(System.Text.Encoding.UTF8.GetBytes(proof)).ClaimKind);
        Assert.False(File.Exists(TestPathUtils.PathUnder(fixture.Root, ".git", "appsurface-local-evidence", "latest-pass.json")));
        await VerifyInitialReuseAsync(fixture.CreateWorkflow(BuildCompleteFreshProofAsync), options);
    }

    [Theory]
    [InlineData("source")]
    [InlineData("marker")]
    [InlineData("base")]
    [InlineData("explicit-plan")]
    public async Task ProducerQueue_RefusesDriftOrForeignMarkerBeforeLaunching(string change)
    {
        var fixture = await CreateFixtureAsync();
        var foreignMarker = change == "marker";
        if (change == "base")
            await GitAsync(fixture.Root, "update-ref", ComparisonRef, fixture.Head);
        await ChangeAsync(fixture, "src/change.cs", "class Change { }");
        var options = ManagedOptions(fixture, scope: "coverage");
        if (change == "base") options = options with { Base = ComparisonRef };
        var initial = fixture.CreateWorkflow(BuildCompleteFreshProofAsync);
        // The waiter forces a fresh run. Its only baseline is the verified archive and receipt.
        await CreateInitialPassAsync(initial, options);
        if (change == "explicit-plan") options = Options(fixture, scope: "coverage");
        var control = TestPathUtils.PathUnder(fixture.Root, ".git", "appsurface-local-evidence");
        var marker = TestPathUtils.PathUnder(control, "run.pending-cleanup");
        var receipt = TestPathUtils.PathUnder(control, "latest-pass.json");
        var archive = TestPathUtils.PathUnder(fixture.Root, "TestResults", "repository-evidence", "local", "latest.zip");
        var receiptBytes = await File.ReadAllBytesAsync(receipt);
        var archiveBytes = await File.ReadAllBytesAsync(archive);
        var launched = false;
        var workflow = fixture.CreateWorkflow((_, _, _) =>
        {
            launched = true;
            throw new Xunit.Sdk.XunitException("Changed inputs or a foreign marker must prevent producer launch.");
        });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var slots = await FillProducerSlotsAsync(options.ProducerGateName, deadline.Token);
        var releasedFirst = false;
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = CaptureConsoleOutputAsync(
            () => workflow.RunAsync(options with { Fresh = true }, deadline.Token),
            line => SignalWait(line, waiting));
        try
        {
            await WaitForQueueAsync(waiting.Task, pending, deadline.Token);
            Assert.False(File.Exists(marker));
            if (foreignMarker)
                await File.WriteAllTextAsync(marker, "foreign marker", deadline.Token);
            else if (options.Output is { } output)
                await File.WriteAllTextAsync(TestPathUtils.PathUnder(output, "plan", "evidence-plan.json"), "caller edit", deadline.Token);
            else if (change == "base")
                await GitAsync(fixture.Root, "update-ref", ComparisonRef, repositoryTemplate.ComparisonTip, fixture.Head);
            else
                await ChangeAsync(fixture, "src/change.cs", "class Change { int Updated; }");

            slots[0].Dispose();
            releasedFirst = true;
            var failure = await Record.ExceptionAsync(async () => { await pending.WaitAsync(deadline.Token); });
            Assert.True(failure is IOException or InvalidOperationException, failure?.ToString() ?? "The run unexpectedly succeeded.");
            Assert.False(launched);
            if (options.Output is { } explicitOutput)
            {
                Assert.Equal("caller edit", await File.ReadAllTextAsync(
                    TestPathUtils.PathUnder(explicitOutput, "plan", "evidence-plan.json"), deadline.Token));
                Assert.False(Directory.Exists(TestPathUtils.PathUnder(explicitOutput, "proof")));
            }
            if (foreignMarker)
                Assert.Equal("foreign marker", await File.ReadAllTextAsync(marker, deadline.Token));
            else
            {
                Assert.Contains("changed", failure!.Message, StringComparison.OrdinalIgnoreCase);
                Assert.False(File.Exists(marker));
            }
            Assert.Equal(receiptBytes, await File.ReadAllBytesAsync(receipt, deadline.Token));
            Assert.Equal(archiveBytes, await File.ReadAllBytesAsync(archive, deadline.Token));
        }
        finally
        {
            deadline.Cancel();
            try
            {
                if (!pending.IsCompleted)
                    await ObserveCancelledRunAsync(pending, deadline.Token);
            }
            finally
            {
                // A reservation is disposed only once.
                if (!releasedFirst) slots[0].Dispose();
                foreach (var slot in slots.Skip(1)) slot.Dispose();
            }
        }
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
            await release.Task.WaitAsync(TimeSpan.FromSeconds(60), token);
            return await BuildCompleteProofAsync(runOptions, token);
        });

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var active = workflow.RunAsync(options, deadline.Token);
        try
        {
            await started.Task.WaitAsync(deadline.Token);
            await Assert.ThrowsAsync<IOException>(() => workflow.RunAsync(options, deadline.Token));
            var explicitPlan = Options(fixture, planOnly: true);
            await Assert.ThrowsAsync<IOException>(() => workflow.RunAsync(explicitPlan, deadline.Token));
            Assert.False(Directory.Exists(explicitPlan.Output!));
        }
        finally
        {
            release.TrySetResult();
            Assert.Equal(0, await active.WaitAsync(TimeSpan.FromSeconds(30)));
        }
    }

    /// <summary>Occupies every slot in this test's private queue until the caller disposes the reservations.</summary>
    private async Task<List<LocalEvidenceProducerGate.Reservation>> FillProducerSlotsAsync(string name, CancellationToken token)
    {
        var slots = new List<LocalEvidenceProducerGate.Reservation>();
        try
        {
            for (var i = 0; i < LocalEvidenceProducerGate.Capacity; i++)
                slots.Add(await LocalEvidenceProducerGate.AcquireAsync(name, [_root], token, _ => long.MaxValue, report: _ => { }));
            return slots;
        }
        catch
        {
            foreach (var slot in slots) slot.Dispose();
            throw;
        }
    }

    private static void SignalWait(string? line, TaskCompletionSource waiting)
    {
        if (line?.StartsWith("Waiting for local validation ticket ", StringComparison.Ordinal) == true)
            waiting.TrySetResult();
    }

    private static async Task WaitForQueueAsync(Task waiting, Task pending, CancellationToken token)
    {
        if (await Task.WhenAny(waiting, pending).WaitAsync(token) == pending)
        {
            await pending;
            throw new Xunit.Sdk.XunitException("The workflow completed before reporting a queue wait.");
        }

        await waiting;
    }

    private async Task ObserveCancelledRunAsync(Task pending, CancellationToken token)
    {
        try { await pending.WaitAsync(TimeSpan.FromSeconds(30)); }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            testOutput.WriteLine("The queued run observed cancellation during test cleanup.");
        }
    }

    private async Task VerifyInitialReuseAsync(LocalEvidenceWorkflow workflow, LocalEvidenceRequest options)
    {
        await AssertFreshRunAsync(workflow, options, "no retained pass was found.");
        await AssertReusedRunAsync(workflow, options);
    }

    private async Task CreateInitialPassAsync(LocalEvidenceWorkflow workflow, LocalEvidenceRequest options)
    {
        await AssertFreshRunAsync(workflow, options, "no retained pass was found.");
        var repository = options.Repository ?? throw new InvalidOperationException("Managed evidence repository was not initialized.");
        Assert.True(File.Exists(TestPathUtils.PathUnder(repository,
            "TestResults", "repository-evidence", "local", "latest.zip")));
        Assert.True(File.Exists(TestPathUtils.PathUnder(repository,
            ".git", "appsurface-local-evidence", "latest-pass.json")));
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

    private async Task<Fixture> CreateFixtureAsync(string? parent = null)
    {
        var root = TestPathUtils.PathUnder(parent ?? _root, Guid.NewGuid().ToString("N"));
        // Copy the full repository so each case keeps a private, remote-free Git state.
        TestGitCommandRunner.CopyFixtureRepository(repositoryTemplate.Root, root);
        var nuGetConfigPath = TestPathUtils.PathUnder(root, ".git", "fixture-nuget.config");
        await File.WriteAllTextAsync(nuGetConfigPath, "<configuration />");
        return new Fixture(root, repositoryTemplate.Head, nuGetConfigPath, repositoryTemplate.ProbeSdkAsync);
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

    private static Task ChangeAsync(Fixture fixture, string relativePath, string content) =>
        fixture.ChangeAsync(relativePath, content);

    private LocalEvidenceRequest Options(Fixture fixture, bool planOnly = false, string scope = "all")
    {
        _lastOutput = TestPathUtils.PathUnder(_root, "output", Guid.NewGuid().ToString("N"));
        return ManagedOptions(fixture, planOnly, scope) with { Output = _lastOutput };
    }

    private LocalEvidenceRequest ManagedOptions(Fixture fixture, bool planOnly = false, string scope = "all") =>
        new(planOnly)
        {
            // Each test owns a private queue on every platform, including Windows.
            ProducerGateName = TestPathUtils.PathUnder(_root, "producer-queue"),
            ReadAvailableBytes = _ => long.MaxValue,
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

    private sealed record Fixture(
        string Root,
        string Head,
        string NuGetConfigPath,
        Func<EvidenceCommandRequest, CancellationToken, Task<EvidenceCommandResult>> SharedSdkProbe)
        : LocalEvidenceTestRepository(Root, Head)
    {
        /// <summary>Uses one real SDK report for a fixed-host workflow and a fixture-local NuGet inventory.</summary>
        /// <remarks>Tests that change SDK selection or intercept a probe must request every read.
        /// Binary hashes, configuration, environment and source observations still run each time.</remarks>
        internal LocalEvidenceWorkflow CreateWorkflow(
            Func<RepositoryEvidenceRequest, CancellationToken, RepositoryEvidenceWorkflow.LocalExecutionContext, Task<EvidenceManifest>> workflow,
            Func<EvidenceCommandRequest, CancellationToken, Task<EvidenceCommandResult>>? evaluate = null,
            bool probeEverySdkRead = false)
        {
            return new(workflow: workflow, probeCommand: (request, token) =>
                probeEverySdkRead && request.Arguments is ["--info"]
                    ? new EvidenceCommandRunner().RunAsync(request, token)
                    : ProbeAsync(request, token, evaluate));
        }

        /// <summary>Uses the template SDK identity when eligible and models solution and MSBuild responses.</summary>
        internal Task<EvidenceCommandResult> ProbeAsync(EvidenceCommandRequest request, CancellationToken token,
            Func<EvidenceCommandRequest, CancellationToken, Task<EvidenceCommandResult>>? evaluate = null)
        {
            return request.Arguments switch
            {
                ["--info"] => SharedSdkProbe(request, token),
                ["nuget", "config", "paths"] => Task.FromResult(new EvidenceCommandResult(0, NuGetConfigPath + "\n", string.Empty, 0)),
                ["sln", _, "list"] => Task.FromResult(Evaluate(request)),
                ["msbuild", ..] => evaluate is null ? Task.FromResult(Evaluate(request)) : evaluate(request, token),
                _ => throw new Xunit.Sdk.XunitException($"Unexpected local evidence probe arguments ({string.Join(" ", request.Arguments)})."),
            };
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

    /// <summary>Commits the SDK, solution and policy once. Each case copies the private Git state.</summary>
    public sealed class RepositoryTemplate : IAsyncLifetime
    {
        private string? _root;
        private readonly Dictionary<string, EvidenceCommandResult> _sdkReports = new(StringComparer.Ordinal);
        private readonly SemaphoreSlim _sdkProbeLock = new(1, 1);
        private readonly string _initialEnvironment = EnvironmentDigest();
        private readonly string _initialHost = DotnetHost.Resolve(null);
        private byte[]? _sdkPin;

        /// <summary>Read-only baseline for fixture copies. Tests never run in this directory.</summary>
        internal string Root => _root ?? throw new InvalidOperationException("Repository template was not initialized.");
        /// <summary>Commit shared by the copies before each case changes its local inputs.</summary>
        internal string Head { get; private set; } = string.Empty;

        /// <summary>Child of the baseline with the same tree, copied as a Git object without moving any ref.</summary>
        /// <remarks>Advance a comparison in a private copy with update-ref. HEAD and the merge base stay fixed.</remarks>
        internal string ComparisonTip { get; private set; } = string.Empty;

        /// <summary>Shares a successful SDK identity report across unchanged copies of the template's SDK pin.</summary>
        /// <remarks>Only the parsed toolchain identity is consumed. The reported global.json path belongs to the
        /// first copy. Every capture still hashes SDK binaries and rereads source, Git and environment state.
        /// A missing or edited pin, different host or environment, or live budget requires a fresh command.</remarks>
        internal async Task<EvidenceCommandResult> ProbeSdkAsync(EvidenceCommandRequest request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var runner = new EvidenceCommandRunner();
            if (request.Arguments is not ["--info"] || request.CheckBudget is not null ||
                request.FileName != _initialHost || EnvironmentDigest() != _initialEnvironment ||
                !HasTemplatePin(request.WorkingDirectory))
                return await runner.RunAsync(request, token);

            var key = System.Security.Cryptography.SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
            {
                request.FileName,
                request.Arguments,
                request.Timeout,
                request.MaximumOutputBytes,
                Environment = request.Environment.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray(),
            }));
            var digest = Convert.ToHexString(key);
            await _sdkProbeLock.WaitAsync(token);
            try
            {
                token.ThrowIfCancellationRequested();
                if (_sdkReports.TryGetValue(digest, out var cached)) return cached;

                var report = await runner.RunAsync(request, token);
                token.ThrowIfCancellationRequested();
                if (report.ExitCode == 0 && !report.OutputTruncated && string.IsNullOrWhiteSpace(report.StandardError) &&
                    DotnetToolchainReport.ReadIdentity(report.StandardOutput) is not null)
                    _sdkReports[digest] = report;
                return report;
            }
            finally
            {
                _sdkProbeLock.Release();
            }
        }

        private bool HasTemplatePin(string directory)
        {
            var pin = new FileInfo(TestPathUtils.PathUnder(directory, "global.json"));
            return _sdkPin is not null && pin.Exists && !pin.Attributes.HasFlag(FileAttributes.ReparsePoint)
                && pin.Length == _sdkPin.Length && File.ReadAllBytes(pin.FullName).AsSpan().SequenceEqual(_sdkPin);
        }

        private static string EnvironmentDigest()
        {
            var environment = System.Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
                .OrderBy(entry => (string)entry.Key, StringComparer.Ordinal)
                .Select(entry => new KeyValuePair<string, string>((string)entry.Key, (string)entry.Value!)).ToArray();
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(environment)));
        }

        public async Task InitializeAsync()
        {
            var root = Directory.CreateTempSubdirectory("local-evidence-workflow-template-").FullName;
            _root = root;
            try
            {
                var repository = await LocalEvidenceTestRepository.CreateAsync(root, () =>
                {
                    var policy = TestPathUtils.PathUnder(root, ".github", "evidence.policy.json");
                    Directory.CreateDirectory(Path.GetDirectoryName(policy)!);
                    var checkout = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
                    File.Copy(TestPathUtils.PathUnder(checkout, ".github", "evidence.policy.json"), policy);
                });
                Head = repository.Head;
                ComparisonTip = (await GitAsync(root, "commit-tree", "HEAD^{tree}", "-p", Head, "-m", "new comparison tip")).Trim();
                // Relative SDK search paths could select different installations in identical copies.
                var pin = await File.ReadAllBytesAsync(TestPathUtils.PathUnder(root, "global.json"));
                using var configuration = JsonDocument.Parse(pin);
                if (configuration.RootElement.GetProperty("sdk").EnumerateObject().All(
                    option => option.Name is "version" or "rollForward" or "allowPrerelease"))
                    _sdkPin = pin;
            }
            catch
            {
                NativeEvidenceTestDirectory.Delete(root);
                _root = null;
                throw;
            }
        }

        public Task DisposeAsync()
        {
            if (_root is not null) NativeEvidenceTestDirectory.Delete(_root);
            return Task.CompletedTask;
        }
    }
}
