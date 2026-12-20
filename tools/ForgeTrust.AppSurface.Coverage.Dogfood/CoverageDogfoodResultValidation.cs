using System.Text.Json;
using ForgeTrust.AppSurface.Coverage;
using ForgeTrust.AppSurface.Coverage.NativeInventory;
using ForgeTrust.AppSurface.Evidence.Coverage;

/// <summary>Validates the installed CLI's v3 terminal result before recording its accounting.</summary>
internal static class CoverageDogfoodResultValidation
{
    /// <summary>Checks operation identity, budget accounting, and any gate outcome from one bounded result snapshot.</summary>
    /// <param name="path">The installed CLI's committed result file for this command.</param>
    /// <param name="operation">The operation supplied to the CLI.</param>
    /// <param name="gateMode">The selected coverage gate mode for acceptance and verification.</param>
    /// <param name="expectedLimit">The fixed operation byte budget from the request policy.</param>
    /// <returns>The qualified accounting projected into the adapter proof.</returns>
    internal static OperationAccounting ReadV3OperationResult(
        string path, string operation, CoverageGateMode gateMode, long expectedLimit)
    {
        using var stream = File.OpenRead(path);
        var bytes = BoundedEvidenceDocument.Read(stream, CoverageFanInCliProtocol.MaximumResultBytes)
            ?? throw new InvalidDataException("The v3 operation result exceeds the terminal JSON byte limit.");
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 64 });
        var result = CoverageFanInCliProtocol.RequireSuccessfulResult(document.RootElement, 3, operation);

        var accounting = ReadAccounting(result.GetProperty("accounting"), operation, expectedLimit);
        if (operation is "accept" or "verify")
        {
            if (gateMode is not (CoverageGateMode.AggregateOnly or CoverageGateMode.AggregateAndPatch))
                throw new InvalidDataException("The v3 result gate mode is invalid.");

            CoverageFanInCliProtocol.RequireVerifiedGateResult(result, 3, operation,
                patchRequired: gateMode == CoverageGateMode.AggregateAndPatch);
        }
        return accounting;
    }

    private static OperationAccounting ReadAccounting(JsonElement accounting, string operation, long expectedLimit)
    {
        var used = accounting.GetProperty("usedBytes").GetInt64();
        var limit = accounting.GetProperty("limitBytes").GetInt64();
        if (used < 0 || limit != expectedLimit || used > limit)
            throw new InvalidDataException("The v3 operation accounting is missing, inconsistent, or exceeds its fixed byte limit.");

        long Counter(string name)
        {
            var value = accounting.GetProperty(name).GetInt64();
            if (value < 0) throw new InvalidDataException("Negative v3 proof accounting.");
            return value;
        }

        var record = new OperationAccounting(operation, used, limit, Counter("xmlBytes"), Counter("jsonBytes"),
            Counter("lineRecords"), Counter("branchRecords"), Counter("stagedBytes"), Counter("stagedFiles"));
        var maximumRecords = NativeCoverageProducerInventory.V3MaximumAdmittedRecords;
        if (record.XmlBytes > used || record.JsonBytes > used || record.StagedBytes > used
            || record.LineRecords > maximumRecords || record.BranchRecords > maximumRecords - record.LineRecords
            || record.StagedFiles > NativeCoverageProducerInventory.V3MaximumStagedFiles)
            throw new InvalidDataException("V3 proof counters exceed unchanged admission limits.");
        return record;
    }
}
