using System.IO.Compression;
using System.Text.Json;
using ForgeTrust.AppSurface.Evidence.Aspire;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Planner;
using ForgeTrust.AppSurface.Evidence.Validation;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Aspire.Tests;

/// <summary>Serializes candidate packaging that uses the checkout's shared package build outputs.</summary>
[CollectionDefinition(Name)]
public sealed class CandidatePackagingCollection
{
    internal const string Name = "Candidate packaging";
}

[Trait("TestHost", "candidate-packaging")]
[Collection(CandidatePackagingCollection.Name)]
public sealed class NativeEvidenceValidationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeJourneys_ShouldVerifyPackedAndInstalledBehaviorAndCleanOnlyOwnedScratch(bool external)
    {
        var repository = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
        var parent = Directory.CreateTempSubdirectory("appsurface-native-validation-tests-").FullName;
        var completed = false;
        try
        {
            var runner = new EvidenceCommandRunner();
            var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
            var identity = await runner.RunAsync(new EvidenceCommandRequest("git", ["rev-parse", "HEAD"], repository, TimeSpan.FromSeconds(30)));
            Assert.Equal(0, identity.ExitCode);
            var feed = Path.Join(parent, "feed");
            Directory.CreateDirectory(feed);
            var configuration = AppContext.BaseDirectory.Contains("Release", StringComparison.Ordinal) ? "Release" : "Debug";
            var pack = await runner.RunAsync(new EvidenceCommandRequest(dotnet,
                ["pack", Path.Join(repository, "Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj"), "--no-build", "--no-restore", "--configuration", configuration,
                    "--output", feed, "/p:PackageVersion=0.0.0-native-evidence-tests", "/p:RepositoryCommit=" + identity.StandardOutput.Trim()],
                repository, TimeSpan.FromMinutes(5))
            {
                MaximumOutputBytes = 8 * 1024 * 1024,
                Environment = new Dictionary<string, string>
                {
                    ["MSBUILDDISABLENODEREUSE"] = "1",
                    ["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0",
                    ["UseSharedCompilation"] = "false",
                },
            });
            Assert.True(pack.ExitCode == 0 && !pack.OutputTruncated, pack.StandardOutput + pack.StandardError);
            var output = Path.Join(parent, "durable-evidence");
            var sentinel = Path.Join(parent, "caller-owned.txt");
            await File.WriteAllTextAsync(sentinel, "preserve caller bytes");
            var hostPath = await runner.RunAsync(new EvidenceCommandRequest(dotnet, ["--list-sdks"], repository, TimeSpan.FromSeconds(30)));
            Assert.Equal(0, hostPath.ExitCode);
            var resolvedHost = Path.IsPathFullyQualified(dotnet) ? dotnet : TestDotnetHost.Resolve();
            var arguments = new List<string> { "package-recipe", "--package", TestPathUtils.PathUnder(feed, "ForgeTrust.AppSurface.Cli.0.0.0-native-evidence-tests.nupkg"),
                "--version", "0.0.0-native-evidence-tests", "--source-commit", identity.StandardOutput.Trim(), "--dotnet", resolvedHost,
                "--repository", repository, "--scratch-parent", parent, "--output", output };
            if (external)
            {
                var consumer = Path.Join(parent, "external-consumer");
                Directory.CreateDirectory(consumer);
                var fixture = Path.Join(repository, "tools/ForgeTrust.AppSurface.Evidence.Validation/fixtures/consumer");
                foreach (var file in Directory.EnumerateFiles(fixture, "*", SearchOption.AllDirectories))
                {
                    var relative = Path.GetRelativePath(fixture, file);
                    if (relative.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj")) continue;
                    var target = TestPathUtils.PathUnder(consumer, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.Copy(file, target);
                }
                async Task<string> Git(params string[] args)
                {
                    var command = await runner.RunAsync(new EvidenceCommandRequest("git", args, consumer, TimeSpan.FromSeconds(30)));
                    Assert.True(command.ExitCode == 0 && !command.OutputTruncated, command.StandardError);
                    return command.StandardOutput.Trim();
                }
                await Git("init", "--quiet");
                await Git("config", "user.name", "Native evidence fixture");
                await Git("config", "user.email", "native-evidence@example.invalid");
                await Git("add", ".");
                await Git("commit", "--quiet", "-m", "Initial consumer");
                var diffBase = await Git("rev-parse", "HEAD");
                var source = Path.Join(consumer, "Consumer.Beta/BetaDecision.cs");
                await File.WriteAllTextAsync(source, (await File.ReadAllTextAsync(source)).Replace("< 0", "<= -1", StringComparison.Ordinal));
                await Git("add", ".");
                await Git("commit", "--quiet", "-m", "Exercise changed consumer branch");
                var profile = Path.Join(parent, "consumer-profile.json");
                await File.WriteAllTextAsync(profile, JsonSerializer.Serialize(new ConsumerValidationOptions(consumer,
                    await Git("rev-parse", "HEAD"), "Consumer.slnx",
                    ["Consumer.Alpha.Tests/Consumer.Alpha.Tests.csproj", "Consumer.Beta.Tests/Consumer.Beta.Tests.csproj"],
                    ["AlphaDecisionTests", "BetaDecisionTests"], DiffBase: diffBase,
                    Environment: new Dictionary<string, string> { ["EVIDENCE_CONSUMER_TEST"] = "explicit" }), Program.JsonOptions));
                arguments.AddRange(["--consumer-profile", profile]);
            }
            var exitCode = await Program.RunAsync(arguments.ToArray());
            var plan = EvidenceCanonicalJson.Deserialize<EvidencePlan>(await File.ReadAllBytesAsync(Path.Join(output, "evidence-plan.json")));
            var receipt = NativeValidationReceiptCodec.Deserialize(await File.ReadAllBytesAsync(TestPathUtils.PathUnder(output, "native-validation-receipt.json")));

            Assert.True(exitCode == 0, "Native acceptance failed; retained evidence: " + parent);
            Assert.All(receipt.Journeys, journey => Assert.True(journey.Outcome == "passed", journey.Diagnostic + "; retained evidence: " + parent));
            Assert.Equal("passed", receipt.RunOutcome);
            Assert.Equal("none", receipt.EvidenceHostClaim);
            Assert.Equal("none", receipt.EvidenceHostEligibility);
            Assert.False(receipt.EvidenceHostProofProduced);
            Assert.True(receipt.CleanupCompleted);
            Assert.False(File.Exists(TestPathUtils.PathUnder(output, "evidence-manifest.json")));
            Assert.Empty(Directory.EnumerateDirectories(parent, "evidence-workspace-*"));
            Assert.Equal("preserve caller bytes", await File.ReadAllTextAsync(sentinel));
            using var result = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Join(output, "artifacts/installed-consumer/proof/result.json")));
            Assert.True(result.RootElement.GetProperty("CoverageGatePassed").GetBoolean());
            Assert.Equal(2, result.RootElement.GetProperty("ProjectCount").GetInt32());
            Assert.Equal(5, result.RootElement.GetProperty("TestCaseCount").GetInt32());
            completed = true;
        }
        finally
        {
            if (completed) Directory.Delete(parent, recursive: true);
        }
    }

    [Fact]
    public async Task InstalledConsumer_ShouldRefuseMissingCandidateWithoutAssertionsAndReleaseScratch()
    {
        var parent = Directory.CreateTempSubdirectory("appsurface-native-missing-package-").FullName;
        try
        {
            var root = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
            var settings = new ValidationSettings(root, Path.Join(parent, "missing.nupkg"), "0.0.0", "source", TestDotnetHost.Resolve(), parent, parent);
            await using var producer = new InstalledConsumerProducer(settings);
            var declaration = Declaration(producer.Id, ["consumer/package-identity@1"], false);
            var context = new EvidenceProducerContext(new EvidencePlan("1", "p", "pd", "diff", new("p", EvidenceProfileScope.Targeted, [], [declaration], []), [], [], "digest"), declaration, TimeProvider.System);

            var result = await producer.ProduceAsync(context, CancellationToken.None);

            Assert.Equal(EvidenceProducerOutcome.Failed, result.Outcome);
            Assert.Empty(result.SatisfiedAssertionIds);
        }
        finally { Directory.Delete(parent, recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PackedStorage_RefusesCommandFailuresAndReleasesOnlyOwnedScratch(bool missingExecutable)
    {
        var parent = Directory.CreateTempSubdirectory("appsurface-native-command-failure-").FullName;
        try
        {
            var packagePath = CreateStorageCandidate(parent);
            var sentinel = Path.Join(parent, "caller-owned.txt");
            await File.WriteAllTextAsync(sentinel, "preserve");
            var settings = new ValidationSettings(TestPathUtils.FindRepoRoot(AppContext.BaseDirectory), packagePath,
                "1.0.0", "source", missingExecutable ? Path.Join(parent, "missing-dotnet") : TestDotnetHost.Resolve(), parent, parent,
                MinimumFreeBytes: 0);
            await using (var producer = new PackedStorageProducer(settings))
            {
                var declaration = Declaration(producer.Id, ["storage/published-cli@1"], false);
                var context = new EvidenceProducerContext(new EvidencePlan("1", "p", "pd", "diff",
                    new("p", EvidenceProfileScope.Targeted, [], [declaration], []), [], [], "digest"), declaration, TimeProvider.System);

                var result = await producer.ProduceAsync(context, CancellationToken.None);

                Assert.Equal(EvidenceProducerOutcome.Failed, result.Outcome);
                Assert.Empty(result.SatisfiedAssertionIds);
                Assert.Contains(missingExecutable ? "start_failed" : "storage command exit and complete capture", result.Diagnostic, StringComparison.Ordinal);
            }
            Assert.Empty(Directory.EnumerateDirectories(parent, "evidence-workspace-*"));
            Assert.Equal("preserve", await File.ReadAllTextAsync(sentinel));
            Assert.True(File.Exists(packagePath));
        }
        finally { Directory.Delete(parent, recursive: true); }
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(0, true)]
    public async Task PackedStorage_RetainsProbeOutputAndReportsMissingInventory(int statusExit, bool outputTruncated)
    {
        var (diagnostic, probes) = await RunMissingInventoryProbeAsync(() =>
            new EvidenceCommandResult(statusExit, """{"status":"reported"}""", "", 1) { OutputTruncated = outputTruncated });

        Assert.Contains("the first merge did not publish a current storage inventory", diagnostic, StringComparison.Ordinal);
        var probe = Assert.Single(probes);
        Assert.Equal(statusExit, probe.GetProperty("ExitCode").GetInt32());
        Assert.Equal(outputTruncated, probe.GetProperty("OutputTruncated").GetBoolean());
        Assert.Equal("""{"status":"reported"}""", probe.GetProperty("stdout").GetString());
    }

    [Theory]
    [InlineData("start_failed")]
    [InlineData("timeout")]
    public async Task PackedStorage_RetainsSettledProbeFailureAndReportsMissingInventory(string code)
    {
        var (diagnostic, probes) = await RunMissingInventoryProbeAsync(() =>
            throw new EvidenceCommandException(code, "Synthetic storage status failure."));

        Assert.Contains("the first merge did not publish a current storage inventory", diagnostic, StringComparison.Ordinal);
        Assert.Equal(code, Assert.Single(probes).GetProperty("failureCode").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PackedStorage_ReportsUnconfirmedProbeCleanupAndRetainsScratch(bool useEvidenceHost)
    {
        var (diagnostic, probes) = await RunMissingInventoryProbeAsync(() =>
            throw new EvidenceCommandException("cleanup_failed", "Synthetic unconfirmed probe cleanup."),
            retainScratch: true, useEvidenceHost: useEvidenceHost);

        Assert.Contains("cleanup_failed", diagnostic, StringComparison.Ordinal);
        Assert.Empty(probes);
    }

    private static async Task<(string? Diagnostic, JsonElement[] Probes)> RunMissingInventoryProbeAsync(
        Func<EvidenceCommandResult> runProbe, bool retainScratch = false, bool useEvidenceHost = false)
    {
        var parent = Directory.CreateTempSubdirectory("appsurface-native-storage-status-").FullName;
        try
        {
            var settings = new ValidationSettings(TestPathUtils.FindRepoRoot(AppContext.BaseDirectory), CreateStorageCandidate(parent),
                "1.0.0", "source", TestDotnetHost.Resolve(), parent, parent, MinimumFreeBytes: 0);
            string[] status = ["coverage", "storage", "status", "--json"];
            string[] merge = ["coverage", "merge", "--source", "shards", "--output", "merged"];
            var commands = new List<(string[] Arguments, string Domain, string Workspace)>();
            var mergeSeen = false;
            var producer = new PackedStorageProducer(settings, (request, _) =>
            {
                var arguments = request.Arguments.Skip(1).ToArray();
                commands.Add((arguments, request.Environment["APPSURFACE_ARTIFACT_HOME"], request.WorkingDirectory));
                if (arguments.SequenceEqual(merge))
                    mergeSeen = true;
                return Task.FromResult(mergeSeen && arguments.SequenceEqual(status)
                    ? runProbe()
                    : new EvidenceCommandResult(0, "", "", 1));
            });
            var declaration = EvidenceProducerCatalog.Declaration(producer.Id);
            var obligations = declaration.AssertionIds.Select((assertion, index) =>
                new EvidenceObligation($"storage-{index}", "native-acceptance", "Verify packed storage.", [declaration.Id], assertion)).ToArray();
            var profile = new EvidenceProfile("packed-storage-test", EvidenceProfileScope.Targeted, [], [declaration], obligations);
            var policy = new EvidencePolicy("packed-storage-test", "1.0.0", profile.Id, [profile], []);
            var plan = new EvidencePlanner().Resolve(policy, [new NormalizedDiffPath("fixture.txt")]);
            var output = TestPathUtils.PathUnder(parent, "retained");
            string? diagnostic;

            if (useEvidenceHost)
            {
                await using var host = EvidenceHostBootstrap.Create(plan, registration => registration.AddProducer(producer),
                    new EvidenceHostOptions(ArtifactDirectory: output));
                var manifest = await host.RunAsync();
                Assert.Equal(!retainScratch, manifest.Metrics.CleanupCompleted);
                Assert.Equal(retainScratch, manifest.Metrics.CleanupDiagnostic is not null);
                var result = Assert.Single(manifest.ProducerResults);
                Assert.Equal(EvidenceProducerOutcome.Failed, result.Outcome);
                Assert.Empty(result.SatisfiedAssertionIds);
                diagnostic = result.Diagnostic;
            }
            else
            {
                var receipt = await NativeValidationExecution.ExecuteAsync(plan, [producer], output,
                    EvidenceDigest.Sha256("packed-storage-probe"u8), CancellationToken.None);
                Assert.Equal("failed", receipt.RunOutcome);
                Assert.Equal(!retainScratch, receipt.CleanupCompleted);
                Assert.Equal(retainScratch, receipt.CleanupDiagnostic is not null);
                var journey = Assert.Single(receipt.Journeys);
                Assert.Equal("failed", journey.Outcome);
                Assert.Empty(journey.SatisfiedAssertionIds);
                diagnostic = journey.Diagnostic;
            }

            Assert.Collection(commands,
                first => Assert.Equal(status, first.Arguments),
                merged => Assert.Equal(merge, merged.Arguments),
                probe => Assert.Equal(status, probe.Arguments));
            Assert.Single(commands.Select(command => command.Domain).Distinct());
            var workspace = Assert.Single(commands.Select(command => command.Workspace).Distinct());
            Assert.Equal(retainScratch, Directory.Exists(workspace));
            if (retainScratch)
            {
                var failure = await Assert.ThrowsAsync<EvidenceCommandException>(() => producer.DisposeAsync().AsTask());
                Assert.Equal("cleanup_failed", failure.Code);
                Assert.True(File.Exists(TestPathUtils.PathUnder(workspace, "shards", "coverage.cobertura.xml")));
            }

            using var transcript = JsonDocument.Parse(await File.ReadAllBytesAsync(
                TestPathUtils.PathUnder(output, producer.Id, "proof", "transcript.json")));
            var probes = transcript.RootElement.EnumerateArray()
                .SkipWhile(entry => !HasCommand(entry, merge))
                .Skip(1)
                .Where(entry => HasCommand(entry, status))
                .Select(entry => entry.Clone())
                .ToArray();
            return (diagnostic, probes);
        }
        finally { Directory.Delete(parent, recursive: true); }
    }

    private static bool HasCommand(JsonElement entry, string[] arguments) =>
        entry.GetProperty("command").EnumerateArray().Select(argument => argument.GetString()).SequenceEqual(arguments);

    private static string CreateStorageCandidate(string parent)
    {
        var path = TestPathUtils.PathUnder(parent, "candidate.nupkg");
        using var package = ZipFile.Open(path, ZipArchiveMode.Create);
        using (var writer = new StreamWriter(package.CreateEntry("candidate.nuspec").Open()))
            writer.Write("<package><metadata><id>ForgeTrust.AppSurface.Cli</id><version>1.0.0</version><repository commit='source' /></metadata></package>");
        package.CreateEntry("tools/net10.0/any/ForgeTrust.AppSurface.Cli.dll");
        return path;
    }

    private static EvidenceProducerDeclaration Declaration(string id, string[] assertions, bool transcript) =>
        new(id, "native-validation", "1", [], assertions,
            transcript ? [new("result", "proof", "application/json", true, 1024 * 1024), new("transcript", "proof", "application/json", true, 16 * 1024 * 1024)]
                : [new("result", "proof", "application/json", true, 1024 * 1024)], 900);

}
