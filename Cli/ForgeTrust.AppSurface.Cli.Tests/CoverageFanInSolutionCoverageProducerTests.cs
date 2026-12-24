using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using ForgeTrust.AppSurface.Coverage;
using ForgeTrust.AppSurface.Coverage.NativeInventory;
using ForgeTrust.AppSurface.Evidence.Aspire;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Coverage;
using ForgeTrust.AppSurface.Evidence.Validation;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Cli.Tests;

// Keep the orchestration contracts in the native coverage collector's test project.
// Retained collector method records must observe these branches, not just the normalized primary report.
[Collection("CoverageGate process state")]
[Trait("TestHost", "coverage-state")]
[Trait("TestGroup", "lifecycle-cli")]
public sealed class CoverageFanInSolutionCoverageProducerTests
{
    private const string NativeV3DiffBase = "0123456789abcdef0123456789abcdef01234567";
    private static readonly string OverlongProjectSlug = new('a', 129);

    [Fact]
    public void SolutionCoverage_ReservesPostgresForContainerProjectsWithoutMakingDurableExclusive()
    {
        var root = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
        var exclusive = File.ReadLines(TestPathUtils.PathUnder(root, RepositoryCheckSettings.ExclusiveProjectPolicyPath)).ToArray();
        const string durable = "ForgeTrust.AppSurface.Durable.PostgreSql.Tests.csproj";
        Assert.DoesNotContain(durable, exclusive, StringComparer.OrdinalIgnoreCase);
        // SdkHttp2Tests borrows the external activation fixture and also needs isolated transport timings.
        Assert.Contains("ForgeTrust.AppSurface.Durable.GoogleCloudTasks.Tests.csproj", exclusive, StringComparer.OrdinalIgnoreCase);

        var consumers = RepositorySolution.ReadTestProjects(root)
            .Select(path => (Name: Path.GetFileName(path), Xml: XDocument.Load(TestPathUtils.PathUnder(root, path))))
            .Where(project => project.Xml.Descendants("PackageReference")
                .Any(item => (string?)item.Attribute("Include") == "Testcontainers.PostgreSql"))
            .ToArray();
        Assert.Contains(consumers, project => project.Name == durable);
        Assert.All(consumers, project =>
        {
            var hosts = project.Xml.Descendants("TestHostResource")
                .Where(item => (string?)item.Attribute("Include") == "postgres")
                .Select(item => (string?)item.Attribute("Host")).ToArray();
            if (project.Name == "ForgeTrust.AppSurface.Cli.Tests.csproj")
                Assert.Equal(["default", "evidence-reuse"], hosts.Order(StringComparer.Ordinal));
            else
                Assert.Null(Assert.Single(hosts));
        });
    }

    [Fact]
    public async Task SingleHost_PrioritizesTheLongSuitesWithoutSkippingTheSolutionBuild()
    {
        using var fixture = new Fixture();
        string[] priority =
        [
            "Cli/ForgeTrust.AppSurface.Cli.Tests.csproj",
            "Durable/ForgeTrust.AppSurface.Durable.PostgreSql.Tests.csproj",
            "Aspire/ForgeTrust.AppSurface.Aspire.Tests.csproj",
            "Web/ForgeTrust.AppSurface.Docs.Tests.csproj"
        ];
        var solution = TestPathUtils.PathUnder(fixture.Root, "ForgeTrust.AppSurface.slnx");
        var document = XDocument.Load(solution);
        document.Root!.Add(priority.Select(path => new XElement("Project", new XAttribute("Path", path))));
        document.Save(solution);
        var commands = new List<EvidenceCommandRequest>();
        var producer = fixture.Create((request, _) =>
        {
            commands.Add(request);
            return Task.FromResult(new EvidenceCommandResult(1, "", "stop after recording collector arguments", 1));
        });
        var result = await producer.ProduceAsync(fixture.Context, CancellationToken.None);
        Assert.Equal(EvidenceProducerOutcome.Failed, result.Outcome);
        var args = Assert.Single(commands).Arguments.SkipWhile(arg => arg != "coverage").ToArray();
        Assert.Equal("2", ValueAfter(args, "--parallelism"));
        Assert.Equal("2", ValueAfter(args, "--test-host-parallelism"));
        Assert.DoesNotContain("--no-build", args);
        Assert.DoesNotContain("--exclude-test-project", args);
        Assert.Contains("--exclusive-test-project-file", args);
        Assert.Equal("postgres=1", ValueAfter(args, "--resource-capacity"));
        Assert.Equal(priority, args.Select((arg, index) => (arg, index))
            .Where(pair => pair.arg == "--priority-test-project").Select(pair => args[pair.index + 1]));
    }

    [Fact]
    public async Task ProduceAsync_RejectsCollectionOnlyBuildPinBeforeReadingIdentity()
    {
        using var fixture = new Fixture();
        var settings = new RepositoryCheckSettings(fixture.Root, fixture.Dotnet, fixture.Output)
        {
            CoverageCliPath = fixture.Dotnet,
            BuiltReleaseCommit = Fixture.Commit,
        };
        var producer = fixture.CreateWithSettings(settings, (_, _) =>
            throw new Xunit.Sdk.XunitException("A collection-only pin must fail before running coverage."));

        var result = await producer.ProduceAsync(fixture.Context, CancellationToken.None);

        Assert.Empty(fixture.GitCommands);
        await AssertFailedWithoutClaimsAsync(fixture, result, "settings");
    }

    [Fact]
    public async Task ProduceAsync_RejectsInvalidProducerContextBeforeRunningCommands()
    {
        using var fixture = new Fixture();
        var producer = fixture.Create((_, _) => throw new Xunit.Sdk.XunitException("Invalid context must not run a command."));
        Assert.Throws<ArgumentNullException>(() => new SolutionCoverageProducer(null!));
        await Assert.ThrowsAsync<ArgumentNullException>(() => producer.ProduceAsync(null!, CancellationToken.None).AsTask());

        var mismatch = await producer.ProduceAsync(fixture.Context with
        {
            Producer = fixture.Context.Producer with { Id = "different-producer" },
        }, CancellationToken.None);
        Assert.Equal(EvidenceProducerOutcome.Failed, mismatch.Outcome);
        Assert.Empty(mismatch.SatisfiedAssertionIds);

        var noWriter = await producer.ProduceAsync(fixture.Context with { Artifacts = null }, CancellationToken.None);
        Assert.Equal(EvidenceProducerOutcome.Invalid, noWriter.Outcome);
        Assert.Empty(noWriter.SatisfiedAssertionIds);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProduceAsync_RunsEverySolutionTestProjectThenGatesAndWritesProof(bool windowsProjectPaths)
    {
        using var fixture = new Fixture();
        var commands = new List<EvidenceCommandRequest>();
        var producer = fixture.Create(async (request, _) =>
        {
            commands.Add(request);
            await fixture.CompleteCommandAsync(request);
            if (windowsProjectPaths && request.Arguments.Contains("--solution"))
            {
                var timingsPath = TestPathUtils.PathUnder(ValueAfter(request.Arguments, "--output"), "timings.json");
                var timings = JsonNode.Parse(await File.ReadAllTextAsync(timingsPath))!;
                foreach (var project in timings["projects"]!.AsArray().OfType<JsonObject>())
                    project["project"] = project["project"]!.GetValue<string>().Replace('/', '\\');
                await File.WriteAllTextAsync(timingsPath, timings.ToJsonString());
            }
            return Success();
        });

        var result = await producer.ProduceAsync(fixture.Context, CancellationToken.None);

        Assert.Equal(EvidenceProducerOutcome.Passed, result.Outcome);
        Assert.Equal(["coverage/solution-complete@1", "coverage/thresholds@1"], result.SatisfiedAssertionIds);
        var run = Assert.Single(commands, command => command.Arguments.Contains("--solution"));
        Assert.Contains("--solution", run.Arguments);
        Assert.DoesNotContain("--test-project", run.Arguments);
        var gateCommands = commands.Where(command => command.Arguments.Contains("gate", StringComparer.Ordinal)).ToArray();
        Assert.NotEmpty(gateCommands);
        Assert.All(gateCommands, command =>
        {
            Assert.Contains("--no-build", command.Arguments);
            Assert.Contains("--no-restore", command.Arguments);
            Assert.Equal("95", ValueAfter(command.Arguments, "--min-line"));
            Assert.Equal("85", ValueAfter(command.Arguments, "--min-branch"));
            Assert.Equal("0.5", ValueAfter(command.Arguments, "--tolerance"));
        });
        Assert.Equal(
            TestPathUtils.PathUnder(fixture.Root, "scripts", "coverage-exclusive-projects.txt"),
            ValueAfter(run.Arguments, "--exclusive-test-project-file"));
        Assert.DoesNotContain("--exclusive-test-project", run.Arguments);
        Assert.DoesNotContain("--priority-test-project", run.Arguments);
        Assert.Equal("2", ValueAfter(run.Arguments, "--parallelism"));
        Assert.Equal("2", ValueAfter(run.Arguments, "--test-host-parallelism"));
        Assert.Equal("longest-first", ValueAfter(run.Arguments, "--schedule"));
        Assert.DoesNotContain("--schedule-timings", run.Arguments);
        Assert.Contains("--require-non-sandbox", run.Arguments);
        Assert.Equal("proof/aggregate-gate.json", Assert.Single(fixture.Writer.WrittenArtifacts, x => x.LogicalName == "aggregate-gate").RelativePath);
        Assert.Contains(fixture.Writer.WrittenArtifacts, x => x.LogicalName == "result");
        Assert.Contains(fixture.Writer.WrittenArtifacts, x => x.LogicalName == "transcript");
        Assert.DoesNotContain(fixture.Writer.WrittenArtifacts, x => x.LogicalName == "patch-gate");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProduceAsync_RejectsKeycloakCompilerSymbolsOutsideV3NativeFanIn(bool withV2Captures)
    {
        using var fixture = new Fixture();
        var settings = fixture.NativeSettings(NativeV3DiffBase) with { IncludeKeycloakNativeCoverage = true };
        if (!withV2Captures) settings = settings with { NativeCoverageDirectory = null };
        var producer = fixture.CreateWithSettings(settings, (_, _) =>
            throw new Xunit.Sdk.XunitException("An incompatible coverage configuration must fail before running commands."));

        var result = await producer.ProduceAsync(fixture.Context, CancellationToken.None);

        await AssertFailedWithoutClaimsAsync(fixture, result, "settings");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProduceAsync_RejectsMissingOrEmptyReportAfterSuccessfulCollection(bool emptyReport)
    {
        using var fixture = new Fixture();
        var report = TestPathUtils.PathUnder(fixture.Output, "coverage", "coverage.cobertura.xml");
        var commands = new List<EvidenceCommandRequest>();
        var producer = fixture.Create(async (request, _) =>
        {
            commands.Add(request);
            await fixture.CompleteCommandAsync(request);
            if (request.Arguments.Contains("--solution"))
            {
                if (emptyReport) await File.WriteAllBytesAsync(report, []);
                else File.Delete(report);
            }
            return Success();
        });

        var result = await producer.ProduceAsync(fixture.Context, CancellationToken.None);

        await AssertFailedWithoutClaimsAsync(fixture, result, "collection");
        Assert.Single(commands, command => command.Arguments.Contains("--solution"));
        Assert.DoesNotContain(commands, command => command.Arguments.Contains("gate"));
    }

    [Fact]
    public async Task ProduceAsync_UsesPriorTimingsOnlyForScheduling()
    {
        using var fixture = new Fixture();
        var history = Path.Join(fixture.Root, "prior-timings.json");
        var commands = new List<EvidenceCommandRequest>();
        var producer = fixture.CreateWithSettings(new RepositoryCheckSettings(fixture.Root, fixture.Dotnet, fixture.Output)
        { CoverageScheduleTimingsPath = history }, async (request, _) =>
        {
            commands.Add(request);
            await fixture.CompleteCommandAsync(request);
            return Success();
        });

        var result = await producer.ProduceAsync(fixture.Context, CancellationToken.None);

        Assert.Equal(EvidenceProducerOutcome.Passed, result.Outcome);
        var run = Assert.Single(commands, command => command.Arguments.Contains("--solution"));
        Assert.Equal("longest-first", ValueAfter(run.Arguments, "--schedule"));
        Assert.Equal(history, ValueAfter(run.Arguments, "--schedule-timings"));
        Assert.All(commands.Where(command => command.Arguments.Contains("gate")),
            command => Assert.DoesNotContain(history, command.Arguments));
    }

    [Fact]
    public async Task CollectAsync_HandsOffCompleteCollectionWithoutClaimAndProducerStillRunsGates()
    {
        using var fixture = new Fixture();
        await WithWorkflowAsync(async () =>
        {
            var collection = Path.Join(fixture.Root, "collection");
            var settings = new RepositoryCheckSettings(fixture.Root, fixture.Dotnet, collection);
            var commands = new List<EvidenceCommandRequest>();
            var collector = fixture.CreateWithSettings(settings, async (request, _) =>
            {
                commands.Add(request);
                await fixture.CompleteCommandAsync(request);
                return Success();
            });

            await collector.CollectAsync(CancellationToken.None);

            Assert.Single(commands, command => command.Arguments.Contains("--solution"));
            Assert.DoesNotContain(commands, command => command.Arguments.Contains("gate"));
            Assert.Empty(fixture.Writer.WrittenArtifacts);
            Assert.False(File.Exists(Path.Join(collection, "evidence-manifest.json")));
            Assert.True(File.Exists(Path.Join(collection, "coverage", "collection-receipt.json")));
            commands.Clear();
            var producer = fixture.CreateWithSettings(new RepositoryCheckSettings(fixture.Root, fixture.Dotnet, fixture.Output)
            { CoverageCollectionDirectory = collection }, async (request, _) =>
            {
                commands.Add(request);
                await fixture.CompleteCommandAsync(request);
                return Success();
            });

            var result = await producer.ProduceAsync(fixture.Context, CancellationToken.None);

            Assert.Equal(EvidenceProducerOutcome.Passed, result.Outcome);
            Assert.DoesNotContain(commands, command => command.Arguments.Contains("--solution"));
            Assert.Single(commands, command => command.Arguments.Contains("gate"));
            Assert.Contains(fixture.Writer.WrittenArtifacts, artifact => artifact.LogicalName == "aggregate-gate");
        });
    }

    [Theory]
    [InlineData(1, 1, true)]
    [InlineData(2, 1, false)]
    [InlineData(1, null, false)]
    public async Task ProduceAsync_AcceptsCollectionOnlyFromTheSelectedEvidenceAttempt(int collected, int? selected, bool accepted)
    {
        // The gate job runs in attempt 2. Its inputs may come from the attempt that planned the evidence, but only when selected.
        using var fixture = new Fixture();
        await WithWorkflowAsync(async () =>
        {
            Environment.SetEnvironmentVariable("GITHUB_RUN_ATTEMPT", "2");
            var collection = TestPathUtils.PathUnder(fixture.Root, "collection");
            var collectionTimeouts = new List<TimeSpan>();
            var collector = fixture.CreateWithSettings(new RepositoryCheckSettings(fixture.Root, fixture.Dotnet, collection)
            { EvidenceAttempt = collected }, async (request, _) =>
            {
                collectionTimeouts.Add(request.Timeout);
                await fixture.CompleteCommandAsync(request);
                return Success();
            });
            await collector.CollectAsync(CancellationToken.None);
            Assert.Equal(SolutionCoverageProducer.CollectionCommandTimeout, Assert.Single(collectionTimeouts));
            using var receipt = JsonDocument.Parse(await File.ReadAllTextAsync(
                TestPathUtils.PathUnder(collection, "coverage", "collection-receipt.json")));
            Assert.Equal(collected.ToString(CultureInfo.InvariantCulture),
                receipt.RootElement.GetProperty("Run").GetProperty("GITHUB_RUN_ATTEMPT").GetString());
            var producer = fixture.CreateWithSettings(new RepositoryCheckSettings(fixture.Root, fixture.Dotnet, fixture.Output)
            { CoverageCollectionDirectory = collection, EvidenceAttempt = selected }, async (request, _) =>
            {
                Assert.Equal(SolutionCoverageProducer.ProducerCommandTimeout, request.Timeout);
                await fixture.CompleteCommandAsync(request);
                return Success();
            });

            var result = await producer.ProduceAsync(fixture.Context, CancellationToken.None);

            if (accepted) Assert.Equal(EvidenceProducerOutcome.Passed, result.Outcome);
            else await AssertFailedWithoutClaimsAsync(fixture, result, "collection");
        });
    }

    [Theory]
    [InlineData("1", 2)]
    [InlineData("1", 0)]
    [InlineData(null, 1)]
    [InlineData("latest", 1)]
    public async Task CollectAsync_RejectsAnEvidenceAttemptOutsideTheCurrentRun(string? current, int selected)
    {
        using var fixture = new Fixture();
        await WithWorkflowAsync(async () =>
        {
            Environment.SetEnvironmentVariable("GITHUB_RUN_ATTEMPT", current);
            var collection = TestPathUtils.PathUnder(fixture.Root, "collection");
            var collector = fixture.CreateWithSettings(new RepositoryCheckSettings(fixture.Root, fixture.Dotnet, collection)
            { EvidenceAttempt = selected }, (_, _) => throw new Xunit.Sdk.XunitException("An invalid attempt must not start collection."));

            var exception = await Assert.ThrowsAsync<InvalidDataException>(() => collector.CollectAsync(CancellationToken.None));

            Assert.Contains("evidence attempt", exception.Message, StringComparison.Ordinal);
            Assert.False(Directory.Exists(collection));
        });
    }

    [Fact]
    public async Task CollectAsync_BindsExactKeycloakCompilerSymbolsToSameRunReceipt()
    {
        using var fixture = new Fixture();
        await WithWorkflowAsync(async () =>
        {
            await fixture.CreateKeycloakCompilerInputsAsync();
            var collection = TestPathUtils.PathUnder(fixture.Root, "collection");
            var settings = new RepositoryCheckSettings(fixture.Root, fixture.Dotnet, collection)
            { IncludeKeycloakNativeCoverage = true };
            var collector = fixture.CreateWithSettings(settings, async (request, _) =>
            {
                await fixture.CompleteCommandAsync(request);
                return Success();
            });

            await collector.CollectAsync(CancellationToken.None);

            var symbolsDirectory = TestPathUtils.PathUnder(collection, "coverage", "compiler-symbols");
            string[] expectedSymbols =
            [
                "ForgeTrust.AppSurface.Auth.Aspire.Keycloak.RealmReadyWorker.dll",
                "ForgeTrust.AppSurface.Auth.Aspire.Keycloak.RealmReadyWorker.pdb",
                "ForgeTrust.AppSurface.Auth.Aspire.Keycloak.dll",
                "ForgeTrust.AppSurface.Auth.Aspire.Keycloak.pdb",
                "ForgeTrust.AppSurface.Auth.Keycloak.dll",
                "ForgeTrust.AppSurface.Auth.Keycloak.pdb",
            ];
            Assert.Equal(expectedSymbols,
                Directory.EnumerateFileSystemEntries(symbolsDirectory).Select(Path.GetFileName).Order(StringComparer.Ordinal));
            var receiptPath = TestPathUtils.PathUnder(collection, "coverage", "collection-receipt.json");
            await File.AppendAllTextAsync(receiptPath, "\n  ");
            var receiptBytes = await File.ReadAllBytesAsync(receiptPath);
            using var receipt = JsonDocument.Parse(receiptBytes);
            Assert.Equal(2, receipt.RootElement.GetProperty("SchemaVersion").GetInt32());
            var hashes = receipt.RootElement.GetProperty("CompilerSymbols");
            Assert.Equal(6, hashes.EnumerateObject().Count());
            foreach (var source in Directory.EnumerateFiles(symbolsDirectory))
            {
                var digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(source)));
                Assert.Equal(digest, hashes.GetProperty(Path.GetFileName(source)).GetString());
            }

            var run = CurrentSolutionCoverageRun();
            var destination = TestPathUtils.PathUnder(fixture.Root, "imported", "coverage");
            var importedSymbols = await SolutionCoverageHandoff.ImportAsync(collection, destination,
                new(Fixture.Commit, new string('b', 40), "10.0.100"), run, CancellationToken.None,
                requireKeycloakNativeCoverage: true);
            Assert.Equal(receiptBytes, await File.ReadAllBytesAsync(TestPathUtils.PathUnder(destination, "collection-receipt.json")));
            Assert.NotNull(importedSymbols);
            Assert.Equal(TestPathUtils.PathUnder(destination, "compiler-symbols"), importedSymbols.Directory);
            Assert.Equal(expectedSymbols, importedSymbols.Digests.Keys.Order(StringComparer.Ordinal));
            foreach (var name in expectedSymbols)
                Assert.Equal(hashes.GetProperty(name).GetString(), importedSymbols.Digests[name]);
            Assert.Equal(6, Directory.EnumerateFileSystemEntries(importedSymbols.Directory).Count());

            await File.AppendAllTextAsync(TestPathUtils.PathUnder(symbolsDirectory, expectedSymbols[0]), "changed");
            await Assert.ThrowsAsync<InvalidDataException>(() => SolutionCoverageHandoff.ImportAsync(collection,
                TestPathUtils.PathUnder(fixture.Root, "tampered", "coverage"),
                new(Fixture.Commit, new string('b', 40), "10.0.100"), run, CancellationToken.None,
                requireKeycloakNativeCoverage: true));
        });
    }

    [Fact]
    public async Task CollectAsync_RejectsCompilerSymbolMutationAfterStagingBeforeReceipt()
    {
        using var fixture = new Fixture();
        await WithWorkflowAsync(async () =>
        {
            await fixture.CreateKeycloakCompilerInputsAsync();
            var collection = TestPathUtils.PathUnder(fixture.Root, "collection");
            var coverage = TestPathUtils.PathUnder(collection, "coverage");
            var symbolsDirectory = TestPathUtils.PathUnder(coverage, "compiler-symbols");
            var stagedFile = TestPathUtils.PathUnder(symbolsDirectory,
                "ForgeTrust.AppSurface.Auth.Aspire.Keycloak.RealmReadyWorker.dll");
            var receipt = TestPathUtils.PathUnder(coverage, "collection-receipt.json");
            var settings = new RepositoryCheckSettings(fixture.Root, fixture.Dotnet, collection)
            { IncludeKeycloakNativeCoverage = true };
            var mutationApplied = false;
            fixture.BeforeGitStatusAsync = async cancellationToken =>
            {
                if (mutationApplied || !Directory.Exists(symbolsDirectory)) return;

                Assert.True(File.Exists(stagedFile));
                var bytes = await File.ReadAllBytesAsync(stagedFile, cancellationToken);
                Assert.NotEmpty(bytes);
                bytes[0] = bytes[0] == 0 ? (byte)1 : (byte)0;
                await File.WriteAllBytesAsync(stagedFile, bytes, cancellationToken);
                mutationApplied = true;
            };
            var collector = fixture.CreateWithSettings(settings, async (request, _) =>
            {
                await fixture.CompleteCommandAsync(request);
                return Success();
            });

            var error = await Assert.ThrowsAsync<InvalidDataException>(() => collector.CollectAsync(CancellationToken.None));

            Assert.Equal("Primary compiler-symbol hashes differ from verified staging.", error.Message);
            Assert.True(mutationApplied);
            Assert.False(File.Exists(receipt));
        });
    }

    [Fact]
    public async Task WriteAsync_RejectsCompilerSymbolsWithoutVerifiedStagingSnapshot()
    {
        using var fixture = new Fixture();
        await WithWorkflowAsync(async () =>
        {
            await fixture.CreateKeycloakCompilerInputsAsync();
            var collection = TestPathUtils.PathUnder(fixture.Root, "collection");
            var coverage = TestPathUtils.PathUnder(collection, "coverage");
            Directory.CreateDirectory(coverage);
            await File.WriteAllTextAsync(TestPathUtils.PathUnder(coverage, "coverage.cobertura.xml"), "<coverage />");
            await fixture.WriteCoverageAsync(TestPathUtils.PathUnder(coverage, "timings.json"));
            await KeycloakCompilerSymbolHandoff.StageCompilerSymbolsAsync(fixture.Root, coverage, "Release", CancellationToken.None);
            var run = CurrentSolutionCoverageRun();

            await Assert.ThrowsAsync<InvalidDataException>(() => SolutionCoverageHandoff.WriteAsync(coverage,
                new(Fixture.Commit, new string('b', 40), "10.0.100"), run, CancellationToken.None));

            Assert.False(File.Exists(TestPathUtils.PathUnder(coverage, "collection-receipt.json")));
        });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task FreshKeycloakCollection_RejectsSourceDriftAroundCompilerSymbolStaging(
        bool collectionOnly, bool afterStaging)
    {
        using var fixture = new Fixture();
        await WithWorkflowAsync(async () =>
        {
            await fixture.CreateKeycloakCompilerInputsAsync();
            var settings = collectionOnly
                ? new RepositoryCheckSettings(fixture.Root, fixture.Dotnet, TestPathUtils.PathUnder(fixture.Root, "collection"))
                : fixture.NativeSettings(NativeV3DiffBase) with { NativeCoverageContractVersion = 3 };
            settings = settings with { IncludeKeycloakNativeCoverage = true };

            fixture.GitStatusResponses.Enqueue(string.Empty);
            if (afterStaging) fixture.GitStatusResponses.Enqueue(string.Empty);
            fixture.GitStatusResponses.Enqueue(" M src/Changed.cs\n");

            var producer = fixture.CreateWithSettings(settings, async (request, _) =>
            {
                Assert.Contains("--solution", request.Arguments);
                await fixture.CompleteCommandAsync(request);
                return Success();
            });

            if (collectionOnly)
                await Assert.ThrowsAsync<InvalidDataException>(() => producer.CollectAsync(CancellationToken.None));
            else
                await AssertFailedWithoutClaimsAsync(fixture, await producer.ProduceAsync(fixture.Context, CancellationToken.None), "collection");

            var coverage = TestPathUtils.PathUnder(settings.OutputDirectory, "coverage");
            Assert.Equal(afterStaging, Directory.Exists(TestPathUtils.PathUnder(coverage, "compiler-symbols")));
            Assert.False(File.Exists(TestPathUtils.PathUnder(coverage, "collection-receipt.json")));
        });
    }

    [Theory]
    [InlineData("missing-entry")]
    [InlineData("extra-entry")]
    [InlineData("linked-file")]
    [InlineData("oversized-file")]
    [InlineData("legacy-v1")]
    [InlineData("missing-hashes")]
    [InlineData("unbound-legacy-symbols")]
    public async Task ImportAsync_RejectsInvalidCompilerSymbolHandoff(string defect)
    {
        using var fixture = new Fixture();
        await WithWorkflowAsync(async () =>
        {
            await fixture.CreateKeycloakCompilerInputsAsync();
            var collection = TestPathUtils.PathUnder(fixture.Root, "collection");
            var coverage = TestPathUtils.PathUnder(collection, "coverage");
            Directory.CreateDirectory(coverage);
            await File.WriteAllTextAsync(TestPathUtils.PathUnder(coverage, "coverage.cobertura.xml"), "<coverage />");
            await fixture.WriteCoverageAsync(TestPathUtils.PathUnder(coverage, "timings.json"));
            var stagedCompilerSymbols = await KeycloakCompilerSymbolHandoff.StageCompilerSymbolsAsync(
                fixture.Root, coverage, "Release", CancellationToken.None);
            var run = CurrentSolutionCoverageRun();
            await SolutionCoverageHandoff.WriteAsync(coverage,
                new(Fixture.Commit, new string('b', 40), "10.0.100"), run, CancellationToken.None,
                stagedCompilerSymbols: stagedCompilerSymbols);

            var symbols = TestPathUtils.PathUnder(coverage, "compiler-symbols");
            var first = Directory.EnumerateFiles(symbols).First();
            switch (defect)
            {
                case "missing-entry": File.Delete(first); break;
                case "extra-entry": await File.WriteAllTextAsync(TestPathUtils.PathUnder(symbols, "extra.dll"), "extra"); break;
                case "linked-file":
                    File.Delete(first);
                    File.CreateSymbolicLink(first, TestPathUtils.PathUnder(fixture.Root, "linked-target"));
                    await File.WriteAllTextAsync(TestPathUtils.PathUnder(fixture.Root, "linked-target"), "linked");
                    break;
                case "oversized-file": await File.WriteAllBytesAsync(first, new byte[1024 * 1024 + 1]); break;
                case "legacy-v1":
                case "missing-hashes":
                case "unbound-legacy-symbols":
                    var receiptPath = TestPathUtils.PathUnder(coverage, "collection-receipt.json");
                    var receipt = JsonNode.Parse(await File.ReadAllTextAsync(receiptPath))!.AsObject();
                    if (defect != "missing-hashes") receipt["SchemaVersion"] = 1;
                    if (defect != "legacy-v1") receipt.Remove("CompilerSymbols");
                    await File.WriteAllTextAsync(receiptPath, receipt.ToJsonString());
                    break;
            }

            var destination = TestPathUtils.PathUnder(fixture.Root, "imported", "coverage");
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => SolutionCoverageHandoff.ImportAsync(collection,
                destination,
                new(Fixture.Commit, new string('b', 40), "10.0.100"), run, CancellationToken.None,
                requireKeycloakNativeCoverage: defect != "unbound-legacy-symbols"));
            if (defect == "oversized-file")
            {
                Assert.Contains("exceeds the per-file byte budget", error.Message, StringComparison.Ordinal);
                Assert.False(Directory.Exists(destination));
            }
        });
    }

    [Fact]
    public async Task CollectAsync_UsesInstalledCliWithoutNativeInputsWhenProvided()
    {
        using var fixture = new Fixture();
        await WithWorkflowAsync(async () =>
        {
            var collection = Path.Join(fixture.Root, "collection");
            var installedCli = Path.Join(fixture.Root, "appsurface");
            await File.WriteAllTextAsync(installedCli, "installed coverage CLI");
            var settings = new RepositoryCheckSettings(fixture.Root, fixture.Dotnet, collection)
            { CoverageCliPath = installedCli };
            var commands = new List<EvidenceCommandRequest>();
            var collector = fixture.CreateWithSettings(settings, async (request, _) =>
            {
                commands.Add(request);
                await fixture.CompleteCommandAsync(request);
                return Success();
            });

            await collector.CollectAsync(CancellationToken.None);

            var run = Assert.Single(commands, command => command.Arguments.Contains("--solution"));
            Assert.Equal(installedCli, run.FileName);
            Assert.Equal("coverage", run.Arguments[0]);
            Assert.Equal("run", run.Arguments[1]);
            Assert.DoesNotContain("--project", run.Arguments);
            Assert.DoesNotContain("--native-inputs", run.Arguments);
            Assert.True(File.Exists(Path.Join(collection, "coverage", "collection-receipt.json")));
        });
    }

    [Fact]
    public async Task CollectAsync_RejectsSolutionInventoryChangedDuringCoverageCollection()
    {
        using var fixture = new Fixture();
        await WithWorkflowAsync(async () =>
        {
            var collection = TestPathUtils.PathUnder(fixture.Root, "collection");
            var solution = TestPathUtils.PathUnder(fixture.Root, "ForgeTrust.AppSurface.slnx");
            var settings = new RepositoryCheckSettings(fixture.Root, fixture.Dotnet, collection);
            var collector = fixture.CreateWithSettings(settings, async (request, _) =>
            {
                Assert.Contains("--solution", request.Arguments);
                await fixture.CompleteCommandAsync(request);
                var document = XDocument.Load(solution);
                document.Root!.Add(new XElement("Project",
                    new XAttribute("Path", "tests/After.Tests/After.Tests.csproj")));
                document.Save(solution);
                return Success();
            });

            var error = await Assert.ThrowsAsync<InvalidDataException>(() => collector.CollectAsync(CancellationToken.None));

            Assert.Equal("The solution test-project inventory changed during coverage collection.", error.Message);
            Assert.False(File.Exists(TestPathUtils.PathUnder(collection, "coverage", "collection-receipt.json")));
        });
    }

    [Fact]
    public async Task CollectAsync_RejectsMissingMergedSolutionCoverageReport()
    {
        using var fixture = new Fixture();
        await WithWorkflowAsync(async () =>
        {
            var collection = TestPathUtils.PathUnder(fixture.Root, "collection");
            var settings = new RepositoryCheckSettings(fixture.Root, fixture.Dotnet, collection);
            var collector = fixture.CreateWithSettings(settings, async (request, _) =>
            {
                await fixture.CompleteCommandAsync(request);
                File.Delete(TestPathUtils.PathUnder(ValueAfter(request.Arguments, "--output"), "coverage.cobertura.xml"));
                return Success();
            });

            var error = await Assert.ThrowsAsync<InvalidDataException>(() => collector.CollectAsync(CancellationToken.None));

            Assert.Equal("The merged solution coverage report is missing.", error.Message);
            Assert.False(File.Exists(TestPathUtils.PathUnder(collection, "coverage", "collection-receipt.json")));
        });
    }

    [Theory]
    [InlineData("relative")]
    [InlineData("missing")]
    public async Task CollectAsync_RejectsInvalidInstalledCliBeforeExecution(string defect)
    {
        using var fixture = new Fixture();
        var installedCli = defect == "relative" ? "appsurface" : Path.Join(fixture.Root, "missing-appsurface");
        var settings = new RepositoryCheckSettings(fixture.Root, fixture.Dotnet, Path.Join(fixture.Root, "collection"))
        { CoverageCliPath = installedCli };
        var collector = fixture.CreateWithSettings(settings, (_, _) =>
            throw new Xunit.Sdk.XunitException("An invalid installed CLI must not execute."));

        await Assert.ThrowsAsync<ArgumentException>(() => collector.CollectAsync(CancellationToken.None));
    }

    [Theory]
    [InlineData("missing-project")]
    [InlineData("failed-project")]
    public async Task ProduceAsync_RejectsInvalidImportedTimingsEvenWithMatchingReceipt(string defect)
    {
        using var fixture = new Fixture();
        await WithWorkflowAsync(async () =>
        {
            var collection = TestPathUtils.PathUnder(fixture.Root, "collection");
            var coverage = TestPathUtils.PathUnder(collection, "coverage");
            Directory.CreateDirectory(coverage);
            await File.WriteAllTextAsync(TestPathUtils.PathUnder(coverage, "coverage.cobertura.xml"), "<coverage />");
            await fixture.WriteCoverageAsync(TestPathUtils.PathUnder(coverage, "timings.json"),
                omitProject: defect == "missing-project", defect: defect == "failed-project" ? defect : null);
            var run = CurrentSolutionCoverageRun();
            await SolutionCoverageHandoff.WriteAsync(coverage, new(Fixture.Commit, new string('b', 40), "10.0.100"), run, CancellationToken.None);
            var commands = new List<EvidenceCommandRequest>();
            var producer = fixture.CreateWithSettings(new RepositoryCheckSettings(fixture.Root, fixture.Dotnet, fixture.Output)
            { CoverageCollectionDirectory = collection }, (request, _) =>
            {
                commands.Add(request);
                return Task.FromResult(Success());
            });

            var result = await producer.ProduceAsync(fixture.Context, CancellationToken.None);

            await AssertFailedWithoutClaimsAsync(fixture, result, "collection");
            Assert.DoesNotContain(commands, command => command.Arguments.Contains("gate"));
        });
    }

    [Theory]
    [InlineData("existing-output")]
    [InlineData("local-patch")]
    [InlineData("native")]
    [InlineData("collection")]
    [InlineData("dirty")]
    [InlineData("incomplete")]
    [InlineData("failed-command")]
    public async Task CollectAsync_RejectsInvalidOrUnsuccessfulCollectionWithoutReceipt(string defect)
    {
        using var fixture = new Fixture();
        await WithWorkflowAsync(async () =>
        {
            var output = defect == "existing-output" ? fixture.Output : Path.Join(fixture.Root, "collection");
            var settings = new RepositoryCheckSettings(fixture.Root, fixture.Dotnet, output,
                NativeCoverageDirectory: defect == "native" ? "native" : null, DiffFile: defect == "local-patch" ? "patch" : null)
            { CoverageCollectionDirectory = defect == "collection" ? "previous" : null };
            if (defect == "dirty") fixture.GitStatusResponses.Enqueue(" M source.cs");
            var collectionCommands = 0;
            var collector = fixture.CreateWithSettings(settings, async (request, _) =>
            {
                Assert.Contains("--solution", request.Arguments);
                collectionCommands++;
                if (defect == "failed-command") return new EvidenceCommandResult(1, "", "failed", 1);
                await fixture.CompleteCommandAsync(request);
                if (defect == "incomplete")
                    await fixture.WriteCoverageAsync(Path.Join(output, "coverage", "timings.json"), omitProject: true);
                return Success();
            });

            if (defect == "failed-command")
                await Assert.ThrowsAsync<InvalidOperationException>(() => collector.CollectAsync(CancellationToken.None));
            else if (defect is "dirty" or "incomplete")
                await Assert.ThrowsAsync<InvalidDataException>(() => collector.CollectAsync(CancellationToken.None));
            else
                await Assert.ThrowsAsync<ArgumentException>(() => collector.CollectAsync(CancellationToken.None));

            Assert.Equal(defect is "failed-command" or "incomplete" ? 1 : 0, collectionCommands);
            Assert.False(File.Exists(Path.Join(output, "coverage", "collection-receipt.json")));
            Assert.Empty(fixture.Writer.WrittenArtifacts);
        });
    }

    [Fact]
    public async Task CollectAsync_RejectsTimingsMatchingOnlyTheLaterSolutionInventory()
    {
        using var fixture = new Fixture();
        await WithWorkflowAsync(async () =>
        {
            var output = TestPathUtils.PathUnder(fixture.Root, "collection");
            var solutionPath = TestPathUtils.PathUnder(fixture.Root, "ForgeTrust.AppSurface.slnx");
            var settings = new RepositoryCheckSettings(fixture.Root, fixture.Dotnet, output);
            var collector = fixture.CreateWithSettings(settings, async (request, _) =>
            {
                await fixture.CompleteCommandAsync(request);
                var solution = XDocument.Load(solutionPath);
                solution.Descendants("Project").Last().Remove();
                solution.Save(solutionPath);
                await fixture.WriteCoverageAsync(TestPathUtils.PathUnder(output, "coverage", "timings.json"), omitProject: true);
                return Success();
            });

            var error = await Assert.ThrowsAsync<InvalidDataException>(() => collector.CollectAsync(CancellationToken.None));
            Assert.Equal("The solution test-project inventory changed during coverage collection.", error.Message);
            Assert.False(File.Exists(TestPathUtils.PathUnder(output, "coverage", "collection-receipt.json")));
        });
    }

    [Fact]
    public async Task CollectAsync_RequiresAnInstalledCliForObservationCoverage()
    {
        var error = await CollectRejectedObservationAsync(useInstalledCli: false);

        Assert.Contains("requires the installed candidate CLI", error.Message, StringComparison.Ordinal);
    }

    public static TheoryData<string?, string> NonCanonicalProjectReports => new()
    {
        { null, "projects/beta/coverage.cobertura.xml" },
        { "beta suite", "projects/beta suite/coverage.cobertura.xml" },
        { "", "projects//coverage.cobertura.xml" },
        { ".", "projects/./coverage.cobertura.xml" },
        { "..", "projects/../coverage.cobertura.xml" },
        { OverlongProjectSlug, $"projects/{OverlongProjectSlug}/coverage.cobertura.xml" },
        { "alpha", "projects/alpha/coverage.cobertura.xml" },
        { "beta", "projects/beta/other.xml" },
    };

    [Theory]
    [MemberData(nameof(NonCanonicalProjectReports))]
    public async Task CollectAsync_RejectsNonCanonicalRawReportTimings(string? slug, string coverageFile)
    {
        var error = await CollectRejectedObservationAsync(changeCoverage: async coverage =>
        {
            var timings = TestPathUtils.PathUnder(coverage, "timings.json");
            var inventory = JsonNode.Parse(await File.ReadAllTextAsync(timings))!.AsObject();
            var secondProject = inventory["projects"]!.AsArray()[1]!.AsObject();
            secondProject["slug"] = slug;
            secondProject["coverageFile"] = coverageFile;
            await File.WriteAllTextAsync(timings, inventory.ToJsonString());
        });

        Assert.Contains("noncanonical project coverage path", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CollectAsync_RejectsDirectoryInPlaceOfCanonicalRawReport()
    {
        var error = await CollectRejectedObservationAsync(changeCoverage: coverage =>
        {
            var report = ProjectReportPath(coverage, "beta");
            File.Delete(report);
            Directory.CreateDirectory(report);
            return Task.CompletedTask;
        });

        Assert.Contains("missing its canonical raw coverage report", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CollectAsync_RejectsEmptyCanonicalRawReport()
    {
        var error = await CollectRejectedObservationAsync(changeCoverage: coverage =>
            File.WriteAllTextAsync(ProjectReportPath(coverage, "beta"), ""));

        Assert.Contains("missing its canonical raw coverage report", error.Message, StringComparison.Ordinal);
    }

    [CoverageUnixFact]
    public async Task CollectAsync_RejectsLinkedCanonicalRawReport()
    {
        var error = await CollectRejectedObservationAsync(changeCoverage: async coverage =>
        {
            var target = TestPathUtils.PathUnder(Path.GetDirectoryName(coverage)!, "external-coverage.cobertura.xml");
            await File.WriteAllTextAsync(target, "<coverage />");
            var report = ProjectReportPath(coverage, "beta");
            File.Delete(report);
            File.CreateSymbolicLink(report, target);
        });

        Assert.Equal("Coverage timing reports cannot be linked or reparse points.", error.Message);
    }

    [CoverageUnixFact]
    public async Task CollectAsync_RejectsCanonicalReportThroughLinkedProjectDirectory()
    {
        var error = await CollectRejectedObservationAsync(changeCoverage: coverage =>
        {
            var projectDirectory = Path.GetDirectoryName(ProjectReportPath(coverage, "beta"))!;
            var moved = TestPathUtils.PathUnder(Path.GetDirectoryName(coverage)!, "moved-project");
            Directory.Move(projectDirectory, moved);
            Directory.CreateSymbolicLink(projectDirectory, moved);
            return Task.CompletedTask;
        });

        Assert.Equal("Coverage timing reports cannot be linked or reparse points.", error.Message);
    }

    [Fact]
    public async Task CollectAsync_RejectsEmptyObservationInventory()
    {
        var error = await CollectRejectedObservationAsync();

        Assert.Contains("exactly the None selector directory", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CollectAsync_RejectsObservationFromTheSelectedEarlierCollectionAttempt()
    {
        var error = await CollectRejectedObservationAsync(currentAttempt: "2", evidenceAttempt: 1,
            arrangeObservationInputs: directory =>
                Directory.CreateDirectory(TestPathUtils.PathUnder(directory, "observation-coverage-None-123-1")));

        Assert.Contains("exactly the None selector directory", error.Message, StringComparison.Ordinal);
    }

    private static async Task<InvalidDataException> CollectRejectedObservationAsync(
        Func<string, Task>? changeCoverage = null, Action<string>? arrangeObservationInputs = null,
        bool useInstalledCli = true, string currentAttempt = "1", int? evidenceAttempt = null)
    {
        using var fixture = new Fixture();
        var collection = TestPathUtils.PathUnder(fixture.Root, "collection");
        var coverage = TestPathUtils.PathUnder(collection, "coverage");
        var observationInputs = TestPathUtils.PathUnder(fixture.Root, "observation-inputs");
        Directory.CreateDirectory(observationInputs);
        arrangeObservationInputs?.Invoke(observationInputs);
        // Invalid project shards must reach the post-collection checks with a valid replay.
        if (changeCoverage is not null) fixture.WriteObservationReplay(observationInputs, currentAttempt);
        var candidate = TestPathUtils.PathUnder(fixture.Root, "appsurface");
        await File.WriteAllTextAsync(candidate, "installed candidate placeholder");
        var settings = new RepositoryCheckSettings(fixture.Root, fixture.Dotnet, collection)
        {
            CoverageCliPath = useInstalledCli ? candidate : null,
            ObservationCoverageDirectory = observationInputs,
            EvidenceAttempt = evidenceAttempt,
        };
        fixture.SdkResponses.Enqueue(ObservationCoverageSupplement.RequiredSdk);
        var collected = false;
        var collector = fixture.CreateWithSettings(settings, async (request, _) =>
        {
            Assert.Contains("--solution", request.Arguments);
            collected = true;
            await fixture.CompleteCommandAsync(request);
            await WriteCanonicalProjectReportsAsync(coverage);
            if (changeCoverage is not null)
                await changeCoverage(coverage);
            return Success();
        });

        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            WithWorkflowAsync(() => collector.CollectAsync(CancellationToken.None), fixture.Root, currentAttempt));

        Assert.Equal(changeCoverage is not null, collected);
        Assert.False(File.Exists(TestPathUtils.PathUnder(coverage, "collection-receipt.json")));
        Assert.Empty(fixture.Writer.WrittenArtifacts);
        return error;
    }

    private static async Task WriteCanonicalProjectReportsAsync(string coverage)
    {
        var timings = TestPathUtils.PathUnder(coverage, "timings.json");
        var inventory = JsonNode.Parse(await File.ReadAllTextAsync(timings))!.AsObject();
        var projects = inventory["projects"]!.AsArray();
        string[] slugs = ["alpha", "beta"];
        Assert.Equal(slugs.Length, projects.Count);
        for (var index = 0; index < slugs.Length; index++)
        {
            var slug = slugs[index];
            var project = projects[index]!.AsObject();
            project["slug"] = slug;
            project["coverageFile"] = $"projects/{slug}/coverage.cobertura.xml";
            var report = ProjectReportPath(coverage, slug);
            Directory.CreateDirectory(Path.GetDirectoryName(report)!);
            await File.WriteAllTextAsync(report, "<coverage />");
        }
        await File.WriteAllTextAsync(timings, inventory.ToJsonString());
    }

    private static string ProjectReportPath(string coverage, string slug)
        => TestPathUtils.PathUnder(coverage, "projects", slug, "coverage.cobertura.xml");

    private static async Task WithWorkflowAsync(Func<Task> action, string? observationWorkspace = null, string currentAttempt = "1")
    {
        var values = new Dictionary<string, string>
        { ["GITHUB_REPOSITORY"] = "forge-trust/AppSurface", ["GITHUB_RUN_ID"] = "123", ["GITHUB_RUN_ATTEMPT"] = currentAttempt };
        if (observationWorkspace is not null)
        {
            values["GITHUB_WORKSPACE"] = observationWorkspace;
            values["RUNNER_OS"] = "Linux";
            values["GITHUB_ACTIONS"] = "true";
        }
        var original = values.Keys.ToDictionary(key => key, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var (key, value) in values) Environment.SetEnvironmentVariable(key, value);
            await action();
        }
        finally
        {
            foreach (var (key, value) in original) Environment.SetEnvironmentVariable(key, value);
        }
    }

    private static SolutionCoverageRun CurrentSolutionCoverageRun() => new(
        Environment.GetEnvironmentVariable("GITHUB_REPOSITORY") ?? string.Empty,
        Environment.GetEnvironmentVariable("GITHUB_RUN_ID") ?? string.Empty,
        Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT") ?? string.Empty);

    [Fact]
    public async Task ProduceAsync_RejectsIncompleteFullSolutionInventory()
    {
        using var fixture = new Fixture();
        var producer = fixture.Create(async (request, _) =>
        {
            if (request.Arguments.Contains("run") && request.Arguments.Contains("coverage"))
                await fixture.WriteCoverageAsync(TestPathUtils.PathUnder(ValueAfter(request.Arguments, "--output"), "timings.json"), omitProject: true);
            return Success();
        });

        var result = await producer.ProduceAsync(fixture.Context, CancellationToken.None);

        Assert.Equal(EvidenceProducerOutcome.Failed, result.Outcome);
        Assert.Empty(result.SatisfiedAssertionIds);
        Assert.DoesNotContain(fixture.Writer.WrittenArtifacts, x => x.LogicalName == "aggregate-gate");
    }

    [Theory]
    [InlineData("result")]
    [InlineData("transcript")]
    [InlineData("both")]
    [InlineData("io")]
    public async Task ProduceAsync_ReportsUnavailableFailureArtifactsAndStillAttemptsEachSlot(string blocked)
    {
        using var fixture = new Fixture();
        var proof = Path.Join(fixture.Root, "artifacts", "proof");
        if (blocked == "io")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(proof)!);
            await File.WriteAllTextAsync(proof, "caller-owned");
        }
        else
            foreach (var name in new[] { "result", "transcript" }.Where(name => blocked == "both" || blocked == name))
                await fixture.Writer.WriteAsync(name, $"proof/{name}.json", System.Text.Encoding.UTF8.GetBytes("existing " + name));
        var producer = fixture.Create((_, _) => Task.FromResult(new EvidenceCommandResult(1, "", "private failure detail", 1)));

        var result = await producer.ProduceAsync(fixture.Context, CancellationToken.None);

        Assert.Equal(EvidenceProducerOutcome.Failed, result.Outcome);
        Assert.Empty(result.SatisfiedAssertionIds);
        Assert.Contains("failed during collection", result.Diagnostic);
        Assert.Contains("Failure artifacts unavailable:", result.Diagnostic);
        Assert.DoesNotContain(fixture.Root, result.Diagnostic);
        Assert.DoesNotContain("private failure detail", result.Diagnostic);
        if (blocked == "io")
        {
            Assert.Contains("result (IOException)", result.Diagnostic);
            Assert.Contains("transcript (IOException)", result.Diagnostic);
            Assert.Empty(fixture.Writer.WrittenArtifacts);
            Assert.Equal("caller-owned", await File.ReadAllTextAsync(proof));
        }
        else
        {
            Assert.Equal(2, fixture.Writer.WrittenArtifacts.Count);
            foreach (var name in new[] { "result", "transcript" })
            {
                var contents = await File.ReadAllTextAsync(Path.Join(proof, name + ".json"));
                if (blocked == "both" || blocked == name)
                {
                    Assert.Contains(name + " (InvalidOperationException)", result.Diagnostic);
                    Assert.Equal("existing " + name, contents);
                }
                else
                {
                    Assert.DoesNotContain(name + " (", result.Diagnostic);
                    using var document = JsonDocument.Parse(contents);
                    if (name == "result") Assert.False(document.RootElement.GetProperty("completed").GetBoolean());
                    else Assert.NotEmpty(document.RootElement.EnumerateArray());
                }
            }
        }
    }

    [Theory]
    [InlineData("missing-solution")]
    [InlineData("empty-inventory")]
    public async Task ProduceAsync_RejectsMissingOrEmptySolutionInventory(string defect)
    {
        using var fixture = new Fixture();
        var solution = TestPathUtils.PathUnder(fixture.Root, "ForgeTrust.AppSurface.slnx");
        if (defect == "missing-solution")
            File.Delete(solution);
        else
            new XDocument(new XElement("Solution")).Save(solution);

        var commands = new List<EvidenceCommandRequest>();
        var producer = fixture.Create((request, _) =>
        {
            commands.Add(request);
            return Task.FromResult(Success());
        });

        var result = await producer.ProduceAsync(fixture.Context, CancellationToken.None);

        await AssertFailedWithoutClaimsAsync(fixture, result, "settings");
        Assert.Empty(commands);
    }

    [Fact]
    public async Task ProduceAsync_RejectsNonFreshCoverageOutput()
    {
        using var fixture = new Fixture();
        var coverage = TestPathUtils.PathUnder(fixture.Output, "coverage");
        Directory.CreateDirectory(coverage);
        await File.WriteAllTextAsync(TestPathUtils.PathUnder(coverage, "stale.txt"), "stale output");
        var commands = new List<EvidenceCommandRequest>();
        var producer = fixture.Create((request, _) =>
        {
            commands.Add(request);
            return Task.FromResult(Success());
        });

        var result = await producer.ProduceAsync(fixture.Context, CancellationToken.None);

        await AssertFailedWithoutClaimsAsync(fixture, result, "settings");
        Assert.Empty(commands);
    }

    [Theory]
    [InlineData("debug-configuration")]
    [InlineData("wrong-coverage-driver")]
    [InlineData("failed-merge")]
    [InlineData("wrong-coverage-count")]
    [InlineData("wrong-project-inventory")]
    [InlineData("failed-project")]
    [InlineData("nonzero-project-exit")]
    [InlineData("missing-coverage-artifact")]
    [InlineData("malformed-project-exit-code")]
    [InlineData("malformed-json")]
    public async Task ProduceAsync_RejectsMalformedOrUnsuccessfulTimings(string defect)
    {
        using var fixture = new Fixture();
        var commands = new List<EvidenceCommandRequest>();
        var producer = fixture.Create(async (request, _) =>
        {
            commands.Add(request);
            await fixture.CompleteCommandAsync(request);
            if (request.Arguments.Contains("--solution"))
                await fixture.WriteCoverageAsync(TestPathUtils.PathUnder(fixture.Output, "coverage", "timings.json"), defect: defect);
            return Success();
        });

        var result = await producer.ProduceAsync(fixture.Context, CancellationToken.None);

        await AssertFailedWithoutClaimsAsync(fixture, result, "collection");
        Assert.Contains(commands, command => command.Arguments.Contains("--solution"));
        Assert.DoesNotContain(commands, command => command.Arguments.Contains("gate", StringComparer.Ordinal));
    }

    [Fact]
    public async Task ProduceAsync_RejectsChangedAggregateThresholds()
    {
        using var fixture = new Fixture();
        var producer = fixture.Create(async (request, _) =>
        {
            await fixture.CompleteCommandAsync(request, alterGate: request.Arguments.Contains("gate"));
            return Success();
        });

        var result = await producer.ProduceAsync(fixture.Context, CancellationToken.None);

        Assert.Equal(EvidenceProducerOutcome.Failed, result.Outcome);
        Assert.Contains("aggregate-gate", result.Diagnostic, StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Writer.WrittenArtifacts, x => x.LogicalName == "aggregate-gate");
    }

    [Theory]
    [InlineData("line-threshold")]
    [InlineData("branch-threshold")]
    [InlineData("line-percent")]
    [InlineData("branch-percent")]
    [InlineData("malformed-line-threshold")]
    [InlineData("malformed-line-percent")]
    [InlineData("failed-gate")]
    [InlineData("changed-tolerance")]
    public async Task ProduceAsync_RejectsMalformedAggregateGateThresholdsAndPercentages(string defect)
    {
        using var fixture = new Fixture();
        var producer = fixture.Create(async (request, _) =>
        {
            await fixture.CompleteCommandAsync(request);
            if (request.Arguments.Contains("gate", StringComparer.Ordinal))
                await fixture.WriteAggregateGateAsync(request, defect);
            return Success();
        });

        var result = await producer.ProduceAsync(fixture.Context, CancellationToken.None);

        await AssertFailedWithoutClaimsAsync(fixture, result, "aggregate-gate");
        Assert.Contains("aggregate-gate", result.Diagnostic, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("aggregate-gate", 0, false)]
    [InlineData("aggregate-gate", 1, false)]
    [InlineData("aggregate-gate", 0, true)]
    [InlineData("patch-gate", 0, true)]
    public async Task ProduceAsync_ValidatesTheBoundedGateBytesItPublishes(string gateDirectory, int excessBytes, bool changeVerdict)
    {
        const int maximumBytes = 2 * 1024 * 1024;
        using var fixture = new Fixture();
        var gate = TestPathUtils.PathUnder(fixture.Output, "coverage", gateDirectory, "coverage-gate.json");
        var sourceChecks = 0;
        var settings = new RepositoryCheckSettings(fixture.Root, fixture.Dotnet, fixture.Output,
            DiffFile: TestPathUtils.PathUnder(fixture.Root, "local.patch"))
        {
            VerifyLocalSourceAsync = async cancellationToken =>
            {
                if (++sourceChecks != 3) return;
                // The final source check occurs after gate validation but before artifact publication.
                if (changeVerdict)
                {
                    var json = await File.ReadAllTextAsync(gate, cancellationToken);
                    Assert.Contains("\"passed\":true", json, StringComparison.Ordinal);
                    await File.WriteAllTextAsync(gate, json.Replace("\"passed\":true", "\"passed\":false", StringComparison.Ordinal), cancellationToken);
                }
                var padding = maximumBytes + excessBytes - checked((int)new FileInfo(gate).Length);
                await File.AppendAllTextAsync(gate, new string(' ', padding), cancellationToken);
            },
        };
        var producer = fixture.CreateWithSettings(settings, async (request, _) =>
        {
            await fixture.CompleteCommandAsync(request);
            if (request.Arguments.Contains("--min-patch-line")) await fixture.WriteGateAsync(request, "success");
            return Success();
        });

        var result = await producer.ProduceAsync(fixture.Context, CancellationToken.None);

        Assert.Equal(3, sourceChecks);
        Assert.Equal(maximumBytes + excessBytes, new FileInfo(gate).Length);
        if (excessBytes > 0 || changeVerdict)
        {
            await AssertFailedWithoutClaimsAsync(fixture, result, "patch-gate");
            return;
        }

        Assert.Equal(EvidenceProducerOutcome.Passed, result.Outcome);
        var artifact = Assert.Single(fixture.Writer.WrittenArtifacts, artifact => artifact.LogicalName == gateDirectory);
        var published = await File.ReadAllBytesAsync(TestPathUtils.PathUnder(fixture.Root, "artifacts", "proof", gateDirectory + ".json"));
        Assert.Equal(await File.ReadAllBytesAsync(gate), published);
        Assert.Equal(maximumBytes, artifact.LengthBytes);
        var patchArtifact = Assert.Single(fixture.Writer.WrittenArtifacts, artifact => artifact.LogicalName == "patch-gate");
        using var resultDocument = JsonDocument.Parse(await File.ReadAllTextAsync(
            TestPathUtils.PathUnder(fixture.Root, "artifacts", "proof", "result.json")));
        Assert.Equal(patchArtifact.Sha256, resultDocument.RootElement.GetProperty("patchGateSha256").GetString());
    }

    [Theory]
    [InlineData("success")]
    [InlineData("zero-patch")]
    [InlineData("thresholds")]
    [InlineData("patch-line")]
    [InlineData("patch-branch")]
    public async Task ProduceAsync_ValidatesPatchGateFlagsAndThresholds(string defect)
    {
        using var fixture = new Fixture();
        var sourceChecks = 0;
        var settings = new RepositoryCheckSettings(fixture.Root, fixture.Dotnet, fixture.Output, DiffFile: TestPathUtils.PathUnder(fixture.Root, "local.patch"))
        { VerifyLocalSourceAsync = _ => { sourceChecks++; return Task.CompletedTask; } };
        await File.WriteAllTextAsync(settings.DiffFile!, "diff --git a/file.cs b/file.cs\n");
        EvidenceCommandRequest? patchRequest = null;
        var producer = fixture.CreateWithSettings(settings, async (request, _) =>
        {
            await fixture.CompleteCommandAsync(request);
            if (request.Arguments.Contains("gate") && request.Arguments.Contains("--min-patch-line"))
            {
                patchRequest = request;
                await fixture.WriteGateAsync(request, defect);
            }
            return Success();
        });

        var result = await producer.ProduceAsync(fixture.Context, CancellationToken.None);

        if (defect is "success" or "zero-patch")
        {
            Assert.Equal(3, sourceChecks);
            Assert.Equal(EvidenceProducerOutcome.Passed, result.Outcome);
            Assert.Equal(["coverage/solution-complete@1", "coverage/thresholds@1"], result.SatisfiedAssertionIds);
            Assert.Contains(fixture.Writer.WrittenArtifacts, artifact => artifact.LogicalName == "patch-gate");
        }
        else
        {
            Assert.Equal(EvidenceProducerOutcome.Failed, result.Outcome);
            Assert.Empty(result.SatisfiedAssertionIds);
        }
        Assert.NotNull(patchRequest);
        Assert.Contains("--diff-file", patchRequest!.Arguments);
        Assert.Equal("codecov", ValueAfter(patchRequest.Arguments, "--patch-line-mode"));
        Assert.Equal("95", ValueAfter(patchRequest.Arguments, "--min-patch-line"));
        Assert.Equal("85", ValueAfter(patchRequest.Arguments, "--min-patch-branch"));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task ProduceAsync_FailsCommandFailureOrTruncation(bool truncate, bool nonzero)
    {
        using var fixture = new Fixture();
        var producer = fixture.Create(async (request, _) =>
        {
            await fixture.CompleteCommandAsync(request);
            return new EvidenceCommandResult(nonzero ? 1 : 0, "", "", 1) { OutputTruncated = truncate };
        });

        var result = await producer.ProduceAsync(fixture.Context, CancellationToken.None);

        Assert.Equal(EvidenceProducerOutcome.Failed, result.Outcome);
        Assert.Empty(result.SatisfiedAssertionIds);
    }

    [Fact]
    public async Task ProduceAsync_PropagatesCallerCancellation()
    {
        using var fixture = new Fixture();
        using var cancellation = new CancellationTokenSource();
        var producer = fixture.Create((_, token) =>
        {
            cancellation.Cancel();
            return Task.FromCanceled<EvidenceCommandResult>(token);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => producer.ProduceAsync(fixture.Context, cancellation.Token).AsTask());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProduceAsync_RejectsDirtySourceBeforeCollection(bool native)
    {
        using var fixture = new Fixture();
        fixture.GitStatusResponses.Enqueue(" M src/Changed.cs\n");
        var commands = new List<EvidenceCommandRequest>();
        var settings = native
            ? fixture.NativeSettings(diffBase: "base-commit")
            : new RepositoryCheckSettings(fixture.Root, fixture.Dotnet, fixture.Output, DiffBase: "base-commit");
        var producer = fixture.CreateWithSettings(settings, async (request, _) =>
        {
            commands.Add(request);
            await fixture.CompleteCommandAsync(request);
            if (request.Arguments.Contains("--min-patch-line")) await fixture.WriteGateAsync(request, "success");
            return Success();
        });

        var result = await producer.ProduceAsync(fixture.Context, CancellationToken.None);

        Assert.Equal(EvidenceProducerOutcome.Failed, result.Outcome);
        Assert.Empty(result.SatisfiedAssertionIds);
        Assert.DoesNotContain(commands, command => command.Arguments.Contains("coverage"));
        Assert.Single(fixture.GitCommands, command => command.Arguments.Contains("status"));
        Assert.DoesNotContain(fixture.Writer.WrittenArtifacts, artifact => artifact.LogicalName is "aggregate-gate" or "patch-gate");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ProduceAsync_RejectsSourceDirtiedByCollectionBeforeGatesOrClaim(bool native) =>
        WithWorkflowAsync(async () =>
        {
            using var fixture = new Fixture();
            fixture.GitStatusResponses.Enqueue(string.Empty);
            fixture.GitStatusResponses.Enqueue("?? src/GeneratedSource.cs\n");
            var commands = new List<EvidenceCommandRequest>();
            var settings = native
                ? fixture.NativeSettings(diffBase: "base-commit")
                : new RepositoryCheckSettings(fixture.Root, fixture.Dotnet, fixture.Output, DiffBase: "base-commit");
            var producer = fixture.CreateWithSettings(settings, async (request, _) =>
            {
                commands.Add(request);
                await fixture.CompleteCommandAsync(request);
                if (request.Arguments.Contains("--min-patch-line")) await fixture.WriteGateAsync(request, "success");
                return Success();
            });

            var result = await producer.ProduceAsync(fixture.Context, CancellationToken.None);

            Assert.Equal(EvidenceProducerOutcome.Failed, result.Outcome);
            Assert.Empty(result.SatisfiedAssertionIds);
            Assert.Contains(commands, command => command.Arguments.Contains("coverage"));
            Assert.Equal(2, fixture.GitCommands.Count(command => command.Arguments.Contains("status")));
            Assert.DoesNotContain(commands, command => command.Arguments.Contains("gate", StringComparer.Ordinal));
            Assert.DoesNotContain(fixture.Writer.WrittenArtifacts, artifact => artifact.LogicalName is "aggregate-gate" or "patch-gate");
        });

    [Theory]
    [InlineData(null, null)]
    [InlineData("base-commit", "local.patch")]
    public async Task ProduceAsync_RejectsInvalidNativeFanInConfiguration(string? diffBase, string? diffFile)
    {
        using var fixture = new Fixture();
        var settings = fixture.NativeSettings(diffBase, diffFile is null ? null : TestPathUtils.PathUnder(fixture.Root, diffFile));
        var commands = new List<EvidenceCommandRequest>();
        var producer = fixture.CreateWithSettings(settings, (request, _) =>
        {
            commands.Add(request);
            return Task.FromResult(Success());
        });

        var result = await producer.ProduceAsync(fixture.Context, CancellationToken.None);

        Assert.Equal(EvidenceProducerOutcome.Failed, result.Outcome);
        Assert.Empty(result.SatisfiedAssertionIds);
        Assert.Empty(commands);
    }

    [Fact]
    public async Task ProduceAsync_RejectsCollectedCiCoverageForLocalPatch()
    {
        using var fixture = new Fixture();
        await WithWorkflowAsync(async () =>
        {
            var collection = TestPathUtils.PathUnder(fixture.Root, "collection");
            var collector = fixture.CreateWithSettings(new RepositoryCheckSettings(fixture.Root, fixture.Dotnet, collection),
                async (request, _) =>
                {
                    await fixture.CompleteCommandAsync(request);
                    return Success();
                });
            await collector.CollectAsync(CancellationToken.None);
            var settings = new RepositoryCheckSettings(fixture.Root, fixture.Dotnet, fixture.Output,
                DiffFile: TestPathUtils.PathUnder(fixture.Root, "local.patch"))
            {
                CoverageCollectionDirectory = collection,
                VerifyLocalSourceAsync = _ => Task.CompletedTask,
            };
            var commands = new List<EvidenceCommandRequest>();
            var producer = fixture.CreateWithSettings(settings, async (request, _) =>
            {
                commands.Add(request);
                await fixture.CompleteCommandAsync(request);
                return Success();
            });

            var result = await producer.ProduceAsync(fixture.Context, CancellationToken.None);

            await AssertFailedWithoutClaimsAsync(fixture, result, "collection");
            Assert.DoesNotContain(commands, command => command.Arguments.Contains("--solution") || command.Arguments.Contains("gate"));
        });
    }

    [Fact]
    public async Task ProduceAsync_RejectsPatchOverrideWithoutLocalSourceVerification()
    {
        using var fixture = new Fixture();
        var settings = new RepositoryCheckSettings(fixture.Root, fixture.Dotnet, fixture.Output,
            DiffFile: TestPathUtils.PathUnder(fixture.Root, "local.patch"));
        var commands = new List<EvidenceCommandRequest>();
        var producer = fixture.CreateWithSettings(settings, async (request, _) =>
        {
            commands.Add(request);
            await fixture.CompleteCommandAsync(request);
            if (request.Arguments.Contains("--min-patch-line")) await fixture.WriteGateAsync(request, "success");
            return Success();
        });

        var result = await producer.ProduceAsync(fixture.Context, CancellationToken.None);

        Assert.Equal(EvidenceProducerOutcome.Failed, result.Outcome);
        Assert.Empty(commands);
        Assert.Empty(result.SatisfiedAssertionIds);
    }

    [Fact]
    public async Task ProduceAsync_RejectsSourceDirtiedByGateBeforePublishingClaim()
    {
        using var fixture = new Fixture();
        fixture.GitStatusResponses.Enqueue(string.Empty);
        fixture.GitStatusResponses.Enqueue(string.Empty);
        fixture.GitStatusResponses.Enqueue(" M src/Changed.cs\n");
        var producer = fixture.Create(async (request, _) =>
        {
            await fixture.CompleteCommandAsync(request);
            return Success();
        });

        var result = await producer.ProduceAsync(fixture.Context, CancellationToken.None);

        Assert.Equal(EvidenceProducerOutcome.Failed, result.Outcome);
        Assert.Equal(3, fixture.GitCommands.Count(command => command.Arguments.Contains("status")));
        Assert.Empty(result.SatisfiedAssertionIds);
        Assert.DoesNotContain(fixture.Writer.WrittenArtifacts, artifact => artifact.LogicalName == "aggregate-gate");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task ProduceAsync_RejectsLocalSourceDriftAtEachCheckpoint(int failingCheckpoint)
    {
        using var fixture = new Fixture();
        var sourceChecks = 0;
        var settings = new RepositoryCheckSettings(fixture.Root, fixture.Dotnet, fixture.Output,
            DiffFile: TestPathUtils.PathUnder(fixture.Root, "local.patch"))
        {
            VerifyLocalSourceAsync = _ => ++sourceChecks == failingCheckpoint
                ? Task.FromException(new InvalidOperationException("Local source changed."))
                : Task.CompletedTask,
        };
        var commands = new List<EvidenceCommandRequest>();
        var producer = fixture.CreateWithSettings(settings, async (request, _) =>
        {
            commands.Add(request);
            await fixture.CompleteCommandAsync(request);
            if (request.Arguments.Contains("--min-patch-line")) await fixture.WriteGateAsync(request, "success");
            return Success();
        });

        var result = await producer.ProduceAsync(fixture.Context, CancellationToken.None);

        Assert.Equal(EvidenceProducerOutcome.Failed, result.Outcome);
        Assert.Equal(failingCheckpoint, sourceChecks);
        Assert.Equal(failingCheckpoint > 1, commands.Any(command => command.Arguments.Contains("--solution")));
        Assert.Equal(failingCheckpoint > 2, commands.Any(command => command.Arguments.Contains("gate")));
        Assert.Empty(result.SatisfiedAssertionIds);
        Assert.DoesNotContain(fixture.Writer.WrittenArtifacts, artifact => artifact.LogicalName is "aggregate-gate" or "patch-gate");
    }

    [Theory]
    [InlineData("commit")]
    [InlineData("tree")]
    [InlineData("sdk")]
    public async Task ProduceAsync_RejectsInvalidRepositoryOrSdkIdentity(string identity)
    {
        using var fixture = new Fixture();
        switch (identity)
        {
            case "commit":
                fixture.HeadResponses.Enqueue("short-commit");
                break;
            case "tree":
                fixture.TreeResponses.Enqueue("short-tree");
                break;
            case "sdk":
                fixture.SdkResponses.Enqueue(string.Empty);
                break;
            default:
                throw new InvalidOperationException($"Unknown identity defect: {identity}");
        }

        var commands = new List<EvidenceCommandRequest>();
        var producer = fixture.Create((request, _) =>
        {
            commands.Add(request);
            return Task.FromResult(Success());
        });

        var result = await producer.ProduceAsync(fixture.Context, CancellationToken.None);

        await AssertFailedWithoutClaimsAsync(fixture, result, "identity");
        Assert.DoesNotContain(commands, command => command.Arguments.Contains("--solution"));
    }

    [Fact]
    public async Task ProduceAsync_RejectsNonHexTreeBeforeCollection()
    {
        using var fixture = new Fixture();
        fixture.TreeResponses.Enqueue(new string('z', 40));
        var commands = new List<EvidenceCommandRequest>();
        var producer = fixture.Create((request, _) =>
        {
            commands.Add(request);
            return Task.FromResult(Success());
        });

        var result = await producer.ProduceAsync(fixture.Context, CancellationToken.None);

        await AssertFailedWithoutClaimsAsync(fixture, result, "identity");
        Assert.Empty(commands);
        Assert.DoesNotContain(fixture.GitCommands, command => command.Arguments.Contains("status"));
        Assert.False(Directory.Exists(TestPathUtils.PathUnder(fixture.Output, "coverage")));
    }

    [Fact]
    public async Task CollectAsync_RejectsNonHexTreeBeforeCollection()
    {
        using var fixture = new Fixture();
        fixture.TreeResponses.Enqueue(new string('z', 40));
        await WithWorkflowAsync(async () =>
        {
            var collection = TestPathUtils.PathUnder(fixture.Root, "collection");
            var collector = fixture.CreateWithSettings(new RepositoryCheckSettings(fixture.Root, fixture.Dotnet, collection),
                (_, _) => throw new Xunit.Sdk.XunitException("An invalid tree must not start collection."));

            var error = await Assert.ThrowsAsync<InvalidDataException>(() => collector.CollectAsync(CancellationToken.None));

            Assert.Equal("Coverage collection identity is invalid.", error.Message);
            Assert.DoesNotContain(fixture.GitCommands, command => command.Arguments.Contains("status"));
            Assert.False(Directory.Exists(collection));
            Assert.Empty(fixture.Writer.WrittenArtifacts);
        });
    }

    [Fact]
    public async Task ProduceAsync_RejectsHeadChangeBeforeNativeCollection()
    {
        using var fixture = new Fixture();
        fixture.HeadResponses.Enqueue(Fixture.Commit);
        fixture.HeadResponses.Enqueue(new string('c', 40));
        var commands = new List<EvidenceCommandRequest>();
        var producer = fixture.CreateWithSettings(fixture.NativeSettings("base-commit"), (request, _) =>
        {
            commands.Add(request);
            return Task.FromResult(Success());
        });

        var result = await producer.ProduceAsync(fixture.Context, CancellationToken.None);

        Assert.Equal(EvidenceProducerOutcome.Failed, result.Outcome);
        Assert.Empty(result.SatisfiedAssertionIds);
        Assert.DoesNotContain(commands, command => command.Arguments.Contains("coverage"));
    }

    [Fact]
    public async Task ProduceAsync_PropagatesSelectedDotnetHostEnvironmentToCommands()
    {
        using var fixture = new Fixture();
        var commands = new List<EvidenceCommandRequest>();
        var producer = fixture.Create(async (request, _) =>
        {
            commands.Add(request);
            await fixture.CompleteCommandAsync(request);
            return Success();
        });

        var result = await producer.ProduceAsync(fixture.Context, CancellationToken.None);

        Assert.Equal(EvidenceProducerOutcome.Passed, result.Outcome);
        var coverage = Assert.Single(commands, command => command.Arguments.Contains("--solution"));
        Assert.Equal(fixture.Dotnet, coverage.Environment!["DOTNET_HOST_PATH"]);
        Assert.StartsWith(Path.GetDirectoryName(fixture.Dotnet) + Path.PathSeparator, coverage.Environment["PATH"]!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProduceAsync_RejectsBaselineOnlyCapturesWhenKeycloakIsSelected()
    {
        using var fixture = new Fixture();
        await WithWorkflowAsync(async () =>
        {
            await fixture.CreateKeycloakCompilerInputsAsync();
            var settings = fixture.NativeSettings(NativeV3DiffBase) with { NativeCoverageContractVersion = 3 };
            fixture.CreateNativeCaptureManifests(settings);
            var commands = new List<EvidenceCommandRequest>();
            var producer = fixture.CreateWithSettings(settings with { IncludeKeycloakNativeCoverage = true }, async (request, _) =>
            {
                commands.Add(request);
                if (request.Arguments.Contains("fanin"))
                {
                    Assert.Equal("true", ValueAfter(request.Arguments, "--include-keycloak-native"));
                    var error = Assert.Throws<InvalidDataException>(() => CoverageFanInNativeInputs.Discover(
                        ValueAfter(request.Arguments, "--native-inputs"),
                        NativeCoverageProducerInventory.Create(includeKeycloak: true).Select(entry => entry.Id)));
                    Assert.Equal("Native manifest inventory is incomplete.", error.Message);
                    return new EvidenceCommandResult(1, "", error.Message, 1);
                }
                await fixture.CompleteCommandAsync(request);
                return Success();
            });

            var result = await producer.ProduceAsync(fixture.Context, CancellationToken.None);

            await AssertFailedWithoutClaimsAsync(fixture, result, "native-fan-in");
            Assert.Single(commands, command => command.Arguments.Contains("gate"));
            Assert.Single(commands, command => command.Arguments.Contains("fanin"));
        });
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("1", 2)]
    public Task ProduceAsync_RejectsInvalidNativeWorkflowProvenanceBeforeCollection(string? currentAttempt, int? selectedAttempt) =>
        WithWorkflowAsync(async () =>
        {
            using var fixture = new Fixture();
            Environment.SetEnvironmentVariable("GITHUB_RUN_ATTEMPT", currentAttempt);
            var commands = new List<EvidenceCommandRequest>();
            var settings = fixture.NativeSettings("base-commit") with { EvidenceAttempt = selectedAttempt };
            var producer = fixture.CreateWithSettings(settings, (request, _) =>
            {
                commands.Add(request);
                return Task.FromResult(Success());
            });

            var result = await producer.ProduceAsync(fixture.Context, CancellationToken.None);

            await AssertFailedWithoutClaimsAsync(fixture, result, "native-fan-in");
            Assert.Empty(commands);
            Assert.False(Directory.Exists(TestPathUtils.PathUnder(fixture.Output, "coverage")));
            Assert.False(Directory.Exists(TestPathUtils.PathUnder(fixture.Output, "coverage-fanin")));
        });

    [Theory]
    [InlineData("success")]
    [InlineData("missing-verify")]
    [InlineData("not-verified")]
    [InlineData("not-accepted")]
    [InlineData("delivery-failed")]
    [InlineData("terminal-at-byte-limit")]
    [InlineData("terminal-over-byte-limit")]
    [InlineData("historical")]
    [InlineData("wrong-policy")]
    [InlineData("wrong-source")]
    [InlineData("wrong-receipt-version")]
    [InlineData("wrong-run")]
    [InlineData("selected-attempt-1")]
    [InlineData("unselected-attempt-2")]
    [InlineData("altered-gate")]
    [InlineData("staged-patch-edited")]
    [InlineData("failed-aggregate")]
    [InlineData("failed-patch")]
    public async Task ProduceAsync_RequiresDeliveredNativeV2AcceptanceAndIndependentVerification(string defect)
    {
        using var fixture = new Fixture();
        var values = new Dictionary<string, string?>
        {
            ["GITHUB_REPOSITORY"] = "forge-trust/appsurface",
            ["GITHUB_RUN_ID"] = "12345",
            ["GITHUB_RUN_ATTEMPT"] = "2",
        };
        var previous = values.Keys.ToDictionary(key => key, Environment.GetEnvironmentVariable);
        foreach (var (key, value) in values) Environment.SetEnvironmentVariable(key, value);
        try
        {
            var settings = fixture.NativeSettings("base-commit") with
            {
                EvidenceAttempt = defect is "selected-attempt-1" or "unselected-attempt-2" ? 1 : null,
            };
            if (defect == "staged-patch-edited")
            {
                var patch = TestPathUtils.PathUnder(fixture.Output, "coverage", "patch-gate", "coverage-gate.json");
                fixture.BeforeGitStatusAsync = cancellationToken => File.Exists(patch)
                    ? File.AppendAllTextAsync(patch, " ", cancellationToken)
                    : Task.CompletedTask;
            }
            foreach (var platform in new[] { "linux", "windows", "darwin" })
                Directory.CreateDirectory(Path.Join(settings.NativeCoverageDirectory!, platform));
            var commands = new List<EvidenceCommandRequest>();
            var producer = fixture.CreateWithSettings(settings, async (request, _) =>
            {
                commands.Add(request);
                if (request.Arguments.Contains("fanin"))
                {
                    Assert.Equal(fixture.Dotnet, request.FileName);
                    Assert.Equal(settings.CoverageCliPath, ValueAfter(request.Arguments, "--cli"));
                    Assert.Equal(settings.DiffBase, ValueAfter(request.Arguments, "--diff-base"));
                    Assert.Equal(settings.NativeCoverageDirectory, ValueAfter(request.Arguments, "--native-inputs"));
                    if (defect is "selected-attempt-1" or "unselected-attempt-2")
                        Assert.Equal("1", ValueAfter(request.Arguments, "--attempt"));
                    await fixture.WriteNativeV2ProofAsync(ValueAfter(request.Arguments, "--output"),
                        defect == "staged-patch-edited" ? "success" : defect);
                }
                else
                {
                    Assert.Equal(settings.CoverageCliPath, request.FileName);
                    await fixture.CompleteCommandAsync(request);
                }
                return Success();
            });
            var result = await producer.ProduceAsync(fixture.Context, CancellationToken.None);
            Assert.Single(commands, command => command.Arguments.Contains("--solution"));
            Assert.Single(commands, command => command.Arguments.Contains("fanin"));
            if (defect is "selected-attempt-1" or "unselected-attempt-2")
            {
                using var acceptance = JsonDocument.Parse(await File.ReadAllBytesAsync(
                    TestPathUtils.PathUnder(fixture.Output, "coverage-fanin", "accepted", "acceptance.json")));
                Assert.Equal(defect == "selected-attempt-1" ? 1 : 2,
                    acceptance.RootElement.GetProperty("run").GetProperty("attempt").GetInt32());
            }
            if (defect is "success" or "selected-attempt-1" or "terminal-at-byte-limit")
            {
                Assert.Equal(EvidenceProducerOutcome.Passed, result.Outcome);
                Assert.Equal(["coverage/solution-complete@1", "coverage/thresholds@1"], result.SatisfiedAssertionIds);
                Assert.Contains(fixture.Writer.WrittenArtifacts, artifact => artifact.LogicalName == "aggregate-gate");
                var patch = Assert.Single(fixture.Writer.WrittenArtifacts, artifact => artifact.LogicalName == "patch-gate");
                using var proof = JsonDocument.Parse(await File.ReadAllTextAsync(
                    TestPathUtils.PathUnder(fixture.Root, "artifacts", "proof", "result.json")));
                var accepted = TestPathUtils.PathUnder(fixture.Output, "coverage-fanin", "accepted");
                using var acceptance = JsonDocument.Parse(await File.ReadAllBytesAsync(TestPathUtils.PathUnder(accepted, "acceptance.json")));
                Assert.Equal(acceptance.RootElement.GetProperty("composedGateSha256").GetString(), patch.Sha256);
                Assert.Equal(patch.Sha256, proof.RootElement.GetProperty("patchGateSha256").GetString());
                Assert.Equal(EvidenceDigest.Sha256(await File.ReadAllBytesAsync(TestPathUtils.PathUnder(accepted, "acceptance.json"))),
                    proof.RootElement.GetProperty("nativeFanInProofSha256").GetString());
            }
            else await AssertFailedWithoutClaimsAsync(fixture, result, "native-fan-in");
        }
        finally { foreach (var (key, value) in previous) Environment.SetEnvironmentVariable(key, value); }
    }

    [Theory]
    [InlineData("measured", false)]
    [InlineData("measured", true)]
    [InlineData("both-not-applicable", false)]
    [InlineData("mixed", false)]
    [InlineData("exact-thresholds", false)]
    [InlineData("repeating-ratio", false)]
    [InlineData("primary-below-threshold", false)]
    public async Task ProduceAsync_AcceptsVerifiedNativeV3ApplicabilityAndComposedThresholds(string scenario, bool includeKeycloak)
    {
        using var fixture = new Fixture();
        await WithWorkflowAsync(async () =>
        {
            var settings = fixture.NativeSettings(NativeV3DiffBase) with
            {
                NativeCoverageContractVersion = 3,
                IncludeKeycloakNativeCoverage = includeKeycloak,
            };
            if (includeKeycloak) await fixture.CreateKeycloakCompilerInputsAsync();
            var downloadRoot = TestPathUtils.PathUnder(settings.NativeCoverageDirectory!, "download");
            fixture.CreateNativeCaptureManifests(settings with { NativeCoverageDirectory = downloadRoot });
            var commands = new List<EvidenceCommandRequest>();
            var producer = fixture.CreateWithSettings(settings, async (request, _) =>
            {
                commands.Add(request);
                if (request.Arguments.Contains("fanin"))
                {
                    Assert.Equal(fixture.Dotnet, request.FileName);
                    Assert.Equal(settings.CoverageCliPath, ValueAfter(request.Arguments, "--cli"));
                    Assert.Equal(NativeV3DiffBase, ValueAfter(request.Arguments, "--diff-base"));
                    var nativeInputs = ValueAfter(request.Arguments, "--native-inputs");
                    Assert.Equal(settings.NativeCoverageDirectory, nativeInputs);
                    var captures = CoverageFanInNativeInputs.Discover(nativeInputs,
                        NativeCoverageProducerInventory.Create(includeKeycloak).Select(entry => entry.Id));
                    Assert.Equal(includeKeycloak ? 5 : 3, captures.Count);
                    Assert.All(captures, capture => Assert.Equal(
                        TestPathUtils.PathUnder(downloadRoot, capture.Key, "capture"), capture.Value.Directory));
                    Assert.Equal("3", ValueAfter(request.Arguments, "--contract-version"));
                    Assert.Equal("appsurface-visual-baseline-png-v1", ValueAfter(request.Arguments, "--diff-policy-id"));
                    await fixture.WriteNativeV3ProofAsync(ValueAfter(request.Arguments, "--output"), scenario,
                        includeKeycloak
                            ? CoverageFanInReportProfiles.CoverletCoberturaAsync
                            : CoverageFanInReportProfiles.CoverletCobertura);
                }
                else await fixture.CompleteCommandAsync(request);
                return Success();
            });

            var result = await producer.ProduceAsync(fixture.Context, CancellationToken.None);

            Assert.Equal(EvidenceProducerOutcome.Passed, result.Outcome);
            Assert.Equal(["coverage/solution-complete@1", "coverage/thresholds@1"], result.SatisfiedAssertionIds);
            Assert.Single(commands, command => command.Arguments.Contains("--solution"));
            var fanIn = Assert.Single(commands, command => command.Arguments.Contains("fanin"));
            Assert.Equal("3", ValueAfter(fanIn.Arguments, "--contract-version"));
            Assert.Equal(NativeV3DiffBase, ValueAfter(fanIn.Arguments, "--diff-base"));
            Assert.Equal("appsurface-visual-baseline-png-v1", ValueAfter(fanIn.Arguments, "--diff-policy-id"));
            if (includeKeycloak)
                Assert.Equal("true", ValueAfter(fanIn.Arguments, "--include-keycloak-native"));
            else
                Assert.DoesNotContain("--include-keycloak-native", fanIn.Arguments);

            var fanInOutput = Path.Join(fixture.Output, "coverage-fanin");
            using var applicability = JsonDocument.Parse(await File.ReadAllBytesAsync(
                Path.Join(fanInOutput, "accepted", "patch-applicability.json")));
            var claim = applicability.RootElement;
            Assert.Equal(3, claim.GetProperty("schemaVersion").GetInt32());
            Assert.Equal(includeKeycloak
                    ? CoverageFanInReportProfiles.CoverletCoberturaAsync
                    : CoverageFanInReportProfiles.CoverletCobertura,
                claim.GetProperty("reportProfileId").GetString());
            using (var metadata = JsonDocument.Parse(await File.ReadAllBytesAsync(
                Path.Join(fanInOutput, "accepted", "diff-metadata.json"))))
                Assert.Equal("appsurface-visual-baseline-png-v1", metadata.RootElement.GetProperty("diffPolicyId").GetString());
            if (scenario == "both-not-applicable")
                foreach (var set in new[] { "primary", "composed" })
                    foreach (var metric in new[] { "line", "branch" }.Select(claim.GetProperty(set).GetProperty))
                    {
                        Assert.Equal("notApplicable", metric.GetProperty("outcome").GetString());
                        Assert.Equal("no-reported-patch-points", metric.GetProperty("reason").GetString());
                        Assert.Equal(0, metric.GetProperty("measurable").GetInt32());
                        Assert.Equal(0, metric.GetProperty("covered").GetInt32());
                        Assert.Equal(JsonValueKind.Null, metric.GetProperty("percent").ValueKind);
                    }
            if (scenario == "mixed")
            {
                Assert.Equal("measured", claim.GetProperty("primary").GetProperty("line").GetProperty("outcome").GetString());
                Assert.Equal("notApplicable", claim.GetProperty("primary").GetProperty("branch").GetProperty("outcome").GetString());
                Assert.Equal("measured", claim.GetProperty("composed").GetProperty("line").GetProperty("outcome").GetString());
                Assert.Equal("measured", claim.GetProperty("composed").GetProperty("branch").GetProperty("outcome").GetString());
            }
            if (scenario == "exact-thresholds")
            {
                var composed = claim.GetProperty("composed");
                Assert.Equal(94.5m, composed.GetProperty("line").GetProperty("percent").GetDecimal());
                Assert.Equal(84.5m, composed.GetProperty("branch").GetProperty("percent").GetDecimal());
            }
            if (scenario == "repeating-ratio")
                Assert.Equal(95.2381m, claim.GetProperty("primary").GetProperty("line").GetProperty("percent").GetDecimal());
            if (scenario == "primary-below-threshold")
            {
                Assert.True(claim.GetProperty("primary").GetProperty("line").GetProperty("percent").GetDecimal() < 94.5m);
                Assert.True(claim.GetProperty("composed").GetProperty("line").GetProperty("percent").GetDecimal() >= 94.5m);
            }

            foreach (var operation in new[] { "accept", "verify" })
            {
                using var terminal = JsonDocument.Parse(await File.ReadAllBytesAsync(
                    TestPathUtils.PathUnder(fanInOutput, operation + "-result.json")));
                Assert.Equal(3, terminal.RootElement.GetProperty("schemaVersion").GetInt32());
                Assert.Equal("succeeded", terminal.RootElement.GetProperty("result").GetProperty("outcome").GetString());
            }
            using var producerResult = JsonDocument.Parse(await File.ReadAllBytesAsync(
                Path.Join(fixture.Root, "artifacts", "proof", "result.json")));
            Assert.Equal(3, producerResult.RootElement.GetProperty("nativeFanInContractVersion").GetInt32());
            Assert.Equal(64, producerResult.RootElement.GetProperty("nativeFanInProofSha256").GetString()!.Length);
            Assert.Contains(fixture.Writer.WrittenArtifacts, artifact => artifact.LogicalName == "patch-gate");
        });
    }

    [Theory]
    [InlineData("wrong-terminal-version")]
    [InlineData("wrong-acceptance-version")]
    [InlineData("wrong-acceptance-intent")]
    [InlineData("missing-verify")]
    [InlineData("not-verified")]
    [InlineData("unverified")]
    [InlineData("wrong-result-outcome")]
    [InlineData("false-not-applicable-measured")]
    [InlineData("invalid-primary-not-applicable")]
    [InlineData("invalid-primary-metric")]
    [InlineData("invalid-composed-not-applicable")]
    [InlineData("invalid-composed-metric")]
    [InlineData("below-threshold")]
    [InlineData("result-primary-mismatch")]
    [InlineData("result-composed-mismatch")]
    [InlineData("primary-report-mismatch")]
    [InlineData("composed-report-mismatch")]
    [InlineData("tampered-applicability")]
    [InlineData("tampered-diff")]
    [InlineData("tampered-diff-metadata")]
    [InlineData("tampered-primary-gate")]
    [InlineData("tampered-composed-gate")]
    [InlineData("tampered-composition-receipt")]
    [InlineData("metadata-schema-version")]
    [InlineData("metadata-requested-base")]
    [InlineData("metadata-head-commit")]
    [InlineData("wrong-diff-policy")]
    [InlineData("metadata-merge-base-short")]
    [InlineData("metadata-merge-base-invalid-hex")]
    [InlineData("metadata-diff-policy")]
    [InlineData("metadata-diff-sha256")]
    [InlineData("applicability-schema-version")]
    [InlineData("applicability-report-profile")]
    [InlineData("applicability-policy-digest")]
    [InlineData("applicability-source")]
    [InlineData("applicability-run")]
    [InlineData("applicability-diff-sha256")]
    [InlineData("applicability-diff-metadata-sha256")]
    [InlineData("negative-changed-lines")]
    [InlineData("negative-covered-lines")]
    public async Task ProduceAsync_RejectsInvalidOrTamperedNativeV3ApplicabilityEvidence(string defect)
    {
        using var fixture = new Fixture();
        await WithWorkflowAsync(async () =>
        {
            var settings = fixture.NativeSettings(NativeV3DiffBase) with { NativeCoverageContractVersion = 3 };
            fixture.CreateNativeCaptureManifests(settings);
            var commands = new List<EvidenceCommandRequest>();
            var producer = fixture.CreateWithSettings(settings, async (request, _) =>
            {
                commands.Add(request);
                if (request.Arguments.Contains("fanin"))
                {
                    Assert.Equal("appsurface-visual-baseline-png-v1", ValueAfter(request.Arguments, "--diff-policy-id"));
                    await fixture.WriteNativeV3ProofAsync(ValueAfter(request.Arguments, "--output"), defect);
                }
                else await fixture.CompleteCommandAsync(request);
                return Success();
            });

            var result = await producer.ProduceAsync(fixture.Context, CancellationToken.None);

            await AssertFailedWithoutClaimsAsync(fixture, result, "native-fan-in");
            Assert.Single(commands, command => command.Arguments.Contains("--solution"));
            var fanIn = Assert.Single(commands, command => command.Arguments.Contains("fanin"));
            Assert.Equal("3", ValueAfter(fanIn.Arguments, "--contract-version"));
            Assert.Equal("appsurface-visual-baseline-png-v1", ValueAfter(fanIn.Arguments, "--diff-policy-id"));
            Assert.Contains(fixture.Writer.WrittenArtifacts, artifact => artifact.LogicalName == "result");
        });
    }

    [Theory]
    [InlineData(3, true, null)]
    [InlineData(3, true, "main")]
    [InlineData(3, true, "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData(3, true, "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData(3, true, "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData(3, true, "cccccccccccccccccccccccccccccccccccccccg")]
    [InlineData(3, false, NativeV3DiffBase)]
    [InlineData(4, true, NativeV3DiffBase)]
    public async Task ProduceAsync_RejectsUnsupportedNativeContractOrMissingV3Prerequisites(
        int contractVersion, bool withCaptures, string? diffBase)
    {
        using var fixture = new Fixture();
        var settings = fixture.NativeSettings(diffBase) with { NativeCoverageContractVersion = contractVersion };
        if (withCaptures)
            fixture.CreateNativeCaptureManifests(settings);
        else
            settings = settings with { NativeCoverageDirectory = null };
        var commands = new List<EvidenceCommandRequest>();
        var producer = fixture.CreateWithSettings(settings, (request, _) =>
        {
            commands.Add(request);
            return Task.FromResult(Success());
        });

        var result = await producer.ProduceAsync(fixture.Context, CancellationToken.None);

        await AssertFailedWithoutClaimsAsync(fixture, result, "settings");
        Assert.Empty(commands);
    }

    [Theory]
    [InlineData("Linux", "linux", false)]
    [InlineData("Windows", "windows", false)]
    [InlineData("FreeBSD", "darwin", false)]
    [InlineData("Linux", "linux", true)]
    public async Task ProduceAsync_PassesNativeInputsThroughInstalledCliBeforePublishingCoverageClaims(
        string runnerOs, string expectedPlatform, bool importedCollection)
    {
        using var fixture = new Fixture();
        var run = new Dictionary<string, string?>
        {
            ["GITHUB_REPOSITORY"] = "forge-trust/appsurface",
            ["GITHUB_RUN_ID"] = "12345",
            ["GITHUB_RUN_ATTEMPT"] = "2",
            ["RUNNER_OS"] = runnerOs,
        };
        var previous = run.Keys.ToDictionary(key => key, Environment.GetEnvironmentVariable);
        foreach (var (key, value) in run) Environment.SetEnvironmentVariable(key, value);
        try
        {
            var nativeRoot = TestPathUtils.PathUnder(fixture.Root, "native-captures");
            foreach (var platform in new[] { "linux", "windows", "darwin" })
                Directory.CreateDirectory(Path.Join(nativeRoot, platform));
            Assert.True(Directory.Exists(Path.Join(nativeRoot, expectedPlatform)));

            var collection = Path.Join(fixture.Root, "collection");
            if (importedCollection)
            {
                var coverage = Path.Join(collection, "coverage");
                Directory.CreateDirectory(coverage);
                await File.WriteAllTextAsync(Path.Join(coverage, "coverage.cobertura.xml"), "<coverage />");
                await fixture.WriteCoverageAsync(Path.Join(coverage, "timings.json"));
                // RUNNER_OS selects the fixture host; handoff identity contains only the workflow provenance fields.
                var workflowRun = new SolutionCoverageRun(
                    run["GITHUB_REPOSITORY"] ?? string.Empty,
                    run["GITHUB_RUN_ID"] ?? string.Empty,
                    run["GITHUB_RUN_ATTEMPT"] ?? string.Empty);
                await SolutionCoverageHandoff.WriteAsync(coverage,
                    new(Fixture.Commit, new string('b', 40), "10.0.100"), workflowRun, CancellationToken.None);
            }

            var settings = fixture.NativeSettings("base-commit") with
            { CoverageCollectionDirectory = importedCollection ? collection : null };
            var commands = new List<EvidenceCommandRequest>();
            var producer = fixture.CreateWithSettings(settings, async (request, _) =>
            {
                commands.Add(request);
                if (request.Arguments.Contains("fanin"))
                {
                    Assert.Equal(fixture.Dotnet, request.FileName);
                    Assert.Equal(settings.CoverageCliPath, ValueAfter(request.Arguments, "--cli"));
                    Assert.Equal(settings.DiffBase, ValueAfter(request.Arguments, "--diff-base"));
                    Assert.Equal(nativeRoot, ValueAfter(request.Arguments, "--native-inputs"));
                    Assert.Equal(Path.Join(fixture.Output, "coverage-fanin"), ValueAfter(request.Arguments, "--output"));
                    await fixture.WriteNativeV2ProofAsync(ValueAfter(request.Arguments, "--output"), "success");
                }
                else
                {
                    Assert.Equal(settings.CoverageCliPath, request.FileName);
                    await fixture.CompleteCommandAsync(request);
                }
                return Success();
            });

            var result = await producer.ProduceAsync(fixture.Context, CancellationToken.None);

            Assert.Equal(EvidenceProducerOutcome.Passed, result.Outcome);
            Assert.Equal(["coverage/solution-complete@1", "coverage/thresholds@1"], result.SatisfiedAssertionIds);
            Assert.Equal(importedCollection, !commands.Any(command => command.Arguments.Contains("--solution")));
            var fanIn = Assert.Single(commands, command => command.Arguments.Contains("fanin"));
            Assert.Equal(settings.CoverageCliPath, ValueAfter(fanIn.Arguments, "--cli"));
            Assert.Equal(Path.Join(fixture.Output, "coverage", "coverage.cobertura.xml"), ValueAfter(fanIn.Arguments, "--primary"));
            Assert.Equal(Path.Join(fixture.Output, "coverage", "timings.json"), ValueAfter(fanIn.Arguments, "--timings"));
            Assert.Equal(nativeRoot, ValueAfter(fanIn.Arguments, "--native-inputs"));
            Assert.DoesNotContain("--diff-policy-id", fanIn.Arguments);
            Assert.Contains(fixture.Writer.WrittenArtifacts, artifact => artifact.LogicalName == "aggregate-gate");
            Assert.Contains(fixture.Writer.WrittenArtifacts, artifact => artifact.LogicalName == "patch-gate");
            using var proof = JsonDocument.Parse(await File.ReadAllTextAsync(
                Path.Join(fixture.Root, "artifacts", "proof", "result.json")));
            Assert.Equal(64, proof.RootElement.GetProperty("nativeFanInProofSha256").GetString()!.Length);
        }
        finally { foreach (var (key, value) in previous) Environment.SetEnvironmentVariable(key, value); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProduceAsync_PassesVerifiedKeycloakCompilerSymbolsAndRequiresAsyncReportProfile(bool importCollection)
    {
        using var fixture = new Fixture();
        await WithWorkflowAsync(async () =>
        {
            await fixture.CreateKeycloakCompilerInputsAsync();
            string? collection = null;
            if (importCollection)
            {
                collection = TestPathUtils.PathUnder(fixture.Root, "collection");
                var collectionCoverage = TestPathUtils.PathUnder(collection, "coverage");
                Directory.CreateDirectory(collectionCoverage);
                await File.WriteAllTextAsync(TestPathUtils.PathUnder(collectionCoverage, "coverage.cobertura.xml"), "<coverage />");
                await fixture.WriteCoverageAsync(TestPathUtils.PathUnder(collectionCoverage, "timings.json"));
                var stagedCompilerSymbols = await KeycloakCompilerSymbolHandoff.StageCompilerSymbolsAsync(
                    fixture.Root, collectionCoverage, "Release", CancellationToken.None);
                var run = CurrentSolutionCoverageRun();
                await SolutionCoverageHandoff.WriteAsync(collectionCoverage,
                    new(Fixture.Commit, new string('b', 40), "10.0.100"), run, CancellationToken.None,
                    stagedCompilerSymbols: stagedCompilerSymbols);
            }

            var settings = fixture.NativeSettings(NativeV3DiffBase) with
            {
                NativeCoverageContractVersion = 3,
                IncludeKeycloakNativeCoverage = true,
                CoverageCollectionDirectory = collection,
            };
            fixture.CreateNativeCaptureManifests(settings);
            var commands = new List<EvidenceCommandRequest>();
            var producer = fixture.CreateWithSettings(settings, async (request, _) =>
            {
                commands.Add(request);
                if (request.Arguments.Contains("fanin"))
                {
                    Assert.Equal("true", ValueAfter(request.Arguments, "--include-keycloak-native"));
                    var symbols = ValueAfter(request.Arguments, "--primary-compiler-symbols");
                    Assert.Equal(TestPathUtils.PathUnder(fixture.Output, "coverage", "compiler-symbols"), symbols);
                    Assert.Equal(6, Directory.EnumerateFileSystemEntries(symbols).Count());
                    await fixture.WriteNativeV3ProofAsync(ValueAfter(request.Arguments, "--output"), "success",
                        CoverageFanInReportProfiles.CoverletCoberturaAsync);
                }
                else await fixture.CompleteCommandAsync(request);
                return Success();
            });

            var result = await producer.ProduceAsync(fixture.Context, CancellationToken.None);

            Assert.Equal(EvidenceProducerOutcome.Passed, result.Outcome);
            var fanIn = Assert.Single(commands, command => command.Arguments.Contains("fanin"));
            Assert.Equal("3", ValueAfter(fanIn.Arguments, "--contract-version"));
            using var applicability = JsonDocument.Parse(await File.ReadAllBytesAsync(
                TestPathUtils.PathUnder(fixture.Output, "coverage-fanin", "accepted", "patch-applicability.json")));
            Assert.Equal(CoverageFanInReportProfiles.CoverletCoberturaAsync,
                applicability.RootElement.GetProperty("reportProfileId").GetString());
        });
    }

    [Theory]
    [InlineData(null)]
    [InlineData("relative-cli")]
    [InlineData("missing-cli")]
    public async Task ProduceAsync_RejectsMissingOrInvalidInstalledNativeCliBeforeExecution(string? cli)
    {
        using var fixture = new Fixture();
        var settings = fixture.NativeSettings("base-commit") with
        {
            CoverageCliPath = cli == "missing-cli" ? Path.Join(fixture.Root, "missing-appsurface") : cli,
        };
        var producer = fixture.CreateWithSettings(settings, (_, _) => throw new Xunit.Sdk.XunitException("Invalid native CLI must not execute."));
        await AssertFailedWithoutClaimsAsync(fixture, await producer.ProduceAsync(fixture.Context, CancellationToken.None), "settings");
    }

    private static async Task AssertFailedWithoutClaimsAsync(Fixture fixture, EvidenceProducerResult result, string expectedStage)
    {
        Assert.Equal(EvidenceProducerOutcome.Failed, result.Outcome);
        Assert.Empty(result.SatisfiedAssertionIds);
        Assert.Contains(expectedStage, result.Diagnostic, StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Writer.WrittenArtifacts,
            artifact => artifact.LogicalName is "aggregate-gate" or "patch-gate");
        Assert.Contains(fixture.Writer.WrittenArtifacts, artifact => artifact.LogicalName == "transcript");
        Assert.Contains(fixture.Writer.WrittenArtifacts, artifact => artifact.LogicalName == "result");

        using var resultDocument = JsonDocument.Parse(await File.ReadAllTextAsync(
            TestPathUtils.PathUnder(fixture.Root, "artifacts", "proof", "result.json")));
        Assert.False(resultDocument.RootElement.GetProperty("completed").GetBoolean());
        Assert.Equal(expectedStage, resultDocument.RootElement.GetProperty("stage").GetString());
        Assert.False(resultDocument.RootElement.TryGetProperty("assertions", out _));
    }

    private static EvidenceCommandResult Success() => new(0, "", "", 1);
    private static string ValueAfter(IReadOnlyList<string> args, string value) => args[Array.IndexOf(args.ToArray(), value) + 1];

    private sealed class Fixture : IDisposable
    {
        public const string Commit = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        private readonly string _root = CreateRoot();

        private static string CreateRoot()
        {
            var root = Directory.CreateTempSubdirectory("solution-coverage-producer-").FullName;
            return OperatingSystem.IsMacOS() && (root.StartsWith("/var/", StringComparison.Ordinal) || root.StartsWith("/tmp/", StringComparison.Ordinal))
                ? "/private" + root : root;
        }
        private readonly string _dotnet;
        private readonly string _output;
        public string Root => _root;
        public string Dotnet => _dotnet;
        public string Output => _output;
        private readonly string[] _projects = ["tests/Alpha.Tests/Alpha.Tests.csproj", "tests/Beta.IntegrationTests/Beta.IntegrationTests.csproj"];
        public string[] Projects => _projects;
        public string[] ExclusiveProjects { get; } = ["Beta.IntegrationTests.csproj", "Alpha.Tests.csproj"];
        private string ExclusiveProjectList { get; }
        private readonly EvidenceProducerDeclaration _declaration;
        public EvidenceProducerContext Context { get; }
        public EvidenceArtifactWriter Writer { get; }
        public List<EvidenceCommandRequest> GitCommands { get; } = [];
        public Queue<string> GitStatusResponses { get; } = new();
        public Func<CancellationToken, Task>? BeforeGitStatusAsync { get; set; }
        public Queue<string> HeadResponses { get; } = new();
        public Queue<string> TreeResponses { get; } = new();
        public Queue<string> SdkResponses { get; } = new();

        public Fixture()
        {
            _dotnet = TestPathUtils.PathUnder(_root, "dotnet");
            File.WriteAllText(_dotnet, "test host placeholder");
            _output = TestPathUtils.PathUnder(_root, "evidence");
            Directory.CreateDirectory(_output);
            var solution = new XDocument(new XElement("Solution", _projects.Select(path => new XElement("Project", new XAttribute("Path", path)))));
            solution.Save(TestPathUtils.PathUnder(_root, "ForgeTrust.AppSurface.slnx"));
            Directory.CreateDirectory(TestPathUtils.PathUnder(_root, "scripts"));
            ExclusiveProjectList = TestPathUtils.PathUnder(_root, "scripts", "coverage-exclusive-projects.txt");
            File.WriteAllText(ExclusiveProjectList, string.Join("\r\n\r\n", ExclusiveProjects));
            _declaration = EvidenceProducerCatalog.Declaration("solution-coverage");
            Writer = new EvidenceArtifactWriter(_declaration, TestPathUtils.PathUnder(_root, "artifacts"));
            var plan = new EvidencePlan("1", "policy", "digest", "diff", new("profile", EvidenceProfileScope.Targeted, [], [_declaration], []), [], [], "input");
            Context = new EvidenceProducerContext(plan, _declaration, TimeProvider.System, Writer);
        }

        public SolutionCoverageProducer Create(Func<EvidenceCommandRequest, CancellationToken, Task<EvidenceCommandResult>> command) =>
            CreateWithSettings(new RepositoryCheckSettings(_root, _dotnet, _output), command);

        public SolutionCoverageProducer CreateWithSettings(RepositoryCheckSettings settings, Func<EvidenceCommandRequest, CancellationToken, Task<EvidenceCommandResult>> command) =>
            new(settings, async (request, token) =>
            {
                if (request.FileName == "git")
                {
                    GitCommands.Add(request);
                    if (request.Arguments.Contains("status"))
                    {
                        if (BeforeGitStatusAsync is { } beforeStatus) await beforeStatus(token);
                        return new EvidenceCommandResult(0, GitStatusResponses.Count > 0 ? GitStatusResponses.Dequeue() : string.Empty, "", 1);
                    }
                    if (request.Arguments.Last() == "HEAD^{tree}")
                        return new EvidenceCommandResult(0, TreeResponses.Count > 0 ? TreeResponses.Dequeue() : new string('b', 40), "", 1);
                    if (request.Arguments.Last() == "HEAD^{commit}")
                        return new EvidenceCommandResult(0, HeadResponses.Count > 0 ? HeadResponses.Dequeue() : Commit, "", 1);
                }
                if (request.Arguments.Contains("--version"))
                    return new EvidenceCommandResult(0, SdkResponses.Count > 0 ? SdkResponses.Dequeue() : "10.0.100", "", 1);
                return await command(request, token);
            });

        public RepositoryCheckSettings NativeSettings(string? diffBase, string? diffFile = null) =>
            new(_root, _dotnet, _output, diffBase, TestPathUtils.PathUnder(_root, "native-captures"), diffFile, _dotnet);

        public Task CreateKeycloakCompilerInputsAsync() => KeycloakCompilerSymbolTestInputs.CreateAsync(_root);

        public void CreateNativeCaptureManifests(RepositoryCheckSettings settings)
        {
            string[] producers = settings.IncludeKeycloakNativeCoverage
                ? ["linux", "windows", "darwin", "darwin-arm64-keycloak", "linux-arm64-keycloak"]
                : ["linux", "windows", "darwin"];
            foreach (var producer in producers)
            {
                var capture = TestPathUtils.PathUnder(settings.NativeCoverageDirectory!, producer, "capture");
                Directory.CreateDirectory(capture);
                File.WriteAllText(TestPathUtils.PathUnder(capture, "manifest.json"),
                    JsonSerializer.Serialize(new { producerId = producer, sourceRoot = Root }));
            }
        }

        public async Task WriteNativeV3ProofAsync(string output, string scenario,
            string reportProfileId = "coverlet-collector-cobertura-v1")
        {
            // This command-orchestration fixture supplies the installed adapter's retained v3 receipt shape.
            var accepted = TestPathUtils.PathUnder(output, "accepted");
            var composed = TestPathUtils.PathUnder(output, "composed");
            Directory.CreateDirectory(accepted);
            Directory.CreateDirectory(composed);

            const int addedLines = 200;
            static object Metric(string outcome, string reason, int changedLines, int measurable, int covered, decimal? percent) =>
                new { outcome, reason, changedLines, measurable, covered, percent };
            static object Reported(int measurable, int covered, decimal percent) =>
                Metric("measured", "reported-points", addedLines, measurable, covered, percent);

            var notApplicable = Metric("notApplicable", "no-reported-patch-points", addedLines, 0, 0, null);
            var measuredLine = Reported(100, 99, 99m);
            var measuredBranch = Reported(100, 90, 90m);
            var repeatingRatioLine = Reported(21, 20, 95.2381m);
            var thresholdBranch = Reported(200, 169, 84.5m);
            var valid = new V3PatchMetrics(measuredLine, measuredBranch, measuredLine, measuredBranch);
            var (primaryLine, primaryBranch, composedLine, composedBranch) = scenario switch
            {
                "both-not-applicable" => new(notApplicable, notApplicable, notApplicable, notApplicable),
                "mixed" => valid with { PrimaryBranch = notApplicable },
                "invalid-primary-not-applicable" => valid with
                {
                    PrimaryLine = Metric("notApplicable", "no-reported-patch-points", addedLines, 0, 1, null),
                },
                "primary-below-threshold" => valid with
                {
                    PrimaryLine = Reported(100, 90, 90m),
                    PrimaryBranch = Reported(100, 80, 80m),
                },
                "invalid-primary-metric" => valid with { PrimaryLine = Reported(100, 98, 99m) },
                "negative-changed-lines" => valid with
                {
                    PrimaryLine = Metric("measured", "reported-points", -1, 100, 99, 99m),
                },
                "negative-covered-lines" => valid with { PrimaryLine = Reported(100, -1, 99m) },
                "invalid-composed-not-applicable" => valid with
                {
                    ComposedLine = Metric("notApplicable", "no-reported-patch-points", addedLines, 0, 1, null),
                },
                "below-threshold" => valid with { ComposedLine = Reported(100, 94, 94m) },
                "false-not-applicable-measured" => valid with
                {
                    ComposedLine = Metric("notApplicable", "no-reported-patch-points", addedLines, 1, 1, 100m),
                },
                "unverified" => valid with
                {
                    ComposedLine = Metric("unverified", "verification-failed", addedLines, 0, 0, null),
                },
                "exact-thresholds" => valid with
                {
                    PrimaryBranch = thresholdBranch,
                    ComposedLine = Reported(200, 189, 94.5m),
                    ComposedBranch = thresholdBranch,
                },
                "repeating-ratio" => valid with { PrimaryLine = repeatingRatioLine, ComposedLine = repeatingRatioLine },
                "invalid-composed-metric" => valid with { ComposedLine = Reported(100, 98, 99m) },
                _ => valid,
            };
            var primary = new { line = primaryLine, branch = primaryBranch };
            var composedMetrics = new { line = composedLine, branch = composedBranch };

            var additions = string.Concat(Enumerable.Range(1, addedLines).Select(line => $"+if (value < {line}) value++;\n"));
            var patchBytes = System.Text.Encoding.UTF8.GetBytes(
                $"diff --git a/src/Example.cs b/src/Example.cs\nindex {new string('d', 40)}..{new string('e', 40)} 100644\n--- a/src/Example.cs\n+++ b/src/Example.cs\n@@ -1 +1,{addedLines} @@\n-before\n{additions}");
            var diffSha256 = Hash(patchBytes);
            var metadataBytes = JsonSerializer.SerializeToUtf8Bytes(new
            {
                schemaVersion = scenario == "metadata-schema-version" ? 2 : 3,
                requestedBaseCommit = scenario == "metadata-requested-base" ? new string('a', 40) : NativeV3DiffBase,
                mergeBaseCommit = scenario switch
                {
                    "metadata-merge-base-short" => new string('a', 39),
                    "metadata-merge-base-invalid-hex" => new string('A', 40),
                    _ => NativeV3DiffBase,
                },
                headCommit = scenario == "metadata-head-commit" ? new string('f', 40) : Commit,
                diffPolicyId = scenario switch
                {
                    "wrong-diff-policy" => "appsurface-git-patch-v1",
                    "metadata-diff-policy" => "another-policy",
                    _ => "appsurface-visual-baseline-png-v1"
                },
                diffSha256 = scenario == "metadata-diff-sha256" ? new string('a', 64) : diffSha256,
                empty = false,
                changes = new[]
                {
                    new
                    {
                        kind = "modified",
                        oldPath = "src/Example.cs",
                        newPath = "src/Example.cs",
                        addedRanges = new[] { new { start = 1, count = addedLines } },
                    },
                },
            });
            var diffMetadataSha256 = Hash(metadataBytes);
            var source = new { commit = Commit, tree = new string('b', 40), sdk = "10.0.100", configuration = "Release" };
            var run = new { runScope = "forge-trust/AppSurface", runId = "123", attempt = 1 };
            var claimSource = new
            {
                commit = scenario == "applicability-source" ? new string('f', 40) : Commit,
                tree = new string('b', 40),
                sdk = "10.0.100",
                configuration = "Release",
            };
            var claimRun = new
            {
                runScope = "forge-trust/AppSurface",
                runId = scenario == "applicability-run" ? "124" : "123",
                attempt = 1,
            };

            static byte[] GateBytes(object patchLine, object patchBranch) => JsonSerializer.SerializeToUtf8Bytes(new
            {
                passed = true,
                tolerancePercent = .5m,
                thresholds = new { line = 95m, branch = 85m, patchLine = 95m, patchBranch = 85m },
                patchLineMode = "codecov",
                line = new { percent = 99m },
                branch = new { percent = 90m },
                patchLine,
                patchBranch,
            });

            object primaryReportLine = scenario == "primary-report-mismatch"
                ? Reported(100, 98, 98m) : primaryLine;
            var primaryGateBytes = GateBytes(primaryReportLine, primaryBranch);
            object composedReportLine = scenario == "composed-report-mismatch"
                ? Reported(100, 98, 98m) : composedLine;
            var composedGateBytes = GateBytes(composedReportLine, composedBranch);
            var compositionReceiptBytes = JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion = 3, outcome = "succeeded" });
            var applicabilityBytes = JsonSerializer.SerializeToUtf8Bytes(new
            {
                schemaVersion = scenario == "applicability-schema-version" ? 2 : 3,
                reportProfileId = scenario == "applicability-report-profile" ? "another-profile" : reportProfileId,
                policyDigest = scenario == "applicability-policy-digest" ? "another-policy" : "policy",
                source = claimSource,
                run = claimRun,
                diffSha256 = scenario == "applicability-diff-sha256" ? new string('a', 64) : diffSha256,
                diffMetadataSha256 = scenario == "applicability-diff-metadata-sha256" ? new string('a', 64) : diffMetadataSha256,
                primary,
                composed = composedMetrics,
            });

            await File.WriteAllBytesAsync(TestPathUtils.PathUnder(accepted, "diff.patch"), patchBytes);
            await File.WriteAllBytesAsync(TestPathUtils.PathUnder(accepted, "diff-metadata.json"), metadataBytes);
            await File.WriteAllBytesAsync(TestPathUtils.PathUnder(accepted, "patch-applicability.json"), applicabilityBytes);
            await File.WriteAllBytesAsync(TestPathUtils.PathUnder(accepted, "primary-gate.json"), primaryGateBytes);
            await File.WriteAllBytesAsync(TestPathUtils.PathUnder(accepted, "composed-gate.json"), composedGateBytes);
            await File.WriteAllBytesAsync(TestPathUtils.PathUnder(composed, "verification.json"), compositionReceiptBytes);

            object resultPrimary = scenario == "result-primary-mismatch"
                ? new { line = Reported(100, 98, 98m), branch = primaryBranch }
                : primary;
            object resultComposed = scenario == "result-composed-mismatch"
                ? new { line = Reported(100, 98, 98m), branch = composedBranch }
                : composedMetrics;
            var resultApplicability = new { primary = resultPrimary, composed = resultComposed };
            foreach (var operation in new[] { "accept", "verify" }
                         .Where(operation => operation != "verify" || scenario != "missing-verify"))
            {
                var terminal = new
                {
                    schemaVersion = scenario == "wrong-terminal-version" && operation == "verify" ? 2 : 3,
                    operation,
                    status = "succeeded",
                    operationOutcome = "succeeded",
                    delivery = new { resultFileCommitted = true },
                    result = new
                    {
                        operation,
                        outcome = scenario == "wrong-result-outcome" && operation == "verify" ? "failed" : "succeeded",
                        verified = scenario != "not-verified",
                        accepted = true,
                        effects = new { cleanupComplete = true },
                        patchOutcome = "PatchAccepted",
                        evaluationIntent = "currentTrustedRun",
                        policyDigest = "policy",
                        patchApplicability = resultApplicability,
                    },
                };
                await File.WriteAllTextAsync(TestPathUtils.PathUnder(output, operation + "-result.json"), JsonSerializer.Serialize(terminal));
            }

            var acceptance = new
            {
                schemaVersion = scenario == "wrong-acceptance-version" ? 2 : 3,
                evaluationIntent = scenario == "wrong-acceptance-intent" ? "historicalReplay" : "currentTrustedRun",
                patchOutcome = "PatchAccepted",
                policyDigest = "policy",
                source,
                run,
                primaryGateSha256 = Hash(primaryGateBytes),
                composedGateSha256 = Hash(composedGateBytes),
                compositionReceiptSha256 = Hash(compositionReceiptBytes),
                applicabilitySha256 = Hash(applicabilityBytes),
                diffSha256,
                diffMetadataSha256,
            };
            await File.WriteAllTextAsync(TestPathUtils.PathUnder(accepted, "acceptance.json"), JsonSerializer.Serialize(acceptance));

            var tamperedPath = scenario switch
            {
                "tampered-applicability" => TestPathUtils.PathUnder(accepted, "patch-applicability.json"),
                "tampered-diff" => TestPathUtils.PathUnder(accepted, "diff.patch"),
                "tampered-diff-metadata" => TestPathUtils.PathUnder(accepted, "diff-metadata.json"),
                "tampered-primary-gate" => TestPathUtils.PathUnder(accepted, "primary-gate.json"),
                "tampered-composed-gate" => TestPathUtils.PathUnder(accepted, "composed-gate.json"),
                "tampered-composition-receipt" => TestPathUtils.PathUnder(composed, "verification.json"),
                _ => null,
            };
            if (tamperedPath is not null)
                await File.AppendAllTextAsync(tamperedPath, " ");
        }

        /// <summary>Holds the primary and composed claims before the fixture hashes and publishes them.</summary>
        private sealed record V3PatchMetrics(object PrimaryLine, object PrimaryBranch, object ComposedLine, object ComposedBranch);

        private static string Hash(byte[] bytes) =>
            Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));

        public void WriteObservationReplay(string inputs, string attempt)
        {
            const string supervision = "ForgeTrust.AppSurface.Evidence.Supervision";
            const string qualification = "ForgeTrust.AppSurface.Evidence.Observation.Qualification";
            var selector = TestPathUtils.PathUnder(inputs, $"observation-coverage-None-123-{attempt}");
            Directory.CreateDirectory(selector);
            var report = new XElement("coverage", new XAttribute("lines-covered", 2), new XAttribute("lines-valid", 2),
                new XAttribute("branches-covered", 0), new XAttribute("branches-valid", 0),
                new XElement("packages",
                    Package("Evidence", supervision, "LinuxWorkerProcess", "LinuxWorkerProcess.cs"),
                    Package("tools", qualification, "EvidenceObservationWorkerExecution/<RunAuthenticatedAsync>d__0",
                        "EvidenceObservationWorkerExecution.cs")));
            var reportPath = TestPathUtils.PathUnder(selector, ObservationCoverageSupplement.ReportFileName);
            report.Save(reportPath);
            var sourceCaptureSha256 = new string('c', 64);
            var result = JsonSerializer.SerializeToUtf8Bytes(new
            {
                schema = "issue779-checkpoint1-result-v1",
                source = Commit,
                selector = "None",
                source_capture_sha256 = sourceCaptureSha256,
                build_receipt_sha256 = new string('a', 64),
                plan_sha256 = new string('b', 64),
                exit = 0,
                skipped = 0,
                native_acceptance = false,
                cases = new[] { "N01", "N02", "N03" }.Select(name => new
                {
                    @case = name,
                    passed = true,
                    skipped = false,
                    procedure_sha256 = new string('d', 64),
                    evidence_sha256 = new string('e', 64)
                })
            });
            File.WriteAllBytes(TestPathUtils.PathUnder(selector, ObservationCoverageSupplement.ResultFileName), result);
            var receipt = new
            {
                schemaVersion = 2,
                selector = "None",
                commit = Commit,
                tree = new string('b', 40),
                sdk = ObservationCoverageSupplement.RequiredSdk,
                repository = "forge-trust/AppSurface",
                runId = "123",
                runAttempt = attempt,
                sourceCaptureSha256,
                replayResultSha256 = Hash(result),
                reportSha256 = Hash(File.ReadAllBytes(reportPath))
            };
            File.WriteAllBytes(TestPathUtils.PathUnder(selector, ObservationCoverageSupplement.ReceiptFileName),
                JsonSerializer.SerializeToUtf8Bytes(receipt));

            XElement Package(string folder, string module, string type, string source)
            {
                var directory = TestPathUtils.PathUnder(Root, folder, module);
                Directory.CreateDirectory(directory);
                var path = TestPathUtils.PathUnder(directory, source);
                File.WriteAllText(path, "// Synthetic source for coverage collection tests");
                return new XElement("package", new XAttribute("name", module), new XElement("classes",
                    new XElement("class", new XAttribute("name", $"{module}.{type}"), new XAttribute("filename", path),
                        new XElement("lines", new XElement("line", new XAttribute("number", 1), new XAttribute("hits", 1))))));
            }
        }

        public async Task WriteNativeV2ProofAsync(string output, string defect)
        {
            // This is a command-orchestration fixture using the CLI's delivered v2 shape.
            // Native API/CLI semantic verification and real OS execution are tested separately.
            Directory.CreateDirectory(Path.Join(output, "accepted"));
            Directory.CreateDirectory(Path.Join(output, "composed"));
            foreach (var operation in new[] { "accept", "verify" })
            {
                if (operation == "verify" && defect == "missing-verify") continue;
                var terminal = new
                {
                    schemaVersion = 2,
                    operation,
                    status = "succeeded",
                    operationOutcome = "succeeded",
                    delivery = new { resultFileCommitted = defect != "delivery-failed" },
                    result = new
                    {
                        operation,
                        verified = defect != "not-verified",
                        accepted = defect != "not-accepted",
                        effects = new { cleanupComplete = true },
                        patchOutcome = "PatchAccepted",
                        evaluationIntent = defect == "historical" ? "historicalReplay" : "currentTrustedRun",
                        policyDigest = operation == "verify" && defect == "wrong-policy" ? "another-policy" : "policy",
                    },
                };
                var resultPath = TestPathUtils.PathUnder(output, operation + "-result.json");
                await File.WriteAllTextAsync(resultPath, JsonSerializer.Serialize(terminal));
                if (operation == "verify" && defect is ("terminal-at-byte-limit" or "terminal-over-byte-limit"))
                {
                    var padding = CoverageFanInCliProtocol.MaximumResultBytes - checked((int)new FileInfo(resultPath).Length);
                    if (defect == "terminal-over-byte-limit") padding++;
                    await File.AppendAllTextAsync(resultPath, new string(' ', padding));
                }
            }
            foreach (var patch in new[] { false, true })
            {
                var gate = new
                {
                    passed = defect != (patch ? "failed-patch" : "failed-aggregate"),
                    tolerancePercent = .5m,
                    thresholds = new { line = 95m, branch = 85m, patchLine = 95m, patchBranch = 85m },
                    patchLineMode = "codecov",
                    line = new { percent = 99m },
                    branch = new { percent = 90m },
                    patchLine = new { percent = 99m },
                    patchBranch = new { percent = 90m },
                };
                await File.WriteAllTextAsync(Path.Join(output, "accepted", patch ? "composed-gate.json" : "primary-gate.json"), JsonSerializer.Serialize(gate));
            }
            await File.WriteAllTextAsync(Path.Join(output, "composed", "verification.json"), "{\"schemaVersion\":2}");
            async Task<string> Digest(string relative) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
                await File.ReadAllBytesAsync(TestPathUtils.PathUnder(output, relative))));
            var acceptance = new
            {
                schemaVersion = defect == "wrong-receipt-version" ? 3 : 2,
                policyDigest = "policy",
                source = new { commit = defect == "wrong-source" ? new string('c', 40) : Commit, tree = new string('b', 40), sdk = "10.0.100", configuration = "Release" },
                run = new
                {
                    runScope = "forge-trust/appsurface",
                    runId = "12345",
                    attempt = defect is "wrong-run" or "selected-attempt-1" ? 1 : 2,
                },
                primaryGateSha256 = await Digest("accepted/primary-gate.json"),
                composedGateSha256 = await Digest("accepted/composed-gate.json"),
                compositionReceiptSha256 = await Digest("composed/verification.json"),
            };
            await File.WriteAllTextAsync(Path.Join(output, "accepted/acceptance.json"), JsonSerializer.Serialize(acceptance));
            if (defect == "altered-gate") await File.AppendAllTextAsync(Path.Join(output, "accepted/primary-gate.json"), " ");
        }

        public async Task CompleteCommandAsync(EvidenceCommandRequest request, bool alterGate = false)
        {
            if (request.Arguments.Contains("--version")) return;
            if (request.FileName == "git") return;
            if (request.Arguments.Contains("gate"))
            {
                var outDir = ValueAfter(request.Arguments, "--output");
                Directory.CreateDirectory(outDir);
                var passed = new
                {
                    passed = true,
                    tolerancePercent = .5m,
                    thresholds = new { line = alterGate ? 94m : 95m, branch = 85m, patchLine = (decimal?)null, patchBranch = (decimal?)null },
                    patchLineMode = (string?)null,
                    line = new { percent = 99m },
                    branch = new { percent = 90m },
                    patchLine = (object?)null,
                    patchBranch = (object?)null,
                };
                await File.WriteAllTextAsync(TestPathUtils.PathUnder(outDir, "coverage-gate.json"), JsonSerializer.Serialize(passed));
                return;
            }
            if (request.Arguments.Contains("coverage"))
            {
                var coverage = ValueAfter(request.Arguments, "--output");
                Directory.CreateDirectory(coverage);
                await File.WriteAllTextAsync(TestPathUtils.PathUnder(coverage, "coverage.cobertura.xml"), "<coverage />");
                await WriteCoverageAsync(TestPathUtils.PathUnder(coverage, "timings.json"));
            }
        }

        public async Task WriteGateAsync(EvidenceCommandRequest request, string defect)
        {
            var outDir = ValueAfter(request.Arguments, "--output");
            Directory.CreateDirectory(outDir);
            var invalidThresholds = defect == "thresholds";
            var passed = new
            {
                passed = true,
                tolerancePercent = .5m,
                thresholds = new { line = 95m, branch = 85m, patchLine = invalidThresholds || defect == "patch-line" ? 94m : 95m, patchBranch = defect == "patch-branch" ? 84m : 85m },
                patchLineMode = "codecov",
                line = new { percent = 99m },
                branch = new { percent = 90m },
                patchLine = defect == "zero-patch" ? (object)new { percent = 100m, covered = 0, total = 0 } : new { percent = 99m },
                patchBranch = defect == "zero-patch" ? (object)new { percent = 100m, covered = 0, total = 0 } : new { percent = 90m },
            };
            await File.WriteAllTextAsync(TestPathUtils.PathUnder(outDir, "coverage-gate.json"), JsonSerializer.Serialize(passed));
        }

        public async Task WriteAggregateGateAsync(EvidenceCommandRequest request, string defect)
        {
            var outDir = ValueAfter(request.Arguments, "--output");
            Directory.CreateDirectory(outDir);
            object lineThreshold = defect == "malformed-line-threshold" ? "95" : defect == "line-threshold" ? 94m : 95m;
            object branchThreshold = defect == "branch-threshold" ? 84m : 85m;
            object linePercent = defect == "malformed-line-percent" ? "99" : defect == "line-percent" ? 94.4d : 99d;
            object branchPercent = defect == "branch-percent" ? 84.4d : 90d;
            var gate = new
            {
                passed = defect != "failed-gate",
                tolerancePercent = defect == "changed-tolerance" ? 1m : .5m,
                thresholds = new { line = lineThreshold, branch = branchThreshold },
                line = new { percent = linePercent },
                branch = new { percent = branchPercent },
            };
            await File.WriteAllTextAsync(TestPathUtils.PathUnder(outDir, "coverage-gate.json"), JsonSerializer.Serialize(gate));
        }

        public async Task WriteCoverageAsync(string path, bool omitProject = false, string? defect = null)
        {
            if (defect == "malformed-json")
            {
                await File.WriteAllTextAsync(path, "{");
                return;
            }

            object mergeExitCode = defect == "failed-merge" ? 1 : 0;
            object projectExitCode = defect == "malformed-project-exit-code" ? "0" : defect == "nonzero-project-exit" ? 1 : 0;
            var projects = (omitProject ? _projects[..1] : _projects).Select((project, index) => new
            {
                project = defect == "wrong-project-inventory" && index == 0 ? "tests/Unexpected.Tests/Unexpected.Tests.csproj" : project,
                exitCode = projectExitCode,
                executionStatus = defect == "failed-project" ? "failed" : "completed",
                coverageArtifactStatus = defect == "missing-coverage-artifact" ? "missing" : "produced",
            });
            var timings = new
            {
                configuration = defect == "debug-configuration" ? "Debug" : "Release",
                coverageDriver = defect == "wrong-coverage-driver" ? "test-host" : "collector",
                merge = new { exitCode = mergeExitCode },
                artifacts = new { coverageFiles = defect == "wrong-coverage-count" ? _projects.Length - 1 : omitProject ? 1 : _projects.Length },
                projects,
            };
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(timings));
        }

        public void Dispose() => Directory.Delete(_root, recursive: true);
    }
}
