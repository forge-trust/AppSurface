using System.Text;

namespace ForgeTrust.AppSurface.Evidence.Supervision;

/// <summary>Failure checkpoints reported by the empty Observation worker in CI.</summary>
internal enum LinuxObservationWorkerPhase
{
    Budget,
    Resolve,
    Admit,
    Allocate,
    Cleanup,
    Collect,
    Exit,
}

/// <summary>Closed phases of the allocation/activation callback; None means it was not entered.</summary>
internal enum EvidenceAllocationPhase { None, BeforeAllocation, Allocation, BeforeActivation, Activation, Completed }

/// <summary>Transfers only closed diagnostics from the original joined stderr pump.</summary>
internal static class LinuxObservationWorkerFailure
{
    private const string Prefix = "ASEVDOBS:";
    private static readonly string[] Markers =
        (from phase in Enum.GetValues<LinuxObservationWorkerPhase>()
         from error in Enum.GetValues<EvidenceNativeObservationErrorKind>()
         select Mark(phase, error)).ToArray();

    internal static string Mark(LinuxObservationWorkerPhase phase, EvidenceNativeObservationErrorKind error) =>
        $"{Prefix}{phase}:{error}";

    internal static string? Read(SupervisionOutputReceipt? output)
    {
        if (output is not { Successful: true } || output.Stderr.Prefix.IsDefaultOrEmpty
            || output.Stderr.Prefix.Length > 2048 || output.Stderr.ReceivedBytes != output.Stderr.Prefix.Length)
            return null;
        return Read(output.Stderr.Prefix.AsSpan());
    }

    private static string? Read(ReadOnlySpan<byte> bytes)
    {
        string? reported = null;
        var lines = Encoding.ASCII.GetString(bytes).Split('\n');
        foreach (var line in lines.AsSpan(0, lines.Length - 1))
        {
            if (!line.StartsWith(Prefix, StringComparison.Ordinal)) continue;
            if (reported is not null || Array.IndexOf(Markers, line) < 0) return null;
            reported = line;
        }
        return reported;
    }
}
