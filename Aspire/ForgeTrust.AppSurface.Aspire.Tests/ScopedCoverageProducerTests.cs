using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ForgeTrust.AppSurface.Evidence.Aspire;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Planner;
using ForgeTrust.AppSurface.Evidence.Validation;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Aspire.Tests;

public sealed class ScopedCoverageProducerTests : IDisposable
{
    private const string ProducerId = "scoped-web-push";
    private const string Commit = "0123456789abcdef0123456789abcdef01234567";
    private static readonly EvidenceCoverageScope Scope = new(
        ["Web/ForgeTrust.AppSurface.Web.Push.Tests/ForgeTrust.AppSurface.Web.Push.Tests.csproj"],
        [new("Web/ForgeTrust.AppSurface.Web.Push/**", "ForgeTrust.AppSurface.Web.Push")]);

    private readonly string _root = Directory.CreateTempSubdirectory("scoped-coverage-producer-").FullName;

    private string Repository => TestPathUtils.PathUnder(_root, "repository");

    private string Output => TestPathUtils.PathUnder(_root, "evidence");

    private string Work => TestPathUtils.PathUnder(Output, ScopedCoverageProducer.OutputDirectoryName, ProducerId);

    public ScopedCoverageProducerTests()
    {
        Directory.CreateDirectory(Repository);
        Directory.CreateDirectory(TestPathUtils.PathUnder(Repository, "scripts"));
        File.WriteAllText(TestPathUtils.PathUnder(Repository, "scripts", "coverage-exclusive-projects.txt"), "Exclusive.Tests.csproj\n");
        File.WriteAllText(TestPathUtils.PathUnder(Repository, "ForgeTrust.AppSurface.slnx"), "<Solution />");
        Directory.CreateDirectory(Output);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void Declaration_FixesEverythingButTheDeclaredProjectsAndSources()
    {
        var weakened = Scope with { MinPatchLinePercent = 10, MinPatchBranchPercent = null, PatchLineMode = "measurable", TolerancePercent = 9 };

        var declaration = ScopedCoverageProducer.Declaration(ProducerId, weakened);

        Assert.Equal(EvidenceScopedCoverageContract.Kind, declaration.Kind);
        Assert.Equal([EvidenceScopedCoverageContract.AssertionId], declaration.AssertionIds);
        Assert.Equal(ScopedCoverageProducer.TimeoutSeconds, declaration.TimeoutSeconds);
        var slot = Assert.Single(declaration.ArtifactSlots);
        Assert.Equal(EvidenceScopedCoverageContract.ReceiptSlotLogicalName, slot.LogicalName);
        Assert.Equal(ScopedCoverageProducer.ReceiptMaximumBytes, slot.MaximumBytes);
        Assert.Equal(Scope.Projects, declaration.CoverageScope!.Projects);
        Assert.Equal(Scope.Sources, declaration.CoverageScope.Sources);
        Assert.Equal(95, declaration.CoverageScope.MinPatchLinePercent);
        Assert.Equal(85, declaration.CoverageScope.MinPatchBranchPercent);
        Assert.Equal("codecov", declaration.CoverageScope.PatchLineMode);
        Assert.Equal(0.5m, declaration.CoverageScope.TolerancePercent);
        Assert.Throws<ArgumentNullException>(() => ScopedCoverageProducer.Declaration(ProducerId, null!));
    }

    [Theory]
    [InlineData("scoped-web-push", "coverage", true, true)]
    [InlineData("scoped-web-push", "coverage", false, false)]
    [InlineData("scoped-web-push", "repository-validation", true, false)]
    [InlineData("web-push", "coverage", true, false)]
    [InlineData("scoped-", "coverage", true, false)]
    public void IsScoped_RequiresCoverageKindScopeAndPrefix(string id, string kind, bool withScope, bool expected)
    {
        var declaration = ScopedCoverageProducer.Declaration("scoped-x", Scope) with { Id = id, Kind = kind };
        if (!withScope) declaration = declaration with { CoverageScope = null };

        Assert.Equal(expected, ScopedCoverageProducer.IsScoped(declaration));
    }

    [Theory]
    [InlineData("web-push")]
    [InlineData("scoped-")]
    [InlineData("")]
    public void Constructor_RejectsNonScopedIds(string id) =>
        Assert.Throws<ArgumentException>(() => new ScopedCoverageProducer(id, Settings()));

    [Fact]
    public void Constructor_RejectsMissingSettings() =>
        Assert.Throws<ArgumentNullException>(() => new ScopedCoverageProducer(ProducerId, null!));

    private static EvidenceProducerDeclaration ReadCheckedInRoute(string root, string id)
    {
        var policyPath = TestPathUtils.PathUnder(root, ".github", "evidence.policy.json");
        var policy = EvidenceCanonicalJson.Deserialize<EvidencePolicy>(File.ReadAllBytes(policyPath));
        var profile = Assert.Single(policy.Profiles, profile => profile.Id == id);
        return Assert.Single(profile.Producers, producer => producer.Id == id);
    }

    [Theory]
    [InlineData("scoped-durable-testing", "Durable/ForgeTrust.AppSurface.Durable.Testing", new string[]
    {
        "Durable/ForgeTrust.AppSurface.Durable.PostgreSql.Tests/ForgeTrust.AppSurface.Durable.PostgreSql.Tests.csproj",
        "Durable/ForgeTrust.AppSurface.Durable.Testing.Tests/ForgeTrust.AppSurface.Durable.Testing.Tests.csproj",
    })]
    [InlineData("scoped-postgresql-testing", "PostgreSql/ForgeTrust.AppSurface.PostgreSql.Testing", new string[]
    {
        "Cli/ForgeTrust.AppSurface.Cli.Tests/ForgeTrust.AppSurface.Cli.Tests.csproj",
        "Durable/ForgeTrust.AppSurface.Durable.PostgreSql.Tests/ForgeTrust.AppSurface.Durable.PostgreSql.Tests.csproj",
        "PostgreSql/ForgeTrust.AppSurface.PostgreSql.Testing.Tests/ForgeTrust.AppSurface.PostgreSql.Testing.Tests.csproj",
    })]
    public void NestedPolicy_IsolatesDurablePostgreSqlInEachTestingRoute(string route, string directory, string[] projects)
    {
        var root = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
        var outer = ReadCheckedInRoute(root, route);

        var policy = ScopedCoverageProducer.NestedPolicy(outer, root);
        var nested = Assert.Single(Assert.Single(policy.Profiles).Producers);
        var scope = Assert.IsType<EvidenceCoverageScope>(nested.CoverageScope);
        Assert.Equal(projects, scope.Projects);
        Assert.Equal(directory + "/**", Assert.Single(scope.Sources).Pattern);
        var execution = Assert.IsType<EvidenceCoverageExecutionOptions>(nested.CoverageExecution);
        Assert.Equal("Release", execution.Configuration);
        Assert.Equal(2, execution.Parallelism);
        Assert.Equal(["Durable/ForgeTrust.AppSurface.Durable.PostgreSql.Tests/ForgeTrust.AppSurface.Durable.PostgreSql.Tests.csproj"],
            execution.ExclusiveTestProjects);
    }

    [Fact]
    public void NestedPolicy_IsolatesOnlyTheExplicitlyListedProjectInTheCheckedInConfigRoute()
    {
        const string id = "scoped-config-testing";
        const string configTests = "Config/ForgeTrust.AppSurface.Config.Tests/ForgeTrust.AppSurface.Config.Tests.csproj";
        var outer = ReadCheckedInRoute(TestPathUtils.FindRepoRoot(AppContext.BaseDirectory), id);
        var scope = Assert.IsType<EvidenceCoverageScope>(outer.CoverageScope);

        Assert.Equal(
        [
            "Config/ForgeTrust.AppSurface.Config.GoogleSecretManager.Tests/ForgeTrust.AppSurface.Config.GoogleSecretManager.Tests.csproj",
            "Config/ForgeTrust.AppSurface.Config.LocalSecrets.Tests/ForgeTrust.AppSurface.Config.LocalSecrets.Tests.csproj",
            "Config/ForgeTrust.AppSurface.Config.Testing.Tests/ForgeTrust.AppSurface.Config.Testing.Tests.csproj",
            configTests,
        ], scope.Projects);
        Assert.Equal([new EvidenceCoverageScopeSource("Config/ForgeTrust.AppSurface.Config.Testing/**", "ForgeTrust.AppSurface.Config.Testing")], scope.Sources);
        Assert.Equal(95, scope.MinPatchLinePercent);
        Assert.Equal(85, scope.MinPatchBranchPercent);
        Assert.Equal("codecov", scope.PatchLineMode);
        Assert.Equal(0.5m, scope.TolerancePercent);
        Assert.Equal([EvidenceScopedCoverageContract.AssertionId], outer.AssertionIds);
        Assert.Equal(EvidenceDigest.CanonicalSha256(ScopedCoverageProducer.Declaration(id, scope)), EvidenceDigest.CanonicalSha256(outer));

        // Exercise explicit isolation independently of which projects need it in the live repository.
        File.WriteAllText(TestPathUtils.PathUnder(Repository, "scripts", "coverage-exclusive-projects.txt"),
            Path.GetFileName(configTests) + "\n");
        var nestedPolicy = ScopedCoverageProducer.NestedPolicy(outer, Repository);
        var nested = Assert.Single(Assert.Single(nestedPolicy.Profiles).Producers);
        var execution = Assert.IsType<EvidenceCoverageExecutionOptions>(nested.CoverageExecution);
        Assert.Equal(ScopedCoverageProducer.NestedTimeoutSeconds, nested.TimeoutSeconds);
        Assert.Equal(2, execution.Parallelism);
        Assert.Equal([configTests], execution.ExclusiveTestProjects);
        using var json = JsonDocument.Parse(EvidenceCanonicalJson.Serialize(nestedPolicy));
        var parallelism = json.RootElement.GetProperty("Profiles")[0].GetProperty("Producers")[0]
            .GetProperty("CoverageExecution").GetProperty("Parallelism");
        Assert.Equal(2, parallelism.GetProperty("Limit").GetInt32());
        Assert.Equal(configTests, Assert.Single(parallelism.GetProperty("ExclusiveTestProjects").EnumerateArray()).GetString());
        Assert.Equal(EvidenceDigest.CanonicalSha256(outer with
        {
            TimeoutSeconds = ScopedCoverageProducer.NestedTimeoutSeconds,
            CoverageExecution = new(Parallelism: 2) { ExclusiveTestProjects = [configTests] }
        }),
            EvidenceDigest.CanonicalSha256(nested));
    }

    [Fact]
    public void NestedPolicy_MatchesFilenamesIgnoringCaseAndKeepsEveryMatchInScopeOrder()
    {
        var declaration = ScopedCoverageProducer.Declaration(ProducerId, Scope with
        {
            Projects = ["Tests/Independent.Tests.csproj", "First/EXCLUSIVE.Tests.csproj", "Second/exclusive.tests.csproj", "Tests/Other.Tests.csproj"],
        });

        var policy = ScopedCoverageProducer.NestedPolicy(declaration, Repository);
        var plan = new EvidencePlanner().Resolve(policy, [new NormalizedDiffPath("anything/at/all.cs")]);

        var producer = Assert.Single(plan.Profile.Producers);
        Assert.Equal(ScopedCoverageProducer.NestedTimeoutSeconds, producer.TimeoutSeconds);
        Assert.Equal(EvidenceDigest.CanonicalSha256(declaration with
        {
            CoverageExecution = new(Parallelism: 2)
            { ExclusiveTestProjects = ["First/EXCLUSIVE.Tests.csproj", "Second/exclusive.tests.csproj"] }
        }),
            EvidenceDigest.CanonicalSha256(producer with { TimeoutSeconds = declaration.TimeoutSeconds }));
        var obligation = Assert.Single(plan.Profile.Obligations);
        Assert.Equal(EvidenceScopedCoverageContract.AssertionId, obligation.RequiredAssertionId);
        Assert.Equal([ProducerId], obligation.RequiredProducerIds);
    }

    [Fact]
    public void NestedPolicy_UsesIntegerParallelismWhenNoProjectsMatch()
    {
        var declaration = ScopedCoverageProducer.Declaration(ProducerId, Scope);
        var policy = ScopedCoverageProducer.NestedPolicy(declaration, Repository);
        var producer = Assert.Single(Assert.Single(policy.Profiles).Producers);

        var execution = Assert.IsType<EvidenceCoverageExecutionOptions>(producer.CoverageExecution);
        Assert.Equal(2, execution.Parallelism);
        Assert.Null(execution.ExclusiveTestProjects);
        using var json = JsonDocument.Parse(EvidenceCanonicalJson.Serialize(policy));
        var parallelism = json.RootElement.GetProperty("Profiles")[0].GetProperty("Producers")[0]
            .GetProperty("CoverageExecution").GetProperty("Parallelism");
        Assert.Equal(2, parallelism.GetInt32());
    }

    [Fact]
    public void NestedPolicy_EmitsEveryMatchWhenAllProjectsAreExclusive()
    {
        File.WriteAllText(TestPathUtils.PathUnder(Repository, "scripts", "coverage-exclusive-projects.txt"),
            "Second.Tests.csproj\nFirst.Tests.csproj\n");
        var declaration = ScopedCoverageProducer.Declaration(ProducerId, Scope with
        {
            Projects = ["Tests/First.Tests.csproj", "Tests/Second.Tests.csproj"],
        });

        var producer = Assert.Single(Assert.Single(ScopedCoverageProducer.NestedPolicy(declaration, Repository).Profiles).Producers);
        var execution = Assert.IsType<EvidenceCoverageExecutionOptions>(producer.CoverageExecution);
        Assert.Equal(2, execution.Parallelism);
        Assert.Equal(declaration.CoverageScope!.Projects, execution.ExclusiveTestProjects);
    }

    [Fact]
    public void NestedPolicy_RequiresTheRepositoryExclusiveProjectList()
    {
        File.Delete(TestPathUtils.PathUnder(Repository, "scripts", "coverage-exclusive-projects.txt"));
        var declaration = ScopedCoverageProducer.Declaration(ProducerId, Scope);

        Assert.Throws<FileNotFoundException>(() => ScopedCoverageProducer.NestedPolicy(declaration, Repository));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProduceAsync_RunsShippedScopedClaimAndRepublishesVerifiedReceipt(bool installedCli)
    {
        var cli = installedCli ? CreateInstalledCli() : null;
        var fake = new FakeCommands();
        var producer = new ScopedCoverageProducer(ProducerId, Settings(diffBase: "base-sha") with { CoverageCliPath = cli }, fake.RunAsync);
        var (context, writer) = Context();

        var result = await producer.ProduceAsync(context, CancellationToken.None);

        Assert.Equal(EvidenceProducerOutcome.Passed, result.Outcome);
        Assert.Equal([EvidenceScopedCoverageContract.AssertionId], result.SatisfiedAssertionIds);
        var artifact = Assert.Single(writer.WrittenArtifacts);
        Assert.Equal("coverage-scope/scoped-coverage-receipt.json", artifact.RelativePath);
        Assert.Equal(FakeCommands.ReceiptBytes.Length, artifact.LengthBytes);
        var run = fake.Requests.Single(request => EvidenceVerb(request) == "run");
        var verify = fake.Requests.Single(request => EvidenceVerb(request) == "verify");
        Assert.Contains("--for-gate", verify.Arguments);
        if (installedCli)
        {
            Assert.Equal(cli, run.FileName);
            Assert.Equal("evidence", run.Arguments[0]);
            Assert.DoesNotContain("--no-build", verify.Arguments);
        }
        else
        {
            Assert.Equal(Settings().DotnetPath, run.FileName);
            Assert.Equal("run", run.Arguments[0]);
            Assert.DoesNotContain("--no-build", run.Arguments);
            Assert.Contains("--no-build", verify.Arguments);
        }

        var diff = fake.Requests.Single(request => request.Arguments.Contains("diff", StringComparer.Ordinal));
        Assert.Contains("base-sha...HEAD", diff.Arguments);
        Assert.Equal(FakeCommands.Patch, await File.ReadAllTextAsync(TestPathUtils.PathUnder(Work, "changed.patch")));
        var nested = EvidenceCanonicalJson.Deserialize<EvidencePolicy>(
            await File.ReadAllBytesAsync(TestPathUtils.PathUnder(Work, "evidence.policy.json")));
        Assert.Equal(ProducerId, Assert.Single(Assert.Single(nested.Profiles).Producers).Id);
        Assert.True(File.Exists(TestPathUtils.PathUnder(Work, "evidence-run.log")));
        Assert.Equal(2, fake.Requests.Count(request => request.Arguments.Contains("status", StringComparer.Ordinal)));
    }

    [Fact]
    public async Task ProduceAsync_UsesPinnedLocalPatchAndRechecksLocalSource()
    {
        var patch = TestPathUtils.PathUnder(_root, "local.patch");
        await File.WriteAllTextAsync(patch, "local patch bytes");
        var checks = 0;
        var fake = new FakeCommands();
        var settings = Settings(diffFile: patch) with { VerifyLocalSourceAsync = _ => { checks++; return Task.CompletedTask; } };
        var (context, _) = Context();

        var result = await new ScopedCoverageProducer(ProducerId, settings, fake.RunAsync).ProduceAsync(context, CancellationToken.None);

        Assert.Equal(EvidenceProducerOutcome.Passed, result.Outcome);
        Assert.Equal(2, checks);
        Assert.Equal("local patch bytes", await File.ReadAllTextAsync(TestPathUtils.PathUnder(Work, "changed.patch")));
        Assert.DoesNotContain(fake.Requests, request => request.FileName == "git");
    }

    public static TheoryData<string, string> FailureCases => new()
    {
        { "run-exit", "evidence-run" },
        { "run-truncated", "evidence-run" },
        { "verify-exit", "evidence-verify" },
        { "manifest-failed", "receipt" },
        { "wrong-assertion", "receipt" },
        { "receipt-missing-from-manifest", "receipt" },
        { "receipt-wrong-path", "receipt" },
        { "receipt-tampered", "receipt" },
        { "diff-exit", "patch" },
        { "dirty", "source" },
        { "short-head", "source" },
        { "git-stderr", "source" },
        { "head-moved", "receipt" },
    };

    [Theory]
    [MemberData(nameof(FailureCases))]
    public async Task ProduceAsync_FailsClosedAndNamesTheStage(string fault, string stage)
    {
        var fake = new FakeCommands() { Fault = fault };
        var (context, _) = Context();

        var result = await new ScopedCoverageProducer(ProducerId, Settings(diffBase: "base"), fake.RunAsync).ProduceAsync(context, CancellationToken.None);

        Assert.Equal(EvidenceProducerOutcome.Failed, result.Outcome);
        Assert.Empty(result.SatisfiedAssertionIds);
        Assert.Contains($"during {stage}", result.Diagnostic);
        Assert.Contains(Work, result.Diagnostic);
    }

    [Fact]
    public async Task ProduceAsync_RepublishesTheNestedReceiptWhenTheClaimFails()
    {
        var fake = new FakeCommands() { Fault = "run-exit", WriteReceiptOnFailure = true };
        var (context, writer) = Context();

        var result = await new ScopedCoverageProducer(ProducerId, Settings(diffBase: "base"), fake.RunAsync).ProduceAsync(context, CancellationToken.None);

        Assert.Equal(EvidenceProducerOutcome.Failed, result.Outcome);
        Assert.Contains("Scoped receipt reason: BelowThreshold.", result.Diagnostic);
        Assert.Single(writer.WrittenArtifacts);
    }

    [Fact]
    public async Task ProduceAsync_ReportsAReceiptThatCannotBeRepublished()
    {
        var fake = new FakeCommands() { Fault = "run-exit", WriteReceiptOnFailure = true, ReceiptOverride = "not json"u8.ToArray() };
        var (context, writer) = Context();

        var result = await new ScopedCoverageProducer(ProducerId, Settings(diffBase: "base"), fake.RunAsync).ProduceAsync(context, CancellationToken.None);

        Assert.Contains("could not be republished", result.Diagnostic);
        Assert.Empty(writer.WrittenArtifacts);
    }

    [Fact]
    public async Task ProduceAsync_ReportsUnconfirmedCleanup()
    {
        var fake = new FakeCommands() { Fault = "cleanup" };
        var (context, _) = Context();

        var result = await new ScopedCoverageProducer(ProducerId, Settings(diffBase: "base"), fake.RunAsync).ProduceAsync(context, CancellationToken.None);

        Assert.Contains("cleanup_failed.", result.Diagnostic);
    }

    public static TheoryData<string> InvalidSettingsCases => new() { "no-solution", "no-dotnet", "relative-dotnet", "not-fresh", "relative-cli", "missing-cli", "local-without-verifier", "no-diff", "option-diff-base" };

    [Theory]
    [MemberData(nameof(InvalidSettingsCases))]
    public async Task ProduceAsync_RejectsUnsafeSettingsBeforeRunningAnything(string fault)
    {
        var settings = Settings(diffBase: "base");
        switch (fault)
        {
            case "no-solution": File.Delete(TestPathUtils.PathUnder(Repository, "ForgeTrust.AppSurface.slnx")); break;
            case "no-dotnet": settings = settings with { DotnetPath = TestPathUtils.PathUnder(_root, "missing-dotnet") }; break;
            case "relative-dotnet": settings = settings with { DotnetPath = "dotnet" }; break;
            case "not-fresh": Directory.CreateDirectory(Work); break;
            case "relative-cli": settings = settings with { CoverageCliPath = "appsurface" }; break;
            case "missing-cli": settings = settings with { CoverageCliPath = TestPathUtils.PathUnder(_root, "missing-cli") }; break;
            case "local-without-verifier": settings = settings with { DiffFile = TestPathUtils.PathUnder(_root, "x.patch") }; break;
            case "no-diff": settings = settings with { DiffBase = null }; break;
            case "option-diff-base": settings = settings with { DiffBase = "--output=/tmp/x" }; break;
        }

        var fake = new FakeCommands();
        var (context, _) = Context();

        var result = await new ScopedCoverageProducer(ProducerId, settings, fake.RunAsync).ProduceAsync(context, CancellationToken.None);

        Assert.Equal(EvidenceProducerOutcome.Failed, result.Outcome);
        Assert.Contains("during settings", result.Diagnostic);
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public async Task ProduceAsync_RejectsAMismatchedOrMissingWriter()
    {
        var producer = new ScopedCoverageProducer(ProducerId, Settings(diffBase: "base"), new FakeCommands().RunAsync);
        var (context, _) = Context();

        var other = await producer.ProduceAsync(context with { Producer = context.Producer with { Id = "scoped-other" } }, CancellationToken.None);
        var unscoped = await producer.ProduceAsync(context with { Producer = context.Producer with { CoverageScope = null } }, CancellationToken.None);
        var noWriter = await producer.ProduceAsync(context with { Artifacts = null }, CancellationToken.None);

        Assert.Equal(EvidenceProducerOutcome.Failed, other.Outcome);
        Assert.Equal(EvidenceProducerOutcome.Failed, unscoped.Outcome);
        Assert.Equal(EvidenceProducerOutcome.Invalid, noWriter.Outcome);
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await producer.ProduceAsync(null!, CancellationToken.None));
    }

    [Fact]
    public async Task ProduceAsync_PropagatesCallerCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        var fake = new FakeCommands() { OnRun = cancellation.Cancel };
        var (context, _) = Context();
        var producer = new ScopedCoverageProducer(ProducerId, Settings(diffBase: "base"), fake.RunAsync);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await producer.ProduceAsync(context, cancellation.Token));
    }

    private RepositoryCheckSettings Settings(string? diffBase = null, string? diffFile = null) =>
        new(Repository, TestDotnetHost.ResolveExisting(), Output, DiffBase: diffBase, DiffFile: diffFile);

    private string CreateInstalledCli()
    {
        var path = TestPathUtils.PathUnder(_root, "appsurface");
        File.WriteAllText(path, string.Empty);
        return path;
    }

    private static string? EvidenceVerb(EvidenceCommandRequest request)
    {
        var index = request.Arguments.ToList().IndexOf("evidence");
        return index >= 0 && index + 1 < request.Arguments.Count ? request.Arguments[index + 1] : null;
    }

    private (EvidenceProducerContext Context, EvidenceArtifactWriter Writer) Context()
    {
        var declaration = ScopedCoverageProducer.Declaration(ProducerId, Scope);
        var writer = new EvidenceArtifactWriter(declaration, TestPathUtils.PathUnder(_root, "artifacts"));
        var plan = new EvidencePlanner().Resolve(ScopedCoverageProducer.NestedPolicy(declaration, Repository), [new NormalizedDiffPath("Web/x.cs")]);
        return (new EvidenceProducerContext(plan, declaration, TimeProvider.System, writer), writer);
    }

    private sealed class FakeCommands
    {
        internal const string Patch = "diff --git a/Web/x.cs b/Web/x.cs\n";
        internal static readonly byte[] ReceiptBytes = Encoding.UTF8.GetBytes("{\"schemaVersion\":1,\"reason\":\"Complete\"}");
        private int _heads;

        public List<EvidenceCommandRequest> Requests { get; } = [];

        public string? Fault { get; init; }

        public bool WriteReceiptOnFailure { get; init; }

        public byte[]? ReceiptOverride { get; init; }

        public Action? OnRun { get; init; }

        public async Task<EvidenceCommandResult> RunAsync(EvidenceCommandRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            var args = request.Arguments;
            if (request.FileName == "git")
            {
                if (args.Contains("rev-parse"))
                {
                    _heads++;
                    var head = Fault == "short-head" ? "abc" : Fault == "head-moved" && _heads > 1 ? new string('f', 40) : Commit;
                    return new(0, head + "\n", Fault == "git-stderr" ? "warning" : string.Empty, 1);
                }

                if (args.Contains("status")) return new(0, Fault == "dirty" ? " M file.cs\n" : string.Empty, string.Empty, 1);
                return new(Fault == "diff-exit" ? 128 : 0, Patch, string.Empty, 1);
            }

            var evidence = args.ToList().IndexOf("evidence");
            if (args[evidence + 1] == "run")
            {
                OnRun?.Invoke();
                cancellationToken.ThrowIfCancellationRequested();
                if (Fault == "cleanup") throw new EvidenceCommandException(EvidenceCommandException.CleanupFailedCode, "cleanup unconfirmed");
                var output = args[args.ToList().IndexOf("--output") + 1];
                var policy = EvidenceCanonicalJson.Deserialize<EvidencePolicy>(
                    await File.ReadAllBytesAsync(args[args.ToList().IndexOf("--policy") + 1], cancellationToken));
                await WriteRunAsync(output, policy, cancellationToken);
                return Fault switch
                {
                    "run-exit" => new(1, "failed", string.Empty, 1),
                    "run-truncated" => new(0, "ok", string.Empty, 1) { OutputTruncated = true },
                    _ => new(0, "ok", string.Empty, 1),
                };
            }

            return new(Fault == "verify-exit" ? 1 : 0, "verified", string.Empty, 1);
        }

        private async Task WriteRunAsync(string output, EvidencePolicy policy, CancellationToken cancellationToken)
        {
            var receiptDirectory = TestPathUtils.PathUnder(output, "artifacts", ProducerId, "coverage-scope");
            Directory.CreateDirectory(receiptDirectory);
            var receipt = ReceiptOverride ?? (Fault == "run-exit" ? Encoding.UTF8.GetBytes("{\"reason\":\"BelowThreshold\"}") : ReceiptBytes);
            if (Fault != "run-exit" || WriteReceiptOnFailure)
                await File.WriteAllBytesAsync(TestPathUtils.PathUnder(receiptDirectory, "scoped-coverage-receipt.json"), receipt, cancellationToken);
            if (Fault == "receipt-tampered")
                await File.WriteAllTextAsync(TestPathUtils.PathUnder(receiptDirectory, "scoped-coverage-receipt.json"), "{\"tampered\":true}", cancellationToken);

            var plan = new EvidencePlanner().Resolve(policy, [new NormalizedDiffPath("Web/x.cs")]);
            var artifact = new EvidenceArtifactResult(EvidenceScopedCoverageContract.ReceiptSlotLogicalName,
                Fault == "receipt-wrong-path" ? "coverage-scope/other.json" : "coverage-scope/scoped-coverage-receipt.json",
                "application/json", receipt.Length, Convert.ToHexStringLower(SHA256.HashData(receipt)));
            var result = new EvidenceProducerResult(ProducerId,
                Fault == "manifest-failed" ? EvidenceProducerOutcome.Failed : EvidenceProducerOutcome.Passed,
                Fault == "wrong-assertion" ? ["coverage/thresholds@1"] : Fault == "manifest-failed" ? [] : [EvidenceScopedCoverageContract.AssertionId],
                Artifacts: Fault == "receipt-missing-from-manifest" ? [] : [artifact]);
            var manifest = EvidenceManifestBuilder.Build(plan, [result], metrics: new EvidenceExecutionMetrics(CleanupCompleted: true));
            await File.WriteAllBytesAsync(TestPathUtils.PathUnder(output, "evidence-manifest.json"),
                EvidenceCanonicalJson.Serialize(manifest), cancellationToken);
        }
    }
}
