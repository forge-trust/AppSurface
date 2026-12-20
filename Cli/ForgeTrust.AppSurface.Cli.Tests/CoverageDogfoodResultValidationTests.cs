extern alias DogfoodAssembly;

using System.Text.Json.Nodes;
using ForgeTrust.AppSurface.Coverage;
using ForgeTrust.AppSurface.Evidence.Coverage;
using CoverageDogfoodResultValidation = DogfoodAssembly::CoverageDogfoodResultValidation;

namespace ForgeTrust.AppSurface.Cli.Tests;

/// <summary>Checks the Dogfood adapter's bounded parsing and validation of installed v3 CLI results.</summary>
public sealed class CoverageDogfoodResultValidationTests
{
    private const long OperationByteLimit = 1024;

    [Theory]
    [InlineData("accept", false)]
    [InlineData("accept", true)]
    [InlineData("verify", false)]
    [InlineData("verify", true)]
    public void Aggregate_only_accepts_current_results_without_patch_applicability(string operation, bool explicitNull)
    {
        using var root = TestDirectory.Create();
        var path = ResultFile(root, operation, accepted: operation == "accept", patchOutcome: "PatchNotRequested",
            includeApplicability: explicitNull, nullApplicability: explicitNull);

        var accounting = CoverageDogfoodResultValidation.ReadV3OperationResult(
            path, operation, CoverageGateMode.AggregateOnly, OperationByteLimit);

        Assert.Equal(operation, accounting.Operation);
        Assert.Equal(OperationByteLimit, accounting.LimitBytes);
    }

    [Fact]
    public void Aggregate_only_requires_acceptance_on_accept()
    {
        using var root = TestDirectory.Create();
        var path = ResultFile(root, "accept", accepted: false, patchOutcome: "PatchNotRequested");

        Assert.Throws<InvalidDataException>(() => CoverageDogfoodResultValidation.ReadV3OperationResult(
            path, "accept", CoverageGateMode.AggregateOnly, OperationByteLimit));
    }

    [Theory]
    [InlineData("PatchAccepted")]
    [InlineData("PatchNotRequested")]
    public void Aggregate_only_rejects_forged_patch_claims(string patchOutcome)
    {
        using var root = TestDirectory.Create();
        var path = ResultFile(root, "accept", accepted: true, patchOutcome: patchOutcome, includeApplicability: true);

        Assert.Throws<InvalidDataException>(() => CoverageDogfoodResultValidation.ReadV3OperationResult(
            path, "accept", CoverageGateMode.AggregateOnly, OperationByteLimit));
    }

    [Fact]
    public void Aggregate_and_patch_accepts_only_patch_accepted_with_applicability()
    {
        using var root = TestDirectory.Create();
        var path = ResultFile(root, "accept", accepted: true, patchOutcome: "PatchAccepted",
            includeApplicability: true, validApplicability: true);

        CoverageDogfoodResultValidation.ReadV3OperationResult(path, "accept", CoverageGateMode.AggregateAndPatch, OperationByteLimit);
    }

    [Theory]
    [InlineData("PatchNotRequested", true, false)]
    [InlineData("PatchAccepted", false, false)]
    [InlineData("PatchAccepted", true, true)]
    public void Aggregate_and_patch_rejects_missing_or_inconsistent_patch_claims(
        string patchOutcome, bool includeApplicability, bool nullApplicability)
    {
        using var root = TestDirectory.Create();
        var path = ResultFile(root, "accept", accepted: true, patchOutcome: patchOutcome,
            includeApplicability: includeApplicability, nullApplicability: nullApplicability);

        Assert.Throws<InvalidDataException>(() => CoverageDogfoodResultValidation.ReadV3OperationResult(
            path, "accept", CoverageGateMode.AggregateAndPatch, OperationByteLimit));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public void Terminal_result_uses_the_inclusive_cli_byte_limit(int excessBytes, bool admitted)
    {
        using var root = TestDirectory.Create();
        var path = root.WriteFile("result.json", Envelope("collect", new()).ToJsonString());
        var padding = CoverageFanInCliProtocol.MaximumResultBytes - checked((int)new FileInfo(path).Length) + excessBytes;
        File.AppendAllText(path, new string(' ', padding));

        if (admitted)
        {
            var result = CoverageDogfoodResultValidation.ReadV3OperationResult(
                path, "collect", CoverageGateMode.AggregateAndPatch, OperationByteLimit);
            Assert.Equal("collect", result.Operation);
        }
        else
        {
            var error = Assert.Throws<InvalidDataException>(() => CoverageDogfoodResultValidation.ReadV3OperationResult(
                path, "collect", CoverageGateMode.AggregateAndPatch, OperationByteLimit));
            Assert.Equal("The v3 operation result exceeds the terminal JSON byte limit.", error.Message);
        }
    }

    [Theory]
    [InlineData(3_999_999L, 1L, true)]
    [InlineData(3_999_999L, 2L, false)]
    [InlineData(long.MaxValue, 1L, false)]
    [InlineData(1L, long.MaxValue, false)]
    public void Record_counters_cannot_exceed_the_combined_admission_limit(long lines, long branches, bool admitted)
    {
        using var root = TestDirectory.Create();
        var path = root.WriteFile("result.json", Envelope("capture", new(), lines, branches).ToJsonString());

        if (admitted)
        {
            var accounting = CoverageDogfoodResultValidation.ReadV3OperationResult(
                path, "capture", CoverageGateMode.AggregateOnly, OperationByteLimit);
            Assert.Equal(lines, accounting.LineRecords);
            Assert.Equal(branches, accounting.BranchRecords);
        }
        else
        {
            var error = Assert.Throws<InvalidDataException>(() => CoverageDogfoodResultValidation.ReadV3OperationResult(
                path, "capture", CoverageGateMode.AggregateOnly, OperationByteLimit));
            Assert.Equal("V3 proof counters exceed unchanged admission limits.", error.Message);
        }
    }

    [Theory]
    [InlineData(CoverageFanInPublication.MaximumStagedFiles, true)]
    [InlineData(CoverageFanInPublication.MaximumStagedFiles + 1, false)]
    public void Staged_file_counter_uses_the_publication_limit_including_the_completion_marker(int stagedFiles, bool admitted)
    {
        using var root = TestDirectory.Create();
        var path = root.WriteFile("result.json", Envelope("capture", new(), stagedFiles: stagedFiles).ToJsonString());

        if (admitted)
        {
            var accounting = CoverageDogfoodResultValidation.ReadV3OperationResult(
                path, "capture", CoverageGateMode.AggregateOnly, OperationByteLimit);
            Assert.Equal(stagedFiles, accounting.StagedFiles);
        }
        else
        {
            var error = Assert.Throws<InvalidDataException>(() => CoverageDogfoodResultValidation.ReadV3OperationResult(
                path, "capture", CoverageGateMode.AggregateOnly, OperationByteLimit));
            Assert.Equal("V3 proof counters exceed unchanged admission limits.", error.Message);
        }
    }

    [Theory]
    [InlineData("usedBytes", -1L, "fixed byte limit")]
    [InlineData("usedBytes", 1025L, "fixed byte limit")]
    [InlineData("limitBytes", 1023L, "fixed byte limit")]
    [InlineData("xmlBytes", -1L, "Negative v3 proof accounting")]
    [InlineData("jsonBytes", -1L, "Negative v3 proof accounting")]
    [InlineData("xmlBytes", 101L, "unchanged admission limits")]
    [InlineData("jsonBytes", 101L, "unchanged admission limits")]
    [InlineData("stagedBytes", 101L, "unchanged admission limits")]
    public void Operation_accounting_cannot_claim_unobserved_or_over_budget_bytes(string field, long value, string reason)
    {
        using var root = TestDirectory.Create();
        var envelope = Envelope("collect", new());
        envelope["result"]!["accounting"]![field] = value;
        var path = root.WriteFile("result.json", envelope.ToJsonString());

        var error = Assert.Throws<InvalidDataException>(() => CoverageDogfoodResultValidation.ReadV3OperationResult(
            path, "collect", CoverageGateMode.AggregateOnly, OperationByteLimit));
        Assert.Contains(reason, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Gate_result_cannot_be_qualified_against_an_unknown_gate_mode()
    {
        using var root = TestDirectory.Create();
        var path = ResultFile(root, "accept", accepted: true, patchOutcome: "PatchNotRequested");
        var error = Assert.Throws<InvalidDataException>(() => CoverageDogfoodResultValidation.ReadV3OperationResult(
            path, "accept", (CoverageGateMode)int.MaxValue, OperationByteLimit));
        Assert.Equal("The v3 result gate mode is invalid.", error.Message);
    }

    private static string ResultFile(TestDirectory root, string operation, bool accepted, string patchOutcome,
        bool includeApplicability = false, bool nullApplicability = false, bool validApplicability = false)
    {
        var result = new JsonObject
        {
            ["verified"] = true,
            ["accepted"] = accepted,
            ["patchOutcome"] = patchOutcome,
        };
        if (includeApplicability)
            result["patchApplicability"] = nullApplicability ? null : validApplicability ? ValidApplicability() : new JsonObject { ["forged"] = true };

        return root.WriteFile("result.json", Envelope(operation, result).ToJsonString());
    }

    private static JsonObject Envelope(string operation, JsonObject result, long lines = 0, long branches = 0,
        long stagedFiles = 1)
    {
        result["outcome"] = "succeeded";
        result["accounting"] = new JsonObject
        {
            ["usedBytes"] = 100,
            ["limitBytes"] = OperationByteLimit,
            ["xmlBytes"] = 20,
            ["jsonBytes"] = 30,
            ["lineRecords"] = lines,
            ["branchRecords"] = branches,
            ["stagedBytes"] = 50,
            ["stagedFiles"] = stagedFiles,
        };
        return new JsonObject
        {
            ["schemaVersion"] = 3,
            ["operation"] = operation,
            ["status"] = "succeeded",
            ["result"] = result,
        };
    }

    private static JsonObject ValidApplicability()
    {
        static JsonObject Metric() => new()
        {
            ["outcome"] = "measured",
            ["reason"] = "reported-points",
            ["changedLines"] = 1,
            ["measurable"] = 1,
            ["covered"] = 1,
            ["percent"] = 100,
        };
        static JsonObject MetricSet() => new() { ["line"] = Metric(), ["branch"] = Metric() };

        return new JsonObject { ["primary"] = MetricSet(), ["composed"] = MetricSet() };
    }
}
