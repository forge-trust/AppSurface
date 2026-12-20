namespace ForgeTrust.AppSurface.Evidence.Coverage;

/// <summary>Stable execution status names written to timings.json and shared with workflow consumers.</summary>
internal static class CoverageTimingExecutionStatusNames
{
    /// <summary>The project is scheduled and has yet to start.</summary>
    internal const string Pending = "pending";

    /// <summary>The project command has started.</summary>
    internal const string Running = "running";

    /// <summary>The project command returned a result, including nonzero exits.</summary>
    internal const string Completed = "completed";

    /// <summary>The project ended without a completed result.</summary>
    internal const string Terminated = "terminated";

    /// <summary>The project was still pending when the run stopped after a terminal failure.</summary>
    internal const string SkippedAfterTerminal = "skipped-after-terminal";

    /// <summary>The complete set of names accepted from project timing records.</summary>
    internal static IReadOnlyList<string> All { get; } = Array.AsReadOnly(
        new[] { Pending, Running, Completed, Terminated, SkippedAfterTerminal });
}
