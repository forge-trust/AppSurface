using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Supervision;

namespace ForgeTrust.AppSurface.Evidence.Observation.Qualification;

internal static partial class EvidenceObservationWorkerExecution
{
    /// <summary>Runs ordinary protected execution after the actual authenticated READY connection.</summary>
    /// <remarks>
    /// A private compiled N04 image performs the genuine wait request before creating a lifecycle, admission or
    /// output allocator. A changed broker rejects before request serialization and reaches the ordinary
    /// worker error boundary without the lifecycle's FailFast cleanup. The caller token is unchanged.
    /// An unexpected accepted reply rejects with ASEVD410. No runtime selector or execution grant exists;
    /// ordinary builds create no checkpoint and run the resolved protected execution path.
    /// </remarks>
    internal static async Task<EvidenceManifest> RunAsync(string controlChannel, CancellationToken cancellationToken,
        Action<EvidenceAllocationFailureDiagnostic>? diagnosticSink = null,
        Action<EvidenceOriginalCancellationObservation>? cancellationSink = null)
    {
        var worker = await EvidenceLinuxWorkerSupervisor.ConnectAsync(controlChannel, cancellationToken).ConfigureAwait(false);
#if EVIDENCE_PRIVATE_ACCEPTED_WORK
        if (EvidenceNativeQualification.OwnerDeathAcceptedWorkEnabled)
        {
            await worker.RunAcceptedBlockedWorkUntilOwnerLossAsync(cancellationToken).ConfigureAwait(false);
            throw new EvidenceAdmissionException("ASEVD410", "The private owner-death observation unexpectedly completed.");
        }
        if (EvidenceNativeQualification.N16StopWaitEnabled)
        {
            await worker.RunAcceptedBlockedWorkStopWaitAsync(cancellationToken, CancellationToken.None, CancellationToken.None)
                .ConfigureAwait(false);
            throw new EvidenceAdmissionException("ASEVD410", "The private N16 control race completed without product admission.");
        }
#endif
        if (EvidenceNativeQualification.PeerReplacementEnabled)
        {
            await worker.WaitForOwnedExitAsync(cancellationToken).ConfigureAwait(false);
            throw new EvidenceAdmissionException("ASEVD410", "The fixed N04 peer probe unexpectedly accepted a protected wait reply.");
        }
        return await RunAuthenticatedAsync(worker, cancellationToken,
            diagnosticSink, cancellationSink, EvidenceNativeQualification.CreateCancellationCheckpoint(),
            EvidenceFixedSynchronousInputFactory.CreateForProtectedRole()).ConfigureAwait(false);
    }
}
