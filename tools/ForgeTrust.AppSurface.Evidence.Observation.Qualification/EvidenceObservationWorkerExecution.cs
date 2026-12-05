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
internal static partial class EvidenceObservationWorkerExecution
{
    private static async Task<EvidenceManifest> RunAuthenticatedAsync(EvidenceLinuxWorkerSupervisor worker,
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
            var plan = await ResolveProtectedInputsAsync(execution, descriptor, callerCancellation, fixedInputFactory)
                .ConfigureAwait(false);
            workerPhase = LinuxObservationWorkerPhase.Budget;
            var budget = CreateProtectedWorkBudget(descriptor, clock, jobStartedAt, originalAllowance);

            workerPhase = LinuxObservationWorkerPhase.Admit;
            if (!budget.TryBeginNextStage(callerCancellation, out var stage))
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
                        await ReportPrecleanupAllocationFaultAsync(precleanupFault, operation, error, token).ConfigureAwait(false);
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
            var (ownedWorkStopped, cleanupCompleted) = await StopAndOpenCollectionAsync(
                execution, budget, admission.LatchFailure).ConfigureAwait(false);

            workerPhase = LinuxObservationWorkerPhase.Collect;
            var collected = await CollectProtectedResultAsync(execution, budget, async token =>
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
            }).ConfigureAwait(false);
            workerPhase = LinuxObservationWorkerPhase.Exit;
            var finalAllowance = worker.JobRemaining;
            var stoppingLimit = TimeSpan.FromSeconds(descriptor.StoppingSeconds);
            using var finalDeadline = new CancellationTokenSource(finalAllowance < stoppingLimit ? finalAllowance : stoppingLimit);
            await worker.CompleteWorkerAsync(finalDeadline.Token).ConfigureAwait(false);
            return collected;
        }
        catch (Exception error)
        {
            admission?.LatchFailure();
            await StopAndReportWorkerFailureAsync(execution, workerPhase, error).ConfigureAwait(false);
            throw;
        }
        finally
        {
            await DisposeSettledWorkerOutputAsync(execution, root, privateError).ConfigureAwait(false);
        }
    }

    /// <summary>Re-resolves the launcher's bound inputs in the worker's original owned stage.</summary>
    /// <param name="execution">The original worker lifecycle that owns the input-resolution callback.</param>
    /// <param name="descriptor">The launcher's previously authenticated input description.</param>
    /// <param name="callerCancellation">The original caller cancellation signal.</param>
    /// <param name="fixedInputFactory">The private N11 input factory when selected by the compiled image.</param>
    /// <returns>The resolved plan following completion of its original stage.</returns>
    /// <remarks>The returned plan still requires a separate admission check before allocation.</remarks>
    /// <exception cref="EvidenceAdmissionException">The owned stage rejected, failed or did not finish.</exception>
    internal static async Task<EvidencePlan> ResolveProtectedInputsAsync(EvidenceWorkerExecution execution,
        EvidenceLinuxWorkerDescriptor descriptor, CancellationToken callerCancellation,
        EvidenceFixedSynchronousInputFactory? fixedInputFactory = null)
    {
        var resolved = await execution.ExecuteAsync(EvidenceRunStage.Admission,
            TimeSpan.FromSeconds(descriptor.AdmissionSeconds),
            async token => fixedInputFactory is null
                ? await EvidenceObservationWorkerInputs.ResolveAsync(descriptor, token).ConfigureAwait(false)
                : await fixedInputFactory.StallBeforeReturningTask().ConfigureAwait(false),
            callerCancellation).ConfigureAwait(false);
        if (resolved.Outcome != EvidenceWorkerStageOutcome.Passed)
            throw execution.TerminalException as EvidenceAdmissionException
                ?? new EvidenceAdmissionException("ASEVD403", "Protected input resolution failed.");
        return resolved.Value!;
    }

    /// <summary>Fits the two remaining worker stages and cleanup and collection reserves into the original job.</summary>
    /// <param name="descriptor">The already parsed worker descriptor with the declared stage limits.</param>
    /// <param name="clock">The monotonic clock that sampled the launcher allowance.</param>
    /// <param name="jobStartedAt">The launcher allowance's original timestamp, before protected input resolution.</param>
    /// <param name="originalAllowance">The job allowance at that original timestamp.</param>
    /// <returns>The serial budget for admission, allocation, cleanup and collection.</returns>
    /// <remarks>This is clock and deadline accounting. Authentication and admission are checked by the caller.</remarks>
    /// <exception cref="EvidenceAdmissionException">The original job allowance cannot fit the remaining stages and reserves.</exception>
    internal static EvidenceRunTimeBudget CreateProtectedWorkBudget(EvidenceLinuxWorkerDescriptor descriptor,
        TimeProvider clock, long jobStartedAt, TimeSpan originalAllowance)
    {
        var stageDeadline = new EvidenceRunStageDeadline(EvidenceRunStage.Admission,
            TimeSpan.FromSeconds(descriptor.AdmissionSeconds));
        if (!EvidenceRunTimeBudget.TryCreateFromAllowance(clock, originalAllowance, jobStartedAt,
            [stageDeadline, stageDeadline], collection: TimeSpan.FromSeconds(descriptor.CollectionSeconds),
            cleanup: TimeSpan.FromSeconds(descriptor.CleanupSeconds),
            stopping: TimeSpan.FromSeconds(descriptor.StoppingSeconds), out var budget))
            throw new EvidenceAdmissionException("ASEVD421", "Declared work and collection/cleanup reserves exceed the protected job budget.");
        return budget!;
    }

    /// <summary>Joins cleanup and opens the original collection window.</summary>
    /// <param name="execution">The worker lifecycle that owns the original callbacks and disposers.</param>
    /// <param name="budget">The serial budget anchored to the original job allowance.</param>
    /// <param name="latchAdmissionFailure">Revokes eligibility on the caller's already-held admission when the lifecycle failed.</param>
    /// <returns>The original work and cleanup state sampled before collection adds its own callback.</returns>
    /// <exception cref="EvidenceAdmissionException">The cleanup or final collection window cannot be opened.</exception>
    internal static async ValueTask<(bool OwnedWorkStopped, bool CleanupCompleted)> StopAndOpenCollectionAsync(
        EvidenceWorkerExecution execution, EvidenceRunTimeBudget budget, Action latchAdmissionFailure)
    {
        if (!budget.TryAbandonStagesAndBeginCleanup(stageClosed: true))
            throw new EvidenceAdmissionException("ASEVD421", "The protected cleanup reserve is exhausted.");
        await execution.StopAndDisposeAsync().ConfigureAwait(false);
        var settlement = (execution.OwnWorkStopped, execution.CleanupCompleted);
        if (execution.TerminalCode != EvidenceWorkerTerminalCode.None) latchAdmissionFailure();
        if (!budget.CompleteCleanup() || !budget.TryBeginCollection())
            throw new EvidenceAdmissionException("ASEVD421", "The protected final collection reserve is exhausted.");
        return settlement;
    }

    /// <summary>Collects and closes one result under the original reserved collection window.</summary>
    /// <typeparam name="T">The reference type written by the caller's collection callback.</typeparam>
    /// <param name="execution">The worker lifecycle that already joined cleanup.</param>
    /// <param name="budget">The original budget with collection open.</param>
    /// <param name="collect">The caller's original collection operation, including its admission and output checks.</param>
    /// <returns>The completed, non-null result.</returns>
    /// <remarks>Collection uses the reserved deadline after cleanup.</remarks>
    /// <exception cref="EvidenceAdmissionException">Collection did not produce a completed result.</exception>
    internal static async ValueTask<T> CollectProtectedResultAsync<T>(EvidenceWorkerExecution execution,
        EvidenceRunTimeBudget budget, Func<CancellationToken, ValueTask<T>> collect) where T : class
    {
        var result = await execution.CollectAsync(budget.CollectionRemaining, collect, CancellationToken.None).ConfigureAwait(false);
        if (!budget.CompleteCollection() || result.Outcome != EvidenceWorkerStageOutcome.Passed || result.Value is null)
            throw new EvidenceAdmissionException("ASEVD410", "Final collection failed; output remains ineligible for publication.");
        return result.Value;
    }

    /// <summary>Copies the actual allocation fault to the selected precleanup diagnostic, before the callback unwinds.</summary>
    /// <param name="fault">The original N07 reporter when that private image selected it.</param>
    /// <param name="operation">The last observed actual allocation operation.</param>
    /// <param name="error">The original allocation failure that the caller rethrows.</param>
    /// <param name="token">The original worker stage token.</param>
    /// <remarks>Diagnostic I/O cannot replace the original fault or renew the stage deadline.</remarks>
    internal static async ValueTask ReportPrecleanupAllocationFaultAsync(EvidenceN07PrecleanupFault? fault,
        EvidenceLinuxArtifactAllocationOperation operation, Exception error, CancellationToken token)
    {
        if (fault is null) return;
        fault.Capture(operation, error);
        try { await fault.WriteBeforeRethrowAsync(token).ConfigureAwait(false); }
        catch (Exception) { }
    }

    /// <summary>Joins the failed worker's original work and disposers before publishing a closed diagnostic.</summary>
    /// <param name="execution">The original failed worker lifecycle.</param>
    /// <param name="phase">The stage reached by the caller.</param>
    /// <param name="error">The outer failure to use when the lifecycle has no earlier terminal cause.</param>
    /// <param name="output">Optional diagnostic writer. The default is the original process error output.</param>
    internal static async ValueTask StopAndReportWorkerFailureAsync(EvidenceWorkerExecution execution,
        LinuxObservationWorkerPhase phase, Exception error, TextWriter? output = null)
    {
        await execution.StopAndDisposeAsync().ConfigureAwait(false);
        await ReportJoinedWorkerFailureAsync(execution, phase, error, output).ConfigureAwait(false);
    }

    /// <summary>Disposes the retained allocation and checkpoint writer after their original users have stopped.</summary>
    /// <param name="execution">The lifecycle retaining the original work and any disposers.</param>
    /// <param name="root">The retained allocation, when collection has yet to dispose it.</param>
    /// <param name="privateError">The original checkpoint writer, if opened.</param>
    /// <remarks>Production FailFast never unwinds into this cleanup. A live callback retains its original resources.</remarks>
    internal static async ValueTask DisposeSettledWorkerOutputAsync(EvidenceWorkerExecution execution,
        IAsyncDisposable? root, Stream? privateError)
    {
        if (root is not null && execution.OwnWorkStopped) await root.DisposeAsync().ConfigureAwait(false);
        if (execution.OwnWorkStopped) privateError?.Dispose();
    }

    /// <summary>Reports the first closed worker failure marker only after the original work has joined.</summary>
    /// <remarks>Only the ordinary and descendant qualification paths write this marker. A sink failure cannot replace the original worker failure.</remarks>
    internal static async ValueTask ReportJoinedWorkerFailureAsync(EvidenceWorkerExecution execution,
        LinuxObservationWorkerPhase phase, Exception error, TextWriter? output = null)
    {
        if (!execution.OwnWorkStopped || (EvidenceNativeQualification.Current != EvidenceNativeQualificationKind.None
            && !EvidenceNativeQualification.DescendantEnabled)) return;
        try
        {
            var failure = EvidenceNativeObservationFailure.Capture(EvidenceNativeObservationPhase.Unknown,
                execution.TerminalException ?? error);
            await (output ?? Console.Error).WriteLineAsync(LinuxObservationWorkerFailure.Mark(phase, failure.ErrorKind))
                .ConfigureAwait(false);
        }
        catch (Exception) { } // Preserve the original worker failure.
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
