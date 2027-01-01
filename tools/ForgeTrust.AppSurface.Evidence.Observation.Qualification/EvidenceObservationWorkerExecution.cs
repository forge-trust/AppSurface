using System.ComponentModel;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Supervision;

namespace ForgeTrust.AppSurface.Evidence.Observation.Qualification;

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
#if EVIDENCE_PRIVATE_N13 || EVIDENCE_PRIVATE_N14
    private static async Task HoldActivatedWorkerAsync(EvidenceLinuxWorkerSupervisor worker, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Console.Error.Write(LinuxWorkerProcess.ActivatedFrame);
        await Task.Delay(worker.JobRemaining, token).ConfigureAwait(false);
        throw new InvalidOperationException("The private owner fixture outlived its job allowance.");
    }
#endif

    private static async Task<EvidenceManifest> RunAuthenticatedAsync(EvidenceLinuxWorkerSupervisor worker,
        CancellationToken callerCancellation, Action<EvidenceAllocationFailureDiagnostic>? diagnosticSink)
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
        EvidenceAdmissionResult? admission = null;
        try
        {
            workerPhase = LinuxObservationWorkerPhase.Resolve;
            var plan = await ResolveProtectedInputsAsync(execution, descriptor, callerCancellation)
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
            var allocated = await execution.ExecuteAsync(EvidenceRunStage.Admission, budget.CurrentStageRemaining,
#if EVIDENCE_PRIVATE_N08 || EVIDENCE_PRIVATE_N09
                async token =>
#else
                token =>
#endif
                {
                    phase = EvidenceAllocationPhase.BeforeAllocation;
#if EVIDENCE_PRIVATE_N08
                    await WaitForPrivateCancellationAsync(LinuxRunWorkspace.SlotCase, phase, token)
                        .ConfigureAwait(false);
#endif
                    token.ThrowIfCancellationRequested();
                    phase = EvidenceAllocationPhase.Allocation;
                    var allocatedRoot = EvidenceLinuxArtifactRoot.Allocate(descriptor.OutputParent, descriptor.OutputParentIdentity,
                        descriptor.OutputSlot, descriptor.WorkerUid, descriptor.WorkerGid, out operation);
                    root = allocatedRoot; // Retain ownership even if cancellation wins before the callback returns.
                    phase = EvidenceAllocationPhase.BeforeActivation;
#if EVIDENCE_PRIVATE_N09
                    await WaitForPrivateCancellationAsync(LinuxRunWorkspace.SlotCase, phase, token)
                        .ConfigureAwait(false);
#endif
                    token.ThrowIfCancellationRequested();
                    phase = EvidenceAllocationPhase.Activation;
                    admission.Activate(allocatedRoot.Identity.ToString());
                    phase = EvidenceAllocationPhase.Completed;
#if EVIDENCE_PRIVATE_N08 || EVIDENCE_PRIVATE_N09
                    return allocatedRoot;
#else
                    return ValueTask.FromResult(allocatedRoot);
#endif
                }, callerCancellation).ConfigureAwait(false);
            if (!budget.CompleteCurrentStage(stage) || allocated.Outcome != EvidenceWorkerStageOutcome.Passed)
            {
                admission.LatchFailure();
                ReportAllocationFailure(execution, allocated.Outcome, phase, operation, diagnosticSink);
                throw new EvidenceAdmissionException("ASEVD409", "Fresh output allocation or activation failed.");
            }

#if EVIDENCE_PRIVATE_N13 || EVIDENCE_PRIVATE_N14
            // Only an authenticated worker with a real activated slot can reach this point.
            // Keep the original job bound. Returning from the hold cannot authorize collection.
            await HoldActivatedWorkerAsync(worker, callerCancellation).ConfigureAwait(false);
#endif
#if EVIDENCE_PRIVATE_N16
            using var accepted = await worker.OpenAcceptedWorkAsync(callerCancellation).ConfigureAwait(false);
#endif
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
                await WriteAndVerifyAsync(root!, EvidenceEmptyObservationFiles.PlanFileName,
                    EvidenceCanonicalJson.Serialize(plan), token).ConfigureAwait(false);
                await WriteAndVerifyAsync(root!, EvidenceEmptyObservationFiles.ManifestFileName,
                    EvidenceObservationManifest.Serialize(manifest), token).ConfigureAwait(false);
                await WriteAndVerifyAsync(root!, EvidenceEmptyObservationFiles.SummaryFileName, EvidenceCanonicalJson.Serialize(new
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
#if EVIDENCE_PRIVATE_N12
            EvidenceN12.StartDescendant();
#endif
            workerPhase = LinuxObservationWorkerPhase.Exit;
            var finalAllowance = worker.JobRemaining;
            var stoppingLimit = TimeSpan.FromSeconds(descriptor.StoppingSeconds);
            using var finalDeadline = new CancellationTokenSource(GetFinalStoppingAllowance(finalAllowance, stoppingLimit));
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
            await DisposeSettledWorkerOutputAsync(execution, root).ConfigureAwait(false);
#if EVIDENCE_PRIVATE_N08 || EVIDENCE_PRIVATE_N09
            await ReportPrivateCancellationClosedAsync(execution, root, callerCancellation).ConfigureAwait(false);
#endif
        }
    }

    /// <summary>Writes the private N08/N09 phase frame and waits on the original callback token.</summary>
    /// <param name="caseName">The single compile-time cancellation case.</param>
    /// <param name="phase">The exact phase where the caller must cancel.</param>
    /// <param name="callbackCancellation">The callback token linked to the original caller cancellation.</param>
    /// <param name="output">Optional test output; production uses the worker's original stderr stream.</param>
    /// <remarks>The frame is emitted before waiting, and cancellation is never synthesized by the worker.</remarks>
    /// <exception cref="ArgumentException">The case and phase do not identify one supported cancellation checkpoint.</exception>
    internal static async ValueTask WaitForPrivateCancellationAsync(string caseName, EvidenceAllocationPhase phase,
        CancellationToken callbackCancellation, TextWriter? output = null)
    {
        if (LinuxAllocationCancellation.Checkpoint(caseName)?.Phase != phase)
            throw new ArgumentException("The cancellation case and phase are not supported.", nameof(phase));
        var writer = output ?? Console.Error;
        await writer.WriteAsync(LinuxAllocationCancellation.PhaseFrameText(caseName)).ConfigureAwait(false);
        await writer.FlushAsync().ConfigureAwait(false);
        await Task.Delay(Timeout.InfiniteTimeSpan, callbackCancellation).ConfigureAwait(false);
    }

#if EVIDENCE_PRIVATE_N08 || EVIDENCE_PRIVATE_N09
    /// <summary>Confirms joined cancellation only after the original allocation state has settled.</summary>
    /// <param name="execution">The worker execution that owns the original cancellation and join.</param>
    /// <param name="root">The root retained by the original callback, if allocation completed.</param>
    /// <param name="callerCancellation">The original process cancellation passed into worker execution.</param>
    /// <remarks>For N09 the preceding disposal must succeed before the closed marker is written.</remarks>
    private static async ValueTask ReportPrivateCancellationClosedAsync(EvidenceWorkerExecution execution,
        EvidenceLinuxArtifactRoot? root, CancellationToken callerCancellation)
    {
        if (!callerCancellation.IsCancellationRequested
            || execution.TerminalCode != EvidenceWorkerTerminalCode.CallerCancelled || !execution.OwnWorkStopped) return;
#if EVIDENCE_PRIVATE_N08
        if (root is not null) return;
#else
        if (root is null) return;
#endif
        try
        {
            await Console.Error.WriteLineAsync(LinuxAllocationCancellation.ClosedMarker(LinuxRunWorkspace.SlotCase))
                .ConfigureAwait(false);
            await Console.Error.FlushAsync().ConfigureAwait(false);
        }
        catch (Exception) { } // A private confirmation cannot replace the joined worker failure.
    }
#endif

    /// <summary>Caps final worker completion to the remaining job and declared stopping allowances.</summary>
    /// <param name="jobRemaining">The time remaining in the original worker job.</param>
    /// <param name="stoppingLimit">The maximum time reserved for worker completion.</param>
    /// <returns>The smaller allowance that bounds the final completion wait.</returns>
    internal static TimeSpan GetFinalStoppingAllowance(TimeSpan jobRemaining, TimeSpan stoppingLimit) =>
        jobRemaining < stoppingLimit ? jobRemaining : stoppingLimit;

    /// <summary>Re-resolves the launcher's bound inputs in the worker's original owned stage.</summary>
    /// <param name="execution">The original worker lifecycle that owns the input-resolution callback.</param>
    /// <param name="descriptor">The launcher's previously authenticated input description.</param>
    /// <param name="callerCancellation">The original caller cancellation signal.</param>
    /// <returns>The resolved plan following completion of its original stage.</returns>
    /// <remarks>The returned plan still requires a separate admission check before allocation.</remarks>
    /// <exception cref="EvidenceAdmissionException">The owned stage rejected, failed or did not finish.</exception>
    internal static async Task<EvidencePlan> ResolveProtectedInputsAsync(EvidenceWorkerExecution execution,
        EvidenceLinuxWorkerDescriptor descriptor, CancellationToken callerCancellation)
    {
#if EVIDENCE_PRIVATE_N11
        // If a live callback is ever disposed, the extra marker invalidates the observation.
        if (!execution.RegisterDisposer(_ =>
        {
            Console.Error.WriteLine(LinuxObservationWorkerFailure.DisposerInvoked);
            return ValueTask.CompletedTask;
        })) throw new InvalidOperationException("N11 requires a registered disposer.");
#endif
        var resolved = await execution.ExecuteAsync(EvidenceRunStage.Admission,
            TimeSpan.FromSeconds(descriptor.AdmissionSeconds),
#if EVIDENCE_PRIVATE_N11
            StallInputFactory,
#else
            token => new ValueTask<EvidencePlan>(EvidenceObservationWorkerInputs.ResolveAsync(descriptor, token)),
#endif
            callerCancellation).ConfigureAwait(false);
        if (resolved.Outcome != EvidenceWorkerStageOutcome.Passed)
            throw execution.TerminalException as EvidenceAdmissionException
                ?? new EvidenceAdmissionException("ASEVD403", "Protected input resolution failed.");
        return resolved.Value!;
#if EVIDENCE_PRIVATE_N11

        static ValueTask<EvidencePlan> StallInputFactory(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Console.Error.WriteLine(LinuxObservationWorkerFailure.CallbackEntered);
            // Intentionally synchronous. Only the ordinary stopping grace may terminate this callback.
            Thread.Sleep(Timeout.Infinite);
            throw new InvalidOperationException("N11 callback returned.");
        }
#endif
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

    /// <summary>Disposes the retained allocation after its original users have stopped.</summary>
    /// <param name="execution">The lifecycle retaining the original work and any disposers.</param>
    /// <param name="root">The retained allocation, when collection has yet to dispose it.</param>
    /// <remarks>Production FailFast never unwinds into this cleanup. A live callback retains its original resources.</remarks>
    internal static async ValueTask DisposeSettledWorkerOutputAsync(EvidenceWorkerExecution execution,
        IAsyncDisposable? root)
    {
        if (root is not null && execution.OwnWorkStopped) await root.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>Reports the first closed worker failure marker only after the original work has joined.</summary>
    /// <remarks>A sink failure cannot replace the original worker failure.</remarks>
    internal static async ValueTask ReportJoinedWorkerFailureAsync(EvidenceWorkerExecution execution,
        LinuxObservationWorkerPhase phase, Exception error, TextWriter? output = null)
    {
        if (!execution.OwnWorkStopped) return;
        try
        {
            var classification = EvidenceNativeObservationFailure.ClassifyError(execution.TerminalException ?? error);
            await (output ?? Console.Error).WriteLineAsync(LinuxObservationWorkerFailure.Mark(phase, classification.ErrorKind))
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
