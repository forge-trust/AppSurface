using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Supervision;

namespace ForgeTrust.AppSurface.Evidence.Observation.Qualification;

internal static partial class EvidenceObservationWorkerExecution
{
    /// <summary>Runs protected execution after the actual authenticated READY connection.</summary>
    internal static async Task<EvidenceManifest> RunAsync(string controlChannel, CancellationToken cancellationToken,
        Action<EvidenceAllocationFailureDiagnostic>? diagnosticSink = null)
    {
        var worker = await EvidenceLinuxWorkerSupervisor.ConnectAsync(controlChannel, cancellationToken).ConfigureAwait(false);
        return await RunAuthenticatedAsync(worker, cancellationToken, diagnosticSink).ConfigureAwait(false);
    }
}
