using ForgeTrust.AppSurface.Evidence.Contracts;

namespace ForgeTrust.AppSurface.Evidence.Supervision;

/// <summary>Protected job ceiling and wire units for the shared Evidence stage limits.</summary>
/// <remarks>These are upper bounds only. Both peers validate their own inputs and charge elapsed time
/// against the original job. Whole-unit conversions round down so they cannot extend an allowance.</remarks>
internal static class SupervisionTimeLimits
{
    /// <summary>Maximum original job remainder accepted in the ready response.</summary>
    internal const long JobSeconds = TimeSpan.SecondsPerHour;
    /// <summary>Same ceiling for the preparation frame.</summary>
    internal const long JobMilliseconds = JobSeconds * TimeSpan.MillisecondsPerSecond;
    /// <summary>Same ceiling for the owner's systemd runtime.</summary>
    internal const ulong JobMicroseconds = (ulong)(JobSeconds * TimeSpan.MicrosecondsPerSecond);
    /// <summary>Maximum original job remainder for monotonic allowance checks.</summary>
    internal static readonly TimeSpan Job = TimeSpan.FromSeconds(JobSeconds);

    /// <summary>Maximum requested admission duration in whole seconds.</summary>
    internal static readonly int AdmissionSeconds = checked((int)EvidenceRunBudgetLimits.Admission.TotalSeconds);
    /// <summary>Maximum requested startup duration in whole seconds.</summary>
    internal static readonly int StartSeconds = checked((int)EvidenceRunBudgetLimits.Start.TotalSeconds);
    /// <summary>Maximum requested collection reserve in whole seconds.</summary>
    internal static readonly int CollectionSeconds = checked((int)EvidenceRunBudgetLimits.Collection.TotalSeconds);
    /// <summary>Maximum cumulative cleanup reserve in whole seconds.</summary>
    internal static readonly int CleanupSeconds = checked((int)EvidenceRunBudgetLimits.Cleanup.TotalSeconds);
    /// <summary>Maximum stop grace within cleanup in whole seconds.</summary>
    internal static readonly int StoppingSeconds = checked((int)EvidenceRunBudgetLimits.Stopping.TotalSeconds);
    /// <summary>Maximum stop grace for the owner's systemd timeout.</summary>
    internal static readonly ulong StoppingMicroseconds =
        checked((ulong)(EvidenceRunBudgetLimits.Stopping.Ticks / TimeSpan.TicksPerMicrosecond));
}
