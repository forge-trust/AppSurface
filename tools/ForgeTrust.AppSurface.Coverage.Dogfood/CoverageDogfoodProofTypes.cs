using System.Diagnostics;

/// <summary>Validated operation counters retained in the adapter proof.</summary>
internal sealed record OperationAccounting(string Operation, long UsedBytes, long LimitBytes,
    long XmlBytes, long JsonBytes, long LineRecords, long BranchRecords, long StagedBytes, long StagedFiles);
/// <summary>Identifies the native producer and the exact manifest bytes.</summary>
internal sealed record CaptureBinding(string ProducerId, string ManifestSha256);
/// <summary>One observed command's elapsed time, peak memory and exit status.</summary>
internal sealed record ProcessMeasurement(string Stage, double ElapsedMilliseconds, long? PeakWorkingSetBytes, int ExitCode);

/// <summary>Collects command observations and policy measurements for one adapter invocation.</summary>
internal sealed class InvocationMeasurements
{
    internal long StartedAt { get; } = Stopwatch.GetTimestamp();
    internal List<ProcessMeasurement> Processes { get; } = [];
    internal long ExpectedPatchBudgetBytes { get; set; }
    internal string? VerifiedCollectorVersion { get; set; }
    internal void Record(string stage, double elapsedMilliseconds, long? peakWorkingSetBytes, int exitCode) =>
        Processes.Add(new(stage, elapsedMilliseconds, peakWorkingSetBytes, exitCode));
}

/// <summary>Reports the host platform used by the adapter's native producer selection and proof.</summary>
internal static class DogfoodPlatform
{
    internal static string Current => OperatingSystem.IsMacOS() ? "Darwin"
        : OperatingSystem.IsLinux() ? "Linux" : OperatingSystem.IsWindows() ? "Windows" : "unsupported";
}
