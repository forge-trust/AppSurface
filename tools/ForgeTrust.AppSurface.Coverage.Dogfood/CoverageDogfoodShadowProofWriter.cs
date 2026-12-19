using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using ForgeTrust.AppSurface.Coverage;
using ForgeTrust.AppSurface.Coverage.NativeInventory;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Coverage;

/// <summary>Writes the v3 adapter proof after the installed commands have been validated.</summary>
internal static class CoverageDogfoodShadowProofWriter
{
    private const string ShadowProofFileName = "shadow-proof.json";
    private static readonly JsonSerializerOptions Json = CoverageDogfoodPolicyWriter.Json;

    /// <summary>Publishes native capture proof bound to the manifest and the validated request policy's limits.</summary>
    internal static Task WriteNativeShadowProofAsync(string output, CoverageFanInPolicy policy,
        string gitVersion, InvocationMeasurements measurements, IReadOnlyList<OperationAccounting> accounting,
        string? expectedPatchSha256, CaptureBinding captureBinding)
        => WriteShadowProofAsync(output, policy, gitVersion, measurements, accounting,
            expectedPatchSha256, captureBinding);

    /// <summary>Publishes fan-in proof using the validated request policy's limits.</summary>
    internal static Task WriteFanInShadowProofAsync(string output, CoverageFanInPolicy policy,
        string gitVersion, InvocationMeasurements measurements, IReadOnlyList<OperationAccounting> accounting,
        string? expectedPatchSha256)
        => WriteShadowProofAsync(output, policy, gitVersion, measurements, accounting,
            expectedPatchSha256, null);

    private static async Task WriteShadowProofAsync(string output, CoverageFanInPolicy policy,
        string gitVersion, InvocationMeasurements measurements, IReadOnlyList<OperationAccounting> accounting,
        string? expectedPatchSha256, CaptureBinding? captureBinding)
    {
        if (accounting.Count == 0)
            throw new InvalidDataException("The v3 shadow is missing operation-local decoded/staged budget accounting.");
        var limits = policy.Limits!;
        var budgetWithinLimit = accounting.All(entry => entry.UsedBytes <= entry.LimitBytes && entry.LimitBytes == limits.TotalBytes);
        if (!budgetWithinLimit)
            throw new InvalidDataException("The v3 shadow exceeded a recorded existing operation limit.");
        var outputFiles = Directory.EnumerateFiles(output, "*", SearchOption.AllDirectories)
            .Where(path => !string.Equals(Path.GetFileName(path), ShadowProofFileName, StringComparison.Ordinal))
            .Select(path => new FileInfo(path)).ToArray();
        var outputBytes = outputFiles.Aggregate(0L, (sum, file) => checked(sum + file.Length));
        using var ownProcess = Process.GetCurrentProcess();
        var ownPeak = CoverageProcessTelemetry.TryGetPeakWorkingSet(ownProcess);
        var observedPeaks = measurements.Processes.Where(x => x.PeakWorkingSetBytes is > 0)
            .Select(x => x.PeakWorkingSetBytes!.Value).Concat(ownPeak is { } ownValue ? [ownValue] : Array.Empty<long>()).ToArray();
        var commandsWithinDeadline = measurements.Processes.All(x => x.ElapsedMilliseconds <= limits.OperationSeconds * 1000d);
        if (!commandsWithinDeadline)
            throw new InvalidDataException("The v3 shadow exceeded a recorded existing operation limit.");
        var operation = captureBinding is null ? "fanin" : "native";
        var proof = new
        {
            schemaVersion = 1,
            contractVersion = policy.ContractVersion,
            reportProfileId = policy.ReportProfileId,
            operation,
            run = new { scope = policy.Run.RunScope, id = policy.Run.RunId, attempt = policy.Run.Attempt },
            source = new { commit = policy.Source.Commit, tree = policy.Source.Tree, sdk = policy.Source.Sdk, configuration = policy.Source.Configuration },
            collector = new { packageId = NativeCoverageProducerInventory.V3CollectorPackageId, verifiedVersion = measurements.VerifiedCollectorVersion },
            runtime = new
            {
                operatingSystem = RuntimeInformation.OSDescription,
                architecture = RuntimeInformation.OSArchitecture.ToString(),
                framework = RuntimeInformation.FrameworkDescription,
                gitVersion
            },
            host = new
            {
                platform = DogfoodPlatform.Current,
                osArchitecture = RuntimeInformation.OSArchitecture.ToString(),
                processArchitecture = RuntimeInformation.ProcessArchitecture.ToString()
            },
            diff = new { baseCommit = policy.Gate.DiffBase, expectedPatchSha256 },
            limits = new { totalBytes = limits.TotalBytes, operationSeconds = limits.OperationSeconds, identitySeconds = limits.IdentitySeconds },
            accounting = new
            {
                scopeId = NativeCoverageProducerInventory.V3AccountingScopeId,
                scope = "UsedBytes is the existing logical operation budget for streams, distinct Git blob work, retained inputs, and staged publication; it does not measure XML DOM heap or peak staged storage.",
                operations = accounting,
                maximumOperationUsedBytes = accounting.Max(x => x.UsedBytes),
                logicalOperationBudgetWithinTotalBytes = budgetWithinLimit,
                expectedPatchDiffBytes = measurements.ExpectedPatchBudgetBytes,
                maximumAdmittedXmlBytes = accounting.Max(x => x.XmlBytes),
                maximumAdmittedJsonBytes = accounting.Max(x => x.JsonBytes),
                maximumAdmittedRecords = accounting.Max(x => x.LineRecords + x.BranchRecords),
                maximumStagedBytes = accounting.Max(x => x.StagedBytes),
                maximumStagedFiles = accounting.Max(x => x.StagedFiles)
            },
            retainedOutput = new { bytes = outputBytes, files = outputFiles.Length },
            process = new
            {
                peakWorkingSetMeasurement = "Maximum observed Process.PeakWorkingSet64 for this adapter and its direct child processes; child Git processes supervised inside the CLI are not sampled individually.",
                peakWorkingSetBytes = observedPeaks.Length == 0 ? (long?)null : observedPeaks.Max(),
                measuredProcessCount = observedPeaks.Length,
                elapsedMilliseconds = Stopwatch.GetElapsedTime(measurements.StartedAt).TotalMilliseconds,
                commandsWithinOperationDeadline = commandsWithinDeadline,
                commands = measurements.Processes
            },
            completed = true
        };
        var proofPath = EvidenceArtifactValidation.GetContainedPath(output, ShadowProofFileName);
        if (captureBinding is null)
            await File.WriteAllBytesAsync(proofPath, JsonSerializer.SerializeToUtf8Bytes(proof, Json));
        else
        {
            var proofJson = JsonSerializer.SerializeToNode(proof, Json)!.AsObject();
            proofJson.Add("captureBinding", JsonSerializer.SerializeToNode(captureBinding, Json));
            await File.WriteAllBytesAsync(proofPath, JsonSerializer.SerializeToUtf8Bytes(proofJson, Json));
        }
    }

    internal static CaptureBinding ReadCaptureBinding(string manifestPath, string producerId, long maximumBytes)
    {
        using var manifest = File.OpenRead(manifestPath);
        return new(producerId, CoverageFanInIO.HashStream(manifest, maximumBytes, CancellationToken.None));
    }

}
