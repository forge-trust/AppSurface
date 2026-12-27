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
#if EVIDENCE_PRIVATE_N04
        // Exercise the real next control connection before dispatching any work.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(GetFinalStoppingAllowance(worker.JobRemaining,
            TimeSpan.FromSeconds(worker.Descriptor.StoppingSeconds)));
        Console.Error.Write(LinuxSlotNegativeObservation.BrokerReady);
        try
        {
            await worker.RequestStopAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (EvidenceAdmissionException error) when (error.Code == "ASEVD402")
        {
            Console.Error.WriteLine(LinuxObservationWorkerFailure.Mark(
                LinuxObservationWorkerPhase.Cleanup, EvidenceNativeObservationErrorKind.Admission));
            throw;
        }
        throw new InvalidOperationException("Unexpected N04 control acknowledgement.");
#else
        return await RunAuthenticatedAsync(worker, cancellationToken, diagnosticSink).ConfigureAwait(false);
#endif
    }
}
