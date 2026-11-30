using System.ComponentModel;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Supervision;

namespace ForgeTrust.AppSurface.Evidence.Observation.Qualification;

/// <summary>Closed phases of the allocation/activation callback; None means it was not entered.</summary>
internal enum EvidenceAllocationPhase { None, BeforeAllocation, Allocation, BeforeActivation, Activation, Completed }

/// <summary>Closed exception categories; no exception text or runtime type names are retained.</summary>
internal enum EvidenceAllocationErrorClass { None, Unknown, OutOfMemory, Io, AccessDenied, Unsupported, Argument, Cancelled, Timeout, Admission, InvalidOperation }

/// <summary>Private diagnostic facts after joined allocation-stage failure. This record grants no authority.</summary>
/// <param name="Phase">Last callback phase.</param>
/// <param name="Operation">Last allocation operation.</param>
/// <param name="StageOutcome">Closed stage outcome.</param>
/// <param name="TerminalCode">First latched worker terminal code.</param>
/// <param name="ErrorClass">Closed exception classification.</param>
/// <param name="NativeErrno">Known direct Win32 inner errno from allocation, bounded to 1..4095; otherwise null.</param>
internal sealed record EvidenceAllocationFailureDiagnostic(EvidenceAllocationPhase Phase,
    EvidenceLinuxArtifactAllocationOperation Operation, EvidenceWorkerStageOutcome StageOutcome,
    EvidenceWorkerTerminalCode TerminalCode, EvidenceAllocationErrorClass ErrorClass, int? NativeErrno)
{
    /// <summary>Gets the fixed private diagnostic schema.</summary>
    public string Schema => "evidence-allocation-failure-v1";
}

/// <summary>Runs the empty Observation worker under its authenticated supervisor and original job deadline.</summary>
/// <remarks>The qualification executable has no Trusted or producer dispatch path.</remarks>
internal static class EvidenceObservationWorkerExecution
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
        return await RunAsync(worker, cancellationToken,
            diagnosticSink, cancellationSink, EvidenceNativeQualification.CreateCancellationCheckpoint(),
            EvidenceFixedSynchronousInputFactory.CreateForProtectedRole()).ConfigureAwait(false);
    }

    private static async Task<EvidenceManifest> RunAsync(EvidenceLinuxWorkerSupervisor worker,
        CancellationToken callerCancellation, Action<EvidenceAllocationFailureDiagnostic>? diagnosticSink,
        Action<EvidenceOriginalCancellationObservation>? cancellationSink = null,
        EvidenceOriginalCancellationCheckpoint? cancellationCheckpoint = null,
        EvidenceFixedSynchronousInputFactory? fixedInputFactory = null)
    {
        var descriptor = worker.Descriptor;
        var clock = TimeProvider.System;
        var collectionLimit = TimeSpan.FromSeconds(descriptor.CollectionSeconds);
        var (jobStartedAt, originalAllowance) = worker.JobAllowance;
        var workerPhase = LinuxObservationWorkerPhase.Budget;
        var execution = new EvidenceWorkerExecution(worker, clock, originalAllowance,
            TimeSpan.FromSeconds(descriptor.CleanupSeconds), TimeSpan.FromSeconds(descriptor.StoppingSeconds),
            collectionReserve: collectionLimit, jobAllowanceSampledAt: jobStartedAt);
        EvidenceLinuxArtifactRoot? root = null;
        Stream? privateError = null;
        EvidenceAdmissionResult? admission = null;
        try
        {
            if (fixedInputFactory is not null && !fixedInputFactory.RegisterDisposer(execution, Console.Error))
                throw new EvidenceAdmissionException("ASEVD410", "The fixed worker disposer could not be registered.");

            workerPhase = LinuxObservationWorkerPhase.Resolve;
            var resolved = await execution.ExecuteAsync(EvidenceRunStage.Admission,
                TimeSpan.FromSeconds(descriptor.AdmissionSeconds),
                async token => fixedInputFactory is null
                    ? await EvidenceObservationWorkerInputs.ResolveAsync(descriptor, token).ConfigureAwait(false)
                    : await fixedInputFactory.StallBeforeReturningTask().ConfigureAwait(false),
                callerCancellation).ConfigureAwait(false);
            if (resolved.Outcome != EvidenceWorkerStageOutcome.Passed)
                throw execution.TerminalException as EvidenceAdmissionException
                    ?? new EvidenceAdmissionException("ASEVD403", "Protected input resolution failed.");
            var plan = resolved.Value!;
            workerPhase = LinuxObservationWorkerPhase.Budget;
            var admissionLimit = TimeSpan.FromSeconds(descriptor.AdmissionSeconds);
            var stageDeadline = new EvidenceRunStageDeadline(EvidenceRunStage.Admission, admissionLimit);
            if (!EvidenceRunTimeBudget.TryCreateFromAllowance(clock, originalAllowance, jobStartedAt,
                [stageDeadline, stageDeadline], collection: collectionLimit,
                cleanup: TimeSpan.FromSeconds(descriptor.CleanupSeconds),
                stopping: TimeSpan.FromSeconds(descriptor.StoppingSeconds), out var budget))
                throw new EvidenceAdmissionException("ASEVD421", "Declared work and collection/cleanup reserves exceed the protected job budget.");

            workerPhase = LinuxObservationWorkerPhase.Admit;
            if (!budget!.TryBeginNextStage(callerCancellation, out var stage))
                throw new EvidenceAdmissionException("ASEVD421", "The protected admission deadline reserve is exhausted.");
            var admitted = await execution.ExecuteAsync(EvidenceRunStage.Admission, budget.CurrentStageRemaining,
                token => ValueTask.FromResult(EvidenceAdmissionResult.AdmitObservation(plan, worker, token)),
                callerCancellation).ConfigureAwait(false);
            if (!budget.CompleteCurrentStage(stage) || admitted.Outcome != EvidenceWorkerStageOutcome.Passed || admitted.Value is null)
                throw execution.TerminalException as EvidenceAdmissionException
                    ?? new EvidenceAdmissionException("ASEVD407", "Protected execution admission failed.");

            admission = admitted.Value;
            workerPhase = LinuxObservationWorkerPhase.Allocate;
            if (!budget.TryBeginNextStage(callerCancellation, out stage))
                throw new EvidenceAdmissionException("ASEVD421", "The protected allocation reserve is exhausted.");
            var phase = EvidenceAllocationPhase.None;
            var operation = EvidenceLinuxArtifactAllocationOperation.None;
            EvidenceN07PrecleanupFault? precleanupFault = EvidenceNativeQualification.ParentReplacementEnabled ? new() : null;
            if (cancellationCheckpoint is not null) privateError = Console.OpenStandardError();
            var allocated = await execution.ExecuteAsync(EvidenceRunStage.Admission, budget.CurrentStageRemaining,
                async token =>
                {
                    phase = EvidenceAllocationPhase.BeforeAllocation;
                    if (cancellationCheckpoint is not null)
                        await cancellationCheckpoint.WaitAtAsync(EvidenceOriginalCancellationPhase.BeforeAllocation,
                            privateError!, token, callerCancellation).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    phase = EvidenceAllocationPhase.Allocation;
                    EvidenceLinuxArtifactRoot allocatedRoot;
                    try
                    {
                        allocatedRoot = EvidenceLinuxArtifactRoot.Allocate(descriptor.OutputParent, descriptor.OutputParentIdentity,
                            descriptor.OutputSlot, descriptor.WorkerUid, descriptor.WorkerGid, out operation);
                    }
                    catch (Exception error)
                    {
                        if (precleanupFault is not null)
                        {
                            precleanupFault.Capture(operation, error);
                            try { await precleanupFault.WriteBeforeRethrowAsync(token).ConfigureAwait(false); }
                            catch (Exception) { }
                        }
                        throw;
                    }
                    root = allocatedRoot; // Retain ownership even if cancellation wins before the callback returns.
                    phase = EvidenceAllocationPhase.BeforeActivation;
                    if (cancellationCheckpoint is not null)
                        await cancellationCheckpoint.WaitAtAsync(EvidenceOriginalCancellationPhase.BeforeActivation,
                            privateError!, token, callerCancellation).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    phase = EvidenceAllocationPhase.Activation;
                    admission.Activate(allocatedRoot.Identity.ToString());
                    phase = EvidenceAllocationPhase.Completed;
                    return allocatedRoot;
                }, callerCancellation).ConfigureAwait(false);
            if (!budget.CompleteCurrentStage(stage) || allocated.Outcome != EvidenceWorkerStageOutcome.Passed)
            {
                admission.LatchFailure();
                ReportAllocationFailure(execution, allocated.Outcome, phase, operation, diagnosticSink);
                cancellationCheckpoint?.ReportJoined(execution, cancellationSink);
                throw new EvidenceAdmissionException("ASEVD409", "Fresh output allocation or activation failed.");
            }

            workerPhase = LinuxObservationWorkerPhase.Cleanup;
            if (!budget.TryAbandonStagesAndBeginCleanup(stageClosed: true))
                throw new EvidenceAdmissionException("ASEVD421", "The protected cleanup reserve is exhausted.");
            await execution.StopAndDisposeAsync().ConfigureAwait(false);
            // Snapshot the original work settlement before CollectAsync registers
            // the collection callback as a new owned task.
            var ownedWorkStopped = execution.OwnWorkStopped;
            var cleanupCompleted = execution.CleanupCompleted;
            if (execution.TerminalCode != EvidenceWorkerTerminalCode.None) admission.LatchFailure();
            if (!budget.CompleteCleanup() || !budget.TryBeginCollection())
                throw new EvidenceAdmissionException("ASEVD421", "The protected final collection reserve is exhausted.");

            workerPhase = LinuxObservationWorkerPhase.Collect;
            var collected = await execution.CollectAsync(budget.CollectionRemaining, async token =>
            {
                admission.Complete(ownedWorkStopped, cleanupCompleted);
                if (!admission.Consume(plan))
                    throw new EvidenceAdmissionException("ASEVD410", "The protected Observation did not settle.");
                var manifest = EvidenceManifestBuilder.Build(plan, [], observationOnly: true,
                    metrics: new EvidenceExecutionMetrics(CleanupCompleted: cleanupCompleted));
                await WriteAndVerifyAsync(root!, "evidence-plan.json", EvidenceCanonicalJson.Serialize(plan), token).ConfigureAwait(false);
                await WriteAndVerifyAsync(root!, "evidence-manifest.json", EvidenceObservationManifest.Serialize(manifest), token).ConfigureAwait(false);
                await WriteAndVerifyAsync(root!, "evidence-summary.json", EvidenceCanonicalJson.Serialize(new
                {
                    Mode = EvidenceExecutionMode.Observation,
                    manifest.ClaimKind,
                    manifest.Eligibility,
                    manifest.ExecutionVerdict,
                    manifest.EnvelopeStatus,
                    Procedure = "registered-protected-producer",
                    SandboxAttestation = false,
                }), token).ConfigureAwait(false);
                await root!.DisposeAsync().ConfigureAwait(false);
                root = null;
                return manifest;
            }, CancellationToken.None).ConfigureAwait(false);
            if (!budget.CompleteCollection() || collected.Outcome != EvidenceWorkerStageOutcome.Passed || collected.Value is null)
                throw new EvidenceAdmissionException("ASEVD410", "Final collection failed; output remains ineligible for publication.");
            workerPhase = LinuxObservationWorkerPhase.Exit;
            var finalAllowance = worker.JobRemaining;
            var stoppingLimit = TimeSpan.FromSeconds(descriptor.StoppingSeconds);
            using var finalDeadline = new CancellationTokenSource(finalAllowance < stoppingLimit ? finalAllowance : stoppingLimit);
            await worker.CompleteWorkerAsync(finalDeadline.Token).ConfigureAwait(false);
            return collected.Value;
        }
        catch (Exception error)
        {
            admission?.LatchFailure();
            await execution.StopAndDisposeAsync().ConfigureAwait(false);
            if (execution.OwnWorkStopped && (EvidenceNativeQualification.Current == EvidenceNativeQualificationKind.None
                || EvidenceNativeQualification.DescendantEnabled))
                try
                {
                    var failure = EvidenceNativeObservationFailure.Capture(EvidenceNativeObservationPhase.Unknown,
                        execution.TerminalException ?? error);
                    await Console.Error.WriteLineAsync(LinuxObservationWorkerFailure.Mark(workerPhase, failure.ErrorKind))
                        .ConfigureAwait(false);
                }
                catch (Exception) { } // Preserve the original worker failure.
            throw;
        }
        finally
        {
            // Production FailFast never unwinds this finally; a live callback cannot race handle disposal.
            if (root is not null && execution.OwnWorkStopped) await root.DisposeAsync().ConfigureAwait(false);
            if (execution.OwnWorkStopped) privateError?.Dispose(); // Never close a writer while its original callback remains live.
        }
    }

    /// <summary>Reports only a failed allocation stage after owned exit; any optional sink failure is ignored.</summary>
    internal static void ReportAllocationFailure(EvidenceWorkerExecution execution, EvidenceWorkerStageOutcome outcome,
        EvidenceAllocationPhase phase, EvidenceLinuxArtifactAllocationOperation operation,
        Action<EvidenceAllocationFailureDiagnostic>? diagnosticSink)
    {
        if (diagnosticSink is null || outcome == EvidenceWorkerStageOutcome.Passed || !execution.OwnWorkStopped) return;
        try
        {
            diagnosticSink(CreateAllocationFailureDiagnostic(phase, operation, outcome, execution.TerminalCode, execution.TerminalException));
        }
        catch (Exception) { } // A diagnostic channel cannot replace the original ASEVD409 failure.
    }

    /// <summary>Maps internal failure facts to closed values, discarding all arbitrary exception content.</summary>
    internal static EvidenceAllocationFailureDiagnostic CreateAllocationFailureDiagnostic(EvidenceAllocationPhase phase,
        EvidenceLinuxArtifactAllocationOperation operation, EvidenceWorkerStageOutcome outcome,
        EvidenceWorkerTerminalCode terminalCode, Exception? error)
    {
        phase = Enum.IsDefined(phase) ? phase : EvidenceAllocationPhase.None;
        operation = Enum.IsDefined(operation) ? operation : EvidenceLinuxArtifactAllocationOperation.None;
        outcome = Enum.IsDefined(outcome) ? outcome : EvidenceWorkerStageOutcome.Failed;
        terminalCode = Enum.IsDefined(terminalCode) ? terminalCode : EvidenceWorkerTerminalCode.StageFailed;
        var errorClass = error switch
        {
            null => EvidenceAllocationErrorClass.None,
            OutOfMemoryException => EvidenceAllocationErrorClass.OutOfMemory,
            EvidenceAdmissionException => EvidenceAllocationErrorClass.Admission,
            IOException => EvidenceAllocationErrorClass.Io,
            UnauthorizedAccessException => EvidenceAllocationErrorClass.AccessDenied,
            PlatformNotSupportedException or NotSupportedException => EvidenceAllocationErrorClass.Unsupported,
            ArgumentException => EvidenceAllocationErrorClass.Argument,
            OperationCanceledException => EvidenceAllocationErrorClass.Cancelled,
            TimeoutException => EvidenceAllocationErrorClass.Timeout,
            InvalidOperationException => EvidenceAllocationErrorClass.InvalidOperation,
            _ => EvidenceAllocationErrorClass.Unknown,
        };
        var allocationOperation = phase == EvidenceAllocationPhase.Allocation
            && operation is not (EvidenceLinuxArtifactAllocationOperation.None or EvidenceLinuxArtifactAllocationOperation.ValidateArguments
                or EvidenceLinuxArtifactAllocationOperation.CheckPlatform or EvidenceLinuxArtifactAllocationOperation.Completed);
        int? errno = allocationOperation && error is IOException { InnerException: Win32Exception native }
            && native.NativeErrorCode is >= 1 and <= 4095 ? native.NativeErrorCode : null;
        if (allocationOperation && operation is (EvidenceLinuxArtifactAllocationOperation.OpenFilesystemRoot
            or EvidenceLinuxArtifactAllocationOperation.OpenParent or EvidenceLinuxArtifactAllocationOperation.CheckParentName
            or EvidenceLinuxArtifactAllocationOperation.OpenSlot or EvidenceLinuxArtifactAllocationOperation.CheckSlotName
            or EvidenceLinuxArtifactAllocationOperation.RecheckParentName)
            && error is PlatformNotSupportedException { InnerException: Win32Exception unsupported }
            && unsupported.NativeErrorCode is 1 or 22 or 38 or 95)
            errno = unsupported.NativeErrorCode;
        return new(phase, operation, outcome, terminalCode, errorClass, errno);
    }

    private static async ValueTask WriteAndVerifyAsync(EvidenceLinuxArtifactRoot root, string path, byte[] bytes,
        CancellationToken cancellationToken)
    {
        await root.WriteAsync(path, bytes, cancellationToken).ConfigureAwait(false);
        await root.VerifyAsync(path, bytes.Length, EvidenceDigest.Sha256(bytes), cancellationToken).ConfigureAwait(false);
    }
}
