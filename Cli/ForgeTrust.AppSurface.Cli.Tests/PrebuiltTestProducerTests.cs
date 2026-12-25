using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ForgeTrust.AppSurface.Evidence.Cli;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Cli.Tests;

public sealed class PrebuiltTestProducerTests
{
    private const string PrivateName = "Private.Case.One";
    private const string PrivateError = "private container failure";
    private const string Framework = "net10.0";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PrebuiltRunsOnlyEvaluationListingAndExecution(bool group)
    {
        using var fixture = new Fixture(group);
        var result = await fixture.RunAsync();
        var bytes = fixture.Receipt();

        Assert.Equal(EvidenceProducerOutcome.Passed, result.Outcome);
        Assert.Equal([EvidenceTestProducerContract.AssertionId], result.SatisfiedAssertionIds);
        Assert.Equal(3, fixture.Runner.Requests.Count);
        Assert.Equal("msbuild", fixture.Runner.Requests[0].Arguments[0]);
        foreach (var request in fixture.Runner.Requests.Skip(1))
        {
            Assert.Equal("test", request.Arguments[0]);
            Assert.Contains("--no-build", request.Arguments);
            Assert.Contains("--no-restore", request.Arguments);
            Assert.DoesNotContain("--", request.Arguments);
            Assert.Contains("Release", request.Arguments);
            Assert.Equal(group ? "TestGroup=pilot" : "Name~selected", request.Arguments[request.Arguments.ToList().IndexOf("--filter") + 1]);
            Assert.Equal(fixture.ProjectDirectory, request.WorkingDirectory);
        }

        Assert.Contains("--list-tests", fixture.Runner.Requests[1].Arguments);
        Assert.Contains("--logger", fixture.Runner.Requests[2].Arguments);
        Assert.DoesNotContain(PrivateName, Encoding.UTF8.GetString(bytes), StringComparison.Ordinal);
        Assert.DoesNotContain(PrivateError, Encoding.UTF8.GetString(bytes), StringComparison.Ordinal);
        Assert.DoesNotContain(PrivateError, fixture.Progress.ToString(), StringComparison.Ordinal);
        Assert.All(fixture.Producer.LastProjects, project =>
        {
            Assert.Empty(project.Command);
            Assert.Null(project.Detail);
        });
        using var json = JsonDocument.Parse(bytes);
        var root = json.RootElement;
        Assert.Equal(2, root.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(fixture.Binding.RecordSha256, root.GetProperty("recordSha256").GetString());
        Assert.Equal(fixture.Binding.InventorySha256, root.GetProperty("inventorySha256").GetString());
        Assert.Equal(Framework, root.GetProperty("framework").GetString());
        Assert.Equal("Release", root.GetProperty("configuration").GetString());
        var row = root.GetProperty("projects")[0];
        Assert.Equal(2, row.GetProperty("discovered").GetInt32());
        Assert.Equal(group, row.TryGetProperty("group", out _));
        foreach (var name in new[] { "discoveryMilliseconds", "executionMilliseconds", "reconciliationMilliseconds" })
        {
            Assert.True(row.GetProperty(name).GetInt64() >= 0);
        }

        TestBuildReceipt.Verify(bytes, fixture.Plan, result, Framework);
        Assert.True(TestEvidenceRunSupport.TryReadReceipt(fixture.ReceiptPath, out var rows));
        Assert.Equal(2, Assert.Single(rows).Passed);
        Assert.NotNull(rows[0].Timings);
        Assert.Contains("Reconciliation ms", TestEvidenceRunSupport.FormatCountsTable(fixture.Declaration.Id, rows), StringComparison.Ordinal);
        Assert.Contains("prebuilt Release", string.Join("\n", TestEvidenceRunSupport.FormatPlan(fixture.Plan)), StringComparison.Ordinal);
        Assert.Contains("\"build\":\"prebuilt\"", JsonSerializer.Serialize(TestEvidenceRunSupport.DescribePlan(fixture.Plan)), StringComparison.Ordinal);
        Assert.False(Directory.Exists(TestPathUtils.PathUnder(fixture.Root, "scratch")));
    }

    [Fact]
    public async Task UnfilteredSelectionOmitsFilterFromBothTestCommands()
    {
        using var fixture = new Fixture(scenario: "unfiltered");
        var result = await fixture.RunAsync();
        Assert.Equal(EvidenceProducerOutcome.Passed, result.Outcome);
        Assert.All(fixture.Runner.Requests.Skip(1), request => Assert.DoesNotContain("--filter", request.Arguments));
        TestBuildReceipt.Verify(fixture.Receipt(), fixture.Plan, result, Framework);
        using var receipt = JsonDocument.Parse(fixture.Receipt());
        Assert.Equal(JsonValueKind.Null, receipt.RootElement.GetProperty("projects")[0].GetProperty("filterSha256").ValueKind);
    }

    [Theory]
    [InlineData("empty", "EmptyDiscovery", EvidenceProducerOutcome.Failed, 2)]
    [InlineData("minimum", "BelowMinimum", EvidenceProducerOutcome.Failed, 3)]
    [InlineData("failed", "TestsFailed", EvidenceProducerOutcome.Failed, 3)]
    [InlineData("skipped", "TestsSkipped", EvidenceProducerOutcome.Failed, 3)]
    [InlineData("duplicate", "AmbiguousIdentity", EvidenceProducerOutcome.Failed, 3)]
    [InlineData("missing", "MissingResult", EvidenceProducerOutcome.Failed, 3)]
    [InlineData("unexpected", "UnexpectedResult", EvidenceProducerOutcome.Failed, 3)]
    [InlineData("discovery", "DiscoveryFailed", EvidenceProducerOutcome.Unavailable, 2)]
    [InlineData("aborted", "RunAborted", EvidenceProducerOutcome.Failed, 3)]
    [InlineData("stale", "ResultsMissingOrStale", EvidenceProducerOutcome.Unavailable, 3)]
    [InlineData("incomplete", "RunAborted", EvidenceProducerOutcome.Failed, 3)]
    [InlineData("framework", "MultiTargetUnsupported", EvidenceProducerOutcome.Unavailable, 1)]
    [InlineData("padded-framework", "MultiTargetUnsupported", EvidenceProducerOutcome.Unavailable, 1)]
    [InlineData("framework-list", "MultiTargetUnsupported", EvidenceProducerOutcome.Unavailable, 1)]
    [InlineData("settings", "RunSettingsUnsupported", EvidenceProducerOutcome.Unavailable, 1)]
    [InlineData("runner", "UnsupportedRunner", EvidenceProducerOutcome.Unavailable, 1)]
    [InlineData("evaluation", "BuildFailed", EvidenceProducerOutcome.Failed, 1)]
    [InlineData("listing-shape", "DiscoveryFailed", EvidenceProducerOutcome.Unavailable, 2)]
    public async Task IncompleteRunsWithholdClaimAndHaveVerifiableReceipts(
        string scenario, string reason, EvidenceProducerOutcome outcome, int calls)
    {
        using var fixture = new Fixture(group: true, scenario: scenario);
        var result = await fixture.RunAsync();
        Assert.Equal(outcome, result.Outcome);
        Assert.Empty(result.SatisfiedAssertionIds);
        Assert.Equal(reason, Assert.Single(fixture.Producer.LastProjects).Reason.ToString());
        Assert.Equal(calls, fixture.Runner.Requests.Count);
        TestBuildReceipt.Verify(fixture.Receipt(), fixture.Plan, result, Framework);
        Assert.DoesNotContain(PrivateError, Encoding.UTF8.GetString(fixture.Receipt()), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("missing-plan")]
    [InlineData("missing-options")]
    [InlineData("unbound-prebuilt")]
    [InlineData("ordinary-project")]
    [InlineData("different-project")]
    [InlineData("wrong-kind")]
    [InlineData("different-binding")]
    [InlineData("invalid-digest")]
    [InlineData("invalid-framework")]
    [InlineData("locked")]
    [InlineData("configuration")]
    [InlineData("dotnet")]
    [InlineData("null-runner")]
    [InlineData("multiple-projects")]
    [InlineData("multiple-producers")]
    public async Task SelectionMismatchesNeverStartAChild(string mismatch)
    {
        using var fixture = new Fixture();
        var plan = fixture.Plan;
        var options = fixture.Options;
        var declaration = plan.Profile.Producers[0];
        switch (mismatch)
        {
            case "missing-plan": plan = plan with { TestBuild = null }; break;
            case "missing-options": options = options with { Prebuilt = null }; break;
            case "unbound-prebuilt":
                plan = plan with { TestBuild = null };
                options = options with { Prebuilt = null };
                break;
            case "ordinary-project":
                declaration = declaration with { Test = new EvidenceTestDeclaration([new EvidenceTestProject(Fixture.ProjectPath)]) };
                break;
            case "different-project":
                declaration = declaration with { Test = new EvidenceTestDeclaration([new EvidenceTestProject("tests/Other.csproj") { Prebuilt = true }]) };
                var different = new TestEvidenceProducer(declaration.Id, options);
                var rejected = await different.ProduceAsync(new EvidenceProducerContext(plan, declaration, TimeProvider.System), CancellationToken.None);
                Assert.Equal(EvidenceProducerOutcome.Unavailable, rejected.Outcome);
                Assert.Empty(fixture.Runner.Requests);
                return;
            case "wrong-kind": declaration = declaration with { Kind = "other" }; break;
            case "different-binding":
                options = options with { Prebuilt = options.Prebuilt! with { Binding = new EvidenceTestBuildBinding(new string('c', 64), new string('b', 64)) } };
                break;
            case "invalid-digest":
                var invalid = new EvidenceTestBuildBinding(new string('A', 64), new string('b', 64));
                plan = plan with { TestBuild = invalid };
                options = options with { Prebuilt = options.Prebuilt! with { Binding = invalid } };
                break;
            case "invalid-framework": options = options with { Prebuilt = options.Prebuilt! with { Framework = "../net10.0" } }; break;
            case "locked": options = options with { LockedMode = true }; break;
            case "configuration": options = options with { Configuration = "Debug" }; break;
            case "dotnet": options = options with { DotnetPath = "other-dotnet" }; break;
            case "null-runner": options = options with { Prebuilt = options.Prebuilt! with { Runner = null! } }; break;
            case "multiple-projects":
                declaration = declaration with { Test = new EvidenceTestDeclaration([declaration.Test!.Projects[0], declaration.Test.Projects[0]]) };
                break;
        }

        plan = plan with { Profile = plan.Profile with { Producers = mismatch == "multiple-producers" ? [declaration, declaration] : [declaration] } };
        var producer = new TestEvidenceProducer(declaration.Id, options);
        var result = await producer.ProduceAsync(new EvidenceProducerContext(plan, declaration, TimeProvider.System), CancellationToken.None);
        Assert.Equal(EvidenceProducerOutcome.Unavailable, result.Outcome);
        Assert.Empty(result.SatisfiedAssertionIds);
        Assert.Empty(fixture.Runner.Requests);
    }

    [Fact]
    public async Task RunnerExceptionsDoNotExposeContainerDetailsOrWriteTraces()
    {
        using var fixture = new Fixture(scenario: "throw");
        var result = await fixture.RunAsync();
        Assert.Equal(EvidenceProducerOutcome.Unavailable, result.Outcome);
        Assert.Null(result.Artifacts);
        Assert.Null(fixture.Producer.LastTracePath);
        Assert.DoesNotContain(PrivateError, result.Diagnostic, StringComparison.Ordinal);
        Assert.False(Directory.Exists(fixture.Diagnostics));
    }

    [Fact]
    public async Task UnboundPrebuiltPlanCannotRunAnOrdinaryDeclaration()
    {
        using var fixture = new Fixture();
        var plan = fixture.Plan with { TestBuild = null };
        var ordinary = fixture.Declaration with { Test = new EvidenceTestDeclaration([new EvidenceTestProject(Fixture.ProjectPath)]) };
        var producer = new TestEvidenceProducer(ordinary.Id, fixture.Options with { Prebuilt = null });
        var result = await producer.ProduceAsync(new EvidenceProducerContext(plan, ordinary, TimeProvider.System), CancellationToken.None);
        Assert.Equal(EvidenceProducerOutcome.Unavailable, result.Outcome);
        Assert.Empty(fixture.Runner.Requests);
    }

    [Fact]
    public async Task OrdinarySelectionUsesRestoreAndBuildWithoutAProtectedBinding()
    {
        using var fixture = new Fixture(scenario: "ordinary");
        var declaration = fixture.Declaration with
        {
            Test = new EvidenceTestDeclaration([new EvidenceTestProject(Fixture.ProjectPath)]),
        };
        var plan = fixture.Plan with
        {
            TestBuild = null,
            Profile = fixture.Plan.Profile with { Producers = [declaration] },
        };
        var options = fixture.Options with { Prebuilt = null };
        var source = new DotnetCliTestRunSource(fixture.Runner, "dotnet", options.Configuration);
        var producer = new TestEvidenceProducer(declaration.Id, options, source);
        var result = await producer.ProduceAsync(new EvidenceProducerContext(plan, declaration, TimeProvider.System), CancellationToken.None);

        Assert.Equal(EvidenceProducerOutcome.Passed, result.Outcome);
        Assert.Equal(["msbuild", "restore", "build", "msbuild", "test", "test"],
            fixture.Runner.Requests.Select(request => request.Arguments[0]));
        Assert.Equal(TestRunReason.Complete, Assert.Single(producer.LastProjects).Reason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProtectedSelectionRequiresADeclaredPlanAndMatchingProducerId(bool missingTest)
    {
        using var fixture = new Fixture();
        var selected = missingTest ? fixture.Declaration with { Test = null } : fixture.Declaration;
        var plan = fixture.Plan with { Profile = fixture.Plan.Profile with { Producers = [selected] } };
        var producer = new TestEvidenceProducer(missingTest ? fixture.Declaration.Id : "other", fixture.Options);
        var result = await producer.ProduceAsync(new EvidenceProducerContext(plan, fixture.Declaration, TimeProvider.System), CancellationToken.None);

        Assert.Equal(EvidenceProducerOutcome.Unavailable, result.Outcome);
        Assert.Empty(fixture.Runner.Requests);
    }

    [Theory]
    [InlineData("schemaVersion", 1)]
    [InlineData("producerId", "other")]
    [InlineData("recordSha256", "bad")]
    [InlineData("inventorySha256", "bad")]
    [InlineData("configuration", "Debug")]
    [InlineData("framework", "net9.0")]
    [InlineData("path", "other.csproj")]
    [InlineData("filterSha256", "bad")]
    [InlineData("group", "other")]
    [InlineData("selectionSha256", null)]
    [InlineData("minimumTests", 1)]
    [InlineData("discovered", -1)]
    [InlineData("executed", 1)]
    [InlineData("passed", 1)]
    [InlineData("failed", 1)]
    [InlineData("skipped", 1)]
    [InlineData("reason", "TestsFailed")]
    [InlineData("subReason", "private text")]
    [InlineData("discoveryMilliseconds", -1)]
    [InlineData("executionMilliseconds", long.MaxValue)]
    [InlineData("reconciliationMilliseconds", -1)]
    public async Task VerifyRejectsChangedFields(string field, object? value)
    {
        using var fixture = new Fixture(group: true);
        var result = await fixture.RunAsync();
        var root = JsonNode.Parse(fixture.Receipt())!.AsObject();
        var target = root.ContainsKey(field) ? root : root["projects"]![0]!.AsObject();
        target[field] = value is null ? null : JsonValue.Create(value);
        var exception = Assert.Throws<InvalidDataException>(() => TestBuildReceipt.Verify(Encoding.UTF8.GetBytes(root.ToJsonString()), fixture.Plan, result, Framework));
        Assert.DoesNotContain("private text", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task VerifyRejectsNoncanonicalMalformedAndMismatchedResults()
    {
        using var fixture = new Fixture(group: true);
        var result = await fixture.RunAsync();
        var bytes = fixture.Receipt();
        var text = Encoding.UTF8.GetString(bytes);
        foreach (var bad in new[]
        {
            "", "{", " " + text, text.Replace("\"schemaVersion\":2", "\"schemaVersion\":2,\"schemaVersion\":2", StringComparison.Ordinal),
            text.Replace("\"projects\":[", "\"extra\":true,\"projects\":[", StringComparison.Ordinal),
        })
        {
            Assert.Throws<InvalidDataException>(() => TestBuildReceipt.Verify(Encoding.UTF8.GetBytes(bad), fixture.Plan, result, Framework));
        }

        foreach (var changed in new[]
        {
            result with { ProducerId = "other" }, result with { Outcome = EvidenceProducerOutcome.Failed },
            result with { SatisfiedAssertionIds = [] }, result with { ProducerKey = "reused" },
            result with { ElapsedMilliseconds = -1 }, result with { Diagnostic = "other" },
        })
        {
            Assert.Throws<InvalidDataException>(() => TestBuildReceipt.Verify(bytes, fixture.Plan, changed, Framework));
        }

        Assert.Throws<InvalidDataException>(() => TestBuildReceipt.Verify(bytes, fixture.Plan, result, "net9.0"));
        Assert.Throws<InvalidDataException>(() => TestBuildReceipt.Verify(bytes, fixture.Plan with { TestBuild = null }, result, Framework));
        Assert.Throws<InvalidDataException>(() => TestBuildReceipt.Verify(new byte[1024 * 1024 + 1], fixture.Plan, result, Framework));
    }

    [Fact]
    public async Task VerifyRejectsContradictoryFailureCountsAndClaims()
    {
        using var fixture = new Fixture(group: true, scenario: "failed");
        var result = await fixture.RunAsync();
        var bytes = fixture.Receipt();
        TestBuildReceipt.Verify(bytes, fixture.Plan, result, Framework);
        Assert.Throws<InvalidDataException>(() => TestBuildReceipt.Verify(bytes, fixture.Plan,
            result with { Outcome = EvidenceProducerOutcome.Passed, SatisfiedAssertionIds = [EvidenceTestProducerContract.AssertionId] }, Framework));
        var receipt = JsonNode.Parse(bytes)!.AsObject();
        var row = receipt["projects"]![0]!.AsObject();
        row["failed"] = 0;
        row["passed"] = 2;
        Assert.Throws<InvalidDataException>(() => TestBuildReceipt.Verify(
            Encoding.UTF8.GetBytes(receipt.ToJsonString()), fixture.Plan, result, Framework));
    }

    [Fact]
    public async Task VerifyRejectsFailureWithoutItsDiscoverySubReason()
    {
        using var fixture = new Fixture(group: true, scenario: "discovery");
        var result = await fixture.RunAsync();
        var receipt = JsonNode.Parse(fixture.Receipt())!.AsObject();
        receipt["projects"]![0]!["subReason"] = null;
        Assert.Throws<InvalidDataException>(() => TestBuildReceipt.Verify(
            Encoding.UTF8.GetBytes(receipt.ToJsonString()), fixture.Plan, result, Framework));
    }

    [Theory]
    [InlineData("ProjectNotFound", 0, 0, 0, 0, 0, null)]
    [InlineData("ToolchainUnavailable", 0, 0, 0, 0, 0, null)]
    [InlineData("BuildFailed", 0, 0, 0, 0, 0, "OutputTooLarge")]
    [InlineData("BuildFailed", 0, 0, 0, 0, 0, "OutputDrainTimedOut")]
    [InlineData("BuildFailed", 0, 0, 0, 0, 0, "OutputTooLargeAndDrainTimedOut")]
    [InlineData("DiscoveryFailed", 0, 0, 0, 0, 0, "ExitCode")]
    [InlineData("DiscoveryFailed", 0, 0, 0, 0, 0, "ListingShapeUnrecognized")]
    [InlineData("DiscoveryFailed", 0, 0, 0, 0, 0, "OutputTooLargeAndDrainTimedOut")]
    [InlineData("EmptyDiscovery", 0, 0, 0, 0, 0, null)]
    [InlineData("DeadlineExceeded", 0, 0, 0, 0, 0, null)]
    [InlineData("DeadlineExceeded", 2, 0, 0, 0, 0, null)]
    [InlineData("NotRun", 0, 0, 0, 0, 0, null)]
    [InlineData("RunAborted", 2, 0, 0, 0, 0, null)]
    [InlineData("ResultsMissingOrStale", 2, 0, 0, 0, 0, null)]
    [InlineData("BelowMinimum", 1, 1, 1, 0, 0, null)]
    [InlineData("AmbiguousIdentity", 2, 2, 2, 0, 0, null)]
    [InlineData("MissingResult", 2, 1, 1, 0, 0, null)]
    [InlineData("UnexpectedResult", 2, 3, 3, 0, 0, null)]
    [InlineData("TestsFailed", 2, 2, 1, 1, 0, null)]
    [InlineData("TestsSkipped", 2, 1, 1, 0, 1, null)]
    [InlineData("Complete", 2, 2, 2, 0, 0, null)]
    public async Task VerifyAcceptsCanonicalReasonAndCountCombinations(
        string reason, int discovered, int executed, int passed, int failed, int skipped, string? subReason)
    {
        using var fixture = new Fixture(group: true);
        var result = await fixture.RunAsync();
        VerifyCase(fixture, result, reason, new TestRunCounts(discovered, executed, passed, failed, skipped),
            subReason, new TestPhaseTimings(), valid: true);
    }

    [Theory]
    [InlineData("Complete", -1, 0, 0, 0, 0, null)]
    [InlineData("Complete", 2, -1, 0, 0, 0, null)]
    [InlineData("Complete", 2, 2, -1, 3, 0, null)]
    [InlineData("Complete", 2, 2, 3, -1, 0, null)]
    [InlineData("Complete", 2, 2, 2, 0, -1, null)]
    [InlineData("Complete", 2, 2, 1, 0, 0, null)]
    [InlineData("Complete", 1, 1, 1, 0, 0, null)]
    [InlineData("Complete", 2, 1, 1, 0, 0, null)]
    [InlineData("Complete", 2, 2, 1, 1, 0, null)]
    [InlineData("Complete", 2, 1, 1, 0, 1, null)]
    [InlineData("ProjectNotFound", 1, 0, 0, 0, 0, null)]
    [InlineData("DeadlineExceeded", 2, 1, 1, 0, 0, null)]
    [InlineData("RunAborted", 0, 0, 0, 0, 0, null)]
    [InlineData("ResultsMissingOrStale", 2, 0, 0, 0, 1, null)]
    [InlineData("BelowMinimum", 0, 0, 0, 0, 0, null)]
    [InlineData("BelowMinimum", 2, 0, 0, 0, 0, null)]
    [InlineData("AmbiguousIdentity", 1, 0, 0, 0, 0, null)]
    [InlineData("MissingResult", 1, 0, 0, 0, 0, null)]
    [InlineData("UnexpectedResult", 2, 2, 2, 0, 0, null)]
    [InlineData("TestsFailed", 2, 2, 2, 0, 0, null)]
    [InlineData("TestsSkipped", 2, 2, 1, 1, 0, null)]
    [InlineData("TestsSkipped", 2, 2, 2, 0, 0, null)]
    [InlineData("RestoreFailed", 0, 0, 0, 0, 0, null)]
    [InlineData("BuildFailed", 0, 0, 0, 0, 0, "ExitCode")]
    [InlineData("DiscoveryFailed", 0, 0, 0, 0, 0, null)]
    [InlineData("Complete", 2, 2, 2, 0, 0, "ExitCode")]
    public async Task VerifyRejectsInconsistentReasonCountsAndSubReasons(
        string reason, int discovered, int executed, int passed, int failed, int skipped, string? subReason)
    {
        using var fixture = new Fixture(group: true);
        var result = await fixture.RunAsync();
        VerifyCase(fixture, result, reason, new TestRunCounts(discovered, executed, passed, failed, skipped),
            subReason, new TestPhaseTimings(), valid: false);
    }

    [Theory]
    [InlineData("BuildFailed", 0, 0, 0, true)]
    [InlineData("BuildFailed", 1, 0, 0, false)]
    [InlineData("BuildFailed", 0, 1, 0, false)]
    [InlineData("BuildFailed", 0, 0, 1, false)]
    [InlineData("DiscoveryFailed", 1, 0, 0, true)]
    [InlineData("DiscoveryFailed", 1, 1, 0, false)]
    [InlineData("DiscoveryFailed", 1, 0, 1, false)]
    [InlineData("EmptyDiscovery", 1, 0, 0, true)]
    [InlineData("EmptyDiscovery", 1, 0, 1, false)]
    [InlineData("RunAborted", 1, 2, 0, true)]
    [InlineData("RunAborted", 1, 2, 1, false)]
    [InlineData("ResultsMissingOrStale", 1, 2, 1, false)]
    [InlineData("DeadlineExceeded", 1, 2, 1, false)]
    [InlineData("Complete", 1, 2, 3, true)]
    public async Task VerifyChecksWhichPhasesCouldHaveRun(string reason, long discovery, long execution, long reconciliation, bool valid)
    {
        using var fixture = new Fixture(group: true);
        var result = await fixture.RunAsync();
        var parsed = Enum.Parse<TestRunReason>(reason);
        var counts = parsed is TestRunReason.RunAborted or TestRunReason.ResultsMissingOrStale or TestRunReason.DeadlineExceeded
            ? new TestRunCounts(2, 0, 0, 0, 0)
            : parsed == TestRunReason.Complete ? new TestRunCounts(2, 2, 2, 0, 0) : TestRunCounts.Zero;
        var timings = new TestPhaseTimings
        {
            DiscoveryMilliseconds = discovery,
            ExecutionMilliseconds = execution,
            ReconciliationMilliseconds = reconciliation,
        };
        VerifyCase(fixture, result, reason, counts, parsed == TestRunReason.DiscoveryFailed ? "ExitCode" : null, timings, valid);
    }

    [Theory]
    [InlineData(-1, 0, 0)]
    [InlineData(0, -1, 0)]
    [InlineData(0, 0, -1)]
    [InlineData(500, 500, 1)]
    public async Task VerifyRejectsNegativeOrOverlappingPhaseDurations(long discovery, long execution, long reconciliation)
    {
        using var fixture = new Fixture(group: true);
        var result = await fixture.RunAsync();
        VerifyCase(fixture, result, "Complete", new TestRunCounts(2, 2, 2, 0, 0), null, new TestPhaseTimings
        {
            DiscoveryMilliseconds = discovery,
            ExecutionMilliseconds = execution,
            ReconciliationMilliseconds = reconciliation,
        }, valid: false);
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("999")]
    [InlineData("complete")]
    public async Task VerifyRejectsUnknownOrNoncanonicalReasonNames(string reason)
    {
        using var fixture = new Fixture(group: true);
        var result = await fixture.RunAsync();
        var receipt = JsonNode.Parse(fixture.Receipt())!.AsObject();
        receipt["projects"]![0]!["reason"] = reason;
        Assert.Throws<InvalidDataException>(() => TestBuildReceipt.Verify(
            Encoding.UTF8.GetBytes(receipt.ToJsonString()), fixture.Plan, result, Framework));
    }

    [Theory]
    [InlineData("kind")]
    [InlineData("no-test")]
    [InlineData("no-project")]
    [InlineData("two-projects")]
    [InlineData("ordinary")]
    public async Task VerifyRequiresOnePrebuiltProjectFromTheTestProducer(string mismatch)
    {
        using var fixture = new Fixture();
        var result = await fixture.RunAsync();
        var declaration = fixture.Declaration;
        var project = declaration.Test!.Projects[0];
        declaration = mismatch switch
        {
            "kind" => declaration with { Kind = "other" },
            "no-test" => declaration with { Test = null },
            "no-project" => declaration with { Test = new EvidenceTestDeclaration([]) },
            "two-projects" => declaration with { Test = new EvidenceTestDeclaration([project, project]) },
            "ordinary" => declaration with { Test = new EvidenceTestDeclaration([project with { Prebuilt = false }]) },
            _ => throw new ArgumentOutOfRangeException(nameof(mismatch)),
        };
        var plan = fixture.Plan with { Profile = fixture.Plan.Profile with { Producers = [declaration] } };
        Assert.Throws<InvalidDataException>(() => TestBuildReceipt.Verify(fixture.Receipt(), plan, result, Framework));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("object")]
    [InlineData("empty")]
    [InlineData("two")]
    public async Task VerifyRequiresExactlyOneReceiptRow(string shape)
    {
        using var fixture = new Fixture();
        var result = await fixture.RunAsync();
        var receipt = JsonNode.Parse(fixture.Receipt())!.AsObject();
        var projects = receipt["projects"]!.AsArray();
        switch (shape)
        {
            case "null": receipt["projects"] = null; break;
            case "object": receipt["projects"] = new JsonObject(); break;
            case "empty": projects.Clear(); break;
            case "two": projects.Add(projects[0]!.DeepClone()); break;
        }

        Assert.Throws<InvalidDataException>(() => TestBuildReceipt.Verify(
            Encoding.UTF8.GetBytes(receipt.ToJsonString()), fixture.Plan, result, Framework));
    }

    [Theory]
    [InlineData("discoveryMilliseconds")]
    [InlineData("executionMilliseconds")]
    [InlineData("reconciliationMilliseconds")]
    public async Task ReceiptReaderRejectsEachNegativePhaseWithoutReturningRows(string field)
    {
        using var fixture = new Fixture(group: true);
        await fixture.RunAsync();
        var receipt = JsonNode.Parse(fixture.Receipt())!.AsObject();
        receipt["projects"]![0]![field] = -1;
        File.WriteAllText(fixture.ReceiptPath, receipt.ToJsonString());
        Assert.False(TestEvidenceRunSupport.TryReadReceipt(fixture.ReceiptPath, out var rows));
        Assert.Empty(rows);
    }

    [Fact]
    public async Task CountsTableLeavesTimingCellsBlankForOrdinaryRows()
    {
        using var fixture = new Fixture();
        await fixture.RunAsync();
        Assert.True(TestEvidenceRunSupport.TryReadReceipt(fixture.ReceiptPath, out var rows));
        var timed = Assert.Single(rows);
        var ordinary = timed with { Project = "ordinary.csproj", Timings = null };
        var table = TestEvidenceRunSupport.FormatCountsTable(fixture.Declaration.Id, [timed, ordinary]);
        Assert.Contains("| ordinary.csproj | 2 | 2 | 2 | 0 | 0 | Complete |  |  |  |", table, StringComparison.Ordinal);
    }

    [Fact]
    public void FrameworkNamesAreBoundedAndRestrictedToSafeCharacters()
    {
        Assert.True(TestBuildReceipt.IsFramework("net10.0-windows"));
        Assert.True(TestBuildReceipt.IsFramework(new string('a', 128)));
        Assert.False(TestBuildReceipt.IsFramework(null));
        Assert.False(TestBuildReceipt.IsFramework(""));
        Assert.False(TestBuildReceipt.IsFramework(new string('a', 129)));
        Assert.False(TestBuildReceipt.IsFramework("net10.0/other"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-digest")]
    public async Task VerifyRejectsMissingOrInvalidGroupSelectionForDiscoveredTests(string? selection)
    {
        using var fixture = new Fixture(group: true);
        var result = await fixture.RunAsync();
        var receipt = JsonNode.Parse(fixture.Receipt())!.AsObject();
        receipt["projects"]![0]!["selectionSha256"] = selection;
        Assert.Throws<InvalidDataException>(() => TestBuildReceipt.Verify(
            Encoding.UTF8.GetBytes(receipt.ToJsonString()), fixture.Plan, result, Framework));
    }

    [Fact]
    public async Task VerifyRejectsEmptySelectionDigestForDiscoveredTests()
    {
        using var fixture = new Fixture(group: true);
        var result = await fixture.RunAsync();
        var receipt = JsonNode.Parse(fixture.Receipt())!.AsObject();
        receipt["projects"]![0]!["selectionSha256"] = TestEvidenceProducer.ComputeSelectionSha256([]);
        Assert.Throws<InvalidDataException>(() => TestBuildReceipt.Verify(
            Encoding.UTF8.GetBytes(receipt.ToJsonString()), fixture.Plan, result, Framework));
    }

    private static void VerifyCase(Fixture fixture, EvidenceProducerResult result, string reason, TestRunCounts counts,
        string? subReason, TestPhaseTimings timings, bool valid)
    {
        var parsed = Enum.Parse<TestRunReason>(reason);
        var project = Assert.Single(fixture.Producer.LastProjects) with
        {
            Reason = parsed,
            Counts = counts,
            SubReason = subReason,
            SelectionSha256 = counts.Discovered > 0 ? TestEvidenceProducer.ComputeSelectionSha256([PrivateName])
                : parsed == TestRunReason.EmptyDiscovery ? TestEvidenceProducer.ComputeSelectionSha256([]) : null,
        };
        var outcome = TestRunReasons.Aggregate([parsed]);
        var claim = result with
        {
            Outcome = outcome,
            SatisfiedAssertionIds = outcome == EvidenceProducerOutcome.Passed ? [EvidenceTestProducerContract.AssertionId] : [],
            Diagnostic = TestEvidenceProducer.FormatDiagnostic([project]),
            ElapsedMilliseconds = 1000,
        };
        var receipt = new TestBuildReceipt(fixture.Declaration.Id, fixture.Binding, Framework, timings);
        var bytes = TestEvidenceProducer.SerializeReceipt([project], receipt);
        if (valid)
        {
            TestBuildReceipt.Verify(bytes, fixture.Plan, claim, Framework);
        }
        else
        {
            Assert.Throws<InvalidDataException>(() => TestBuildReceipt.Verify(bytes, fixture.Plan, claim, Framework));
        }
    }

    private sealed class Fixture : IDisposable
    {
        internal const string ProjectPath = "tests/Pilot/Pilot.csproj";
        private readonly TestDirectory _directory = TestDirectory.Create();

        internal Fixture(bool group = false, string scenario = "pass")
        {
            // The producer canonicalizes symlink ancestors, including macOS's /var -> /private/var.
            Root = OperatingSystem.IsMacOS() && _directory.Path.StartsWith("/var/", StringComparison.Ordinal)
                ? TestPathUtils.PathUnder("/private", _directory.Path[1..])
                : _directory.Path;
            ProjectDirectory = TestPathUtils.PathUnder(Root, "tests", "Pilot");
            Directory.CreateDirectory(ProjectDirectory);
            File.WriteAllText(TestPathUtils.PathUnder(ProjectDirectory, "Pilot.csproj"), "<Project />");
            Runner = new ScriptedRunner(scenario);
            Binding = new EvidenceTestBuildBinding(new string('a', 64), new string('b', 64));
            var project = new EvidenceTestProject(ProjectPath)
            {
                Prebuilt = true,
                Group = group ? "pilot" : null,
                Filter = group || scenario == "unfiltered" ? null : "Name~selected",
                MinimumTests = scenario == "minimum" ? 3 : 2,
            };
            Declaration = TestProducerPolicyFixtures.CreateProducer(project);
            Plan = new EvidencePlan("1.4", "sample", "", "",
                new EvidenceProfile("tests", EvidenceProfileScope.Targeted, [], [Declaration], []), [], [], "")
            {
                TestBuild = Binding,
            };
            Options = new TestEvidenceProducerOptions(Root)
            {
                Prebuilt = new PrebuiltTestExecution(Binding, Framework, Runner),
                ScratchRoot = TestPathUtils.PathUnder(Root, "scratch"),
                DiagnosticsDirectory = Diagnostics,
                Progress = Progress,
            };
            Producer = new TestEvidenceProducer(Declaration.Id, Options);
        }

        internal string Root { get; }
        internal string ProjectDirectory { get; }
        internal string Diagnostics => TestPathUtils.PathUnder(Root, "diagnostics");
        internal string ReceiptPath => TestPathUtils.PathUnder(Root, "artifacts", Declaration.Id, "test", "test-receipt.json");
        internal EvidenceTestBuildBinding Binding { get; }
        internal EvidenceProducerDeclaration Declaration { get; }
        internal EvidencePlan Plan { get; }
        internal TestEvidenceProducerOptions Options { get; }
        internal TestEvidenceProducer Producer { get; }
        internal ScriptedRunner Runner { get; }
        internal StringWriter Progress { get; } = new();

        internal Task<EvidenceProducerResult> RunAsync() =>
            Producer.ProduceAsync(new EvidenceProducerContext(Plan, Declaration, TimeProvider.System,
                new EvidenceArtifactWriter(Declaration, TestPathUtils.PathUnder(Root, "artifacts", Declaration.Id))), CancellationToken.None).AsTask();

        internal byte[] Receipt() => File.ReadAllBytes(ReceiptPath);

        public void Dispose()
        {
            Progress.Dispose();
            _directory.Dispose();
        }
    }

    internal sealed class ScriptedRunner(string scenario) : IChildProcessRunner
    {
        internal List<ChildProcessRequest> Requests { get; } = [];

        public Task<ChildProcessResult> RunAsync(ChildProcessRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request);
            if (scenario == "throw")
            {
                throw new InvalidOperationException(PrivateError);
            }

            if (request.Arguments[0] == "msbuild")
            {
                var framework = scenario switch
                {
                    "framework" => "net9.0",
                    "padded-framework" => Framework + " ",
                    _ => Framework,
                };
                var properties = JsonSerializer.Serialize(new
                {
                    Properties = new
                    {
                        TargetFramework = framework,
                        TargetFrameworks = scenario == "framework-list" ? Framework : "",
                        RunSettingsFilePath = scenario == "settings" ? "private.runsettings" : "",
                        VSTestSetting = "",
                        TestingPlatformDotnetTestSupport = scenario == "runner" ? "true" : "false",
                    },
                });
                if (scenario == "evaluation")
                {
                    return Task.FromResult(new ChildProcessResult(true, 1, "", PrivateError));
                }

                return Task.FromResult(new ChildProcessResult(true, 0, properties, PrivateError));
            }

            if (scenario == "ordinary" && request.Arguments[0] is "restore" or "build")
            {
                return Task.FromResult(new ChildProcessResult(true, 0, "", ""));
            }

            if (request.Arguments.Contains("--list-tests"))
            {
                var listing = scenario switch
                {
                    "empty" => "",
                    "duplicate" => $"    {PrivateName}\n    {PrivateName}\n",
                    _ => $"    {PrivateName}\n    Private.Case.Two\n",
                };
                return Task.FromResult(new ChildProcessResult(true, scenario == "discovery" ? 1 : 0,
                    scenario == "listing-shape" ? PrivateError : DotnetCliTestRunSource.ListingMarker + "\n" + listing, PrivateError));
            }

            if (scenario == "aborted")
            {
                return Task.FromResult(new ChildProcessResult(true, 1, "", PrivateError));
            }

            var directory = request.Arguments[request.Arguments.ToList().IndexOf("--results-directory") + 1];
            var second = scenario switch
            {
                "failed" => """<UnitTestResult testName="Private.Case.Two" outcome="Failed" />""",
                "skipped" => """<UnitTestResult testName="Private.Case.Two" outcome="NotExecuted" />""",
                "missing" => "",
                "unexpected" => """<UnitTestResult testName="Private.Case.Two" outcome="Passed" /><UnitTestResult testName="Private.Case.Other" outcome="Passed" />""",
                _ => """<UnitTestResult testName="Private.Case.Two" outcome="Passed" />""",
            };
            var total = scenario == "missing" ? 1 : scenario == "unexpected" ? 3 : 2;
            if (scenario != "stale")
            {
                File.WriteAllText(TestPathUtils.PathUnder(directory, DotnetCliTestRunSource.ResultsFileName),
                    $"""<TestRun><Results><UnitTestResult testName="{PrivateName}" outcome="Passed" />{second}</Results><ResultSummary><Counters total="{total}" /></ResultSummary></TestRun>""");
            }

            return Task.FromResult(new ChildProcessResult(true, scenario == "failed" ? 1 : 0, "", PrivateError,
                OutputLimitExceeded: scenario == "incomplete"));
        }
    }
}
