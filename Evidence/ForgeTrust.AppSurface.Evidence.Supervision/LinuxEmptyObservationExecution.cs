using System.Runtime.ExceptionServices;
using ForgeTrust.AppSurface.Evidence.Contracts;
using static ForgeTrust.AppSurface.Evidence.Supervision.SupervisionCleanup;

namespace ForgeTrust.AppSurface.Evidence.Supervision;

/// <summary>Composes the actual same-image root/worker checkpoint without a transport or owner injection seam.</summary>
/// <remarks>
/// The reserved supervisor role dispatches this internal native checkpoint candidate. It requires a
/// pre-CLR sanitized, independently terminating OS owner, retained protected inputs and atomic activation.
/// It enrolls no producers or applications and grants no Trusted claim or accepted consumer proof.
/// Every original server, worker and account operation is joined; failed preparation preserves paths and
/// reusable identities for quarantine when complete native root custody cannot be established.
/// </remarks>
internal static partial class LinuxEmptyObservationExecution
{
    private static async Task<EvidenceManifest> RunCoreAsync(string requestPath, CancellationToken token)
    {
        EvidenceProtectedLaunchInput? input = null;
        LinuxSystemdBackend? backend = null;
        LinuxOwnerActivation? owner = null;
        LinuxRunAccounts? accounts = null;
        LinuxRunWorkspace? workspace = null;
        LinuxControlListener? listener = null;
        LinuxWorkerProcess? worker = null;
        LinuxEmptyObservationControlServer? server = null;
        Func<CancellationToken, Task<LinuxRunWorkspace.RootCustody>>? takeCustody = null;
        LinuxRunWorkspace.RootCustody? custody = null;
        CancellationTokenSource? job = null;
        CancellationTokenSource? serverLifetime = null;
        Task? serverTask = null;
        EvidenceManifest? manifest = null;
        var failures = new EvidenceNativeObservationFailureLatch();
        var phase = EvidenceNativeObservationPhase.Unknown;
        void Record(Exception error) => failures.CaptureFromOwners(phase, error,
            () => server?.FirstFailure, () => workspace?.FirstCustodyFailure);
        var failed = false;
        var resourceCloser = new ResourceCloser(currentPhase => phase = currentPhase, Record);
        string? workerDiagnostic = null;
#if EVIDENCE_PRIVATE_N05 || EVIDENCE_PRIVATE_N06
        byte[]? slotSetup = null;
#endif
        try
        {
            phase = EvidenceNativeObservationPhase.CallerCancellation;
            token.ThrowIfCancellationRequested();
            phase = EvidenceNativeObservationPhase.ProtectedInput;
            input = EvidenceProtectedLaunchInput.Open(requestPath, token);
            phase = EvidenceNativeObservationPhase.JobDeadline;
            job = CancellationTokenSource.CreateLinkedTokenSource(token);
            job.CancelAfter(input.Remaining);
            phase = EvidenceNativeObservationPhase.BackendConnect;
            backend = await LinuxSystemdBackend.ConnectAsync(job.Token).ConfigureAwait(false);
            phase = EvidenceNativeObservationPhase.OwnerActivation;
            owner = await LinuxOwnerActivation.OpenAsync(input, backend, job.Token).ConfigureAwait(false);
            phase = EvidenceNativeObservationPhase.Plan;
            _ = EvidenceEmptyObservationPlan.FromInput(input, job.Token);
            phase = EvidenceNativeObservationPhase.AccountCreate;
            accounts = await LinuxRunAccounts.CreateAsync(owner, job.Token).ConfigureAwait(false);
            phase = EvidenceNativeObservationPhase.WorkspaceCreate;
            workspace = LinuxRunWorkspace.Create(owner, accounts, job.Token);
#if EVIDENCE_PRIVATE_N05 || EVIDENCE_PRIVATE_N06
            slotSetup = workspace.PrepareSlotNegativeFixture(owner, accounts, job.Token);
#endif
            phase = EvidenceNativeObservationPhase.ListenerBind;
            listener = LinuxControlListener.Bind(owner, accounts, workspace, job.Token);
            phase = EvidenceNativeObservationPhase.WorkerCreate;
            worker = LinuxWorkerProcess.Create(input, owner, accounts, workspace, listener, job.Token);
            phase = EvidenceNativeObservationPhase.WorkerStart;
#if EVIDENCE_PRIVATE_N10
            await worker.CancelPendingStartAsync(job.Token).ConfigureAwait(false);
#else
            await worker.StartAsync(job.Token).ConfigureAwait(false);
#endif
            phase = EvidenceNativeObservationPhase.ServerCreate;
            server = LinuxEmptyObservationControlServer.Create(input, owner, accounts, workspace, listener, worker, job.Token);
            // Both paths join the same transfer with the original owners. Register before dispatch.
            var run = (input, owner, accounts, workspace, worker, server);
            takeCustody = ct => run.workspace.TakeRootCustodyAsync(
                run.input, run.owner, run.accounts, run.worker, run.server, ct);
            phase = EvidenceNativeObservationPhase.ServerLifetime;
            serverLifetime = CancellationTokenSource.CreateLinkedTokenSource(job.Token);
            phase = EvidenceNativeObservationPhase.ServerRun;
            serverTask = server.RunAsync(serverLifetime.Token);
            await serverTask.ConfigureAwait(false);
            phase = EvidenceNativeObservationPhase.ServerCompletion;
            server.RequireSuccessfulCompletion(job.Token);
            phase = EvidenceNativeObservationPhase.WorkerExit;
            await worker.WaitForExitAsync().ConfigureAwait(false);
#if EVIDENCE_PRIVATE_N12
            await worker.ObserveDescendantAsync(job.Token).ConfigureAwait(false);
#endif
            phase = EvidenceNativeObservationPhase.WorkerStop;
            await worker.StopAndJoinAsync().ConfigureAwait(false);
            phase = EvidenceNativeObservationPhase.WorkerCompletion;
            worker.RequireSuccessfulCompletion();
            phase = EvidenceNativeObservationPhase.BeginTeardown;
            owner.BeginRootTeardown();
            var cleanupToken = owner.RootTeardownToken;
            phase = EvidenceNativeObservationPhase.Custody;
            custody = await takeCustody(cleanupToken).ConfigureAwait(false);
            phase = EvidenceNativeObservationPhase.FileVerification;
            manifest = custody.VerifyObservationFiles(cleanupToken);
        }
        catch (Exception error) when (Recoverable(error)) { Record(error); failed = true; }
        catch (Exception error) when (phase == EvidenceNativeObservationPhase.ServerRun)
        {
            // Preserve the original fault before cancellation and listener disposal can fail.
            resourceCloser.RetainFatalServerFault(error);
        }
        finally
        {
            // Custody and account release require a live deadline from the original owner.
            var cleanupToken = new CancellationToken(canceled: true);
            if (owner is not null)
            {
                resourceCloser.Close(EvidenceNativeObservationPhase.CleanupBegin, () =>
                {
                    owner.BeginRootTeardown();
                    cleanupToken = owner.RootTeardownToken;
                });
            }
            // Interrupt actual I/O before joining original tasks. This code runs outside every handler.
            failed |= !await resourceCloser.DrainServerAndWorkerAsync(() => serverLifetime?.Cancel(), listener,
                serverTask, worker is null ? null : worker.StopAndJoinAsync).ConfigureAwait(false);
            if (failed && !resourceCloser.HasFatalServerFault && worker is not null && owner is not null)
                workerDiagnostic = CaptureWorkerFailureMarker(owner.RequireControlIdentity,
                    () => worker.Output, cleanupToken);
#if EVIDENCE_PRIVATE_SLOT
#if EVIDENCE_PRIVATE_N04 || EVIDENCE_PRIVATE_N07 || EVIDENCE_PRIVATE_N08 || EVIDENCE_PRIVATE_N09
            var slotSetup = server?.AllocationCheckpoint;
#endif
            // Observe the retained objects only after the original joins, before custody can change them.
            // The existing bounded writer publishes the records after cleanup. No proof changes the run failure.
            if (failed && !resourceCloser.HasFatalServerFault && slotSetup is not null && workerDiagnostic is not null
                && input is not null && owner is not null && accounts is not null && workspace is not null
                && worker is not null && server is not null)
            {
                resourceCloser.Close(EvidenceNativeObservationPhase.WorkerJoin, () =>
                {
                    var kernel = worker.CaptureNegativeObservation(input, owner, accounts, workspace, server, cleanupToken);
#if EVIDENCE_PRIVATE_N05 || EVIDENCE_PRIVATE_N06
                    var inspection = workspace.CloseAndCaptureSlotNegativeFixture(cleanupToken);
#else
                    var inspection = workspace.CloseAllocationCheckpoint(server.AllocationSignal, cleanupToken);
#endif
                    var streams = LinuxSlotNegativeObservation.EncodeJoinedOutput(
                        LinuxRunWorkspace.SlotCase, worker.Output ?? throw Rejected());
                    owner.RequireControlIdentity(cleanupToken);
                    workerDiagnostic = string.Join('\n', System.Text.Encoding.UTF8.GetString(slotSetup),
                        System.Text.Encoding.UTF8.GetString(inspection), System.Text.Encoding.UTF8.GetString(kernel.Bytes),
                        System.Text.Encoding.UTF8.GetString(streams), workerDiagnostic);
                });
            }
#endif
#if EVIDENCE_PRIVATE_SHUTDOWN
            // Join before sampling. Only a clean, verified Observation may carry the N12 record.
            if (!resourceCloser.HasFatalServerFault && worker is not null && owner is not null
                && input is not null && workspace is not null && accounts is not null)
            {
                resourceCloser.Close(EvidenceNativeObservationPhase.WorkerJoin, () =>
                    workerDiagnostic = worker.CaptureShutdown(input, owner, accounts, workspace,
                        server, failed, cleanupToken));
            }
#endif
            var clock = TimeProvider.System;
            async Task<(long StartedAt, TimeSpan Remaining)> CloseResourcesAsync()
            {
                custody = await resourceCloser.JoinCleanupCustodyAsync(custody, takeCustody, cleanupToken)
                    .ConfigureAwait(false);
                await resourceCloser.CloseWorkspaceResourcesAsync(
                    custody is { } ownedCustody ? () => ownedCustody.CloseAccountsAsync(cleanupToken) : null,
                    accounts is { } ownedAccounts ? () => ownedAccounts.CloseAsync(cleanupToken) : null,
                    worker, custody, workspace).ConfigureAwait(false);
                return resourceCloser.CloseExecutionResources(clock, owner is null ? null : () =>
                {
                    cleanupToken.ThrowIfCancellationRequested();
                    owner.RequireControlIdentity(cleanupToken);
                    return owner.SampleCleanupBudget();
                }, serverLifetime, job, owner, input, backend);
            }
#if EVIDENCE_PRIVATE_N08 || EVIDENCE_PRIVATE_N09 || EVIDENCE_PRIVATE_N12
            // A cancellation or descendant receipt additionally requires ordinary root custody, account
            // deletion and actual owner closes. The original verdict is unchanged.
            var budget = await CloseResourcesAsync().ConfigureAwait(false);
            if (custody is not null && !resourceCloser.Failed)
                await ReportWorkerDiagnosticAsync(workerDiagnostic,
                    static (text, ct) => Console.Error.WriteLineAsync(text, ct), clock, budget).ConfigureAwait(false);
#else
            await ReportAfterCleanupAsync(CloseResourcesAsync(), workerDiagnostic,
                static (text, ct) => Console.Error.WriteLineAsync(text, ct), clock).ConfigureAwait(false);
#endif
        }
        return RequireResult(manifest, failed, resourceCloser.Failed, failures, token);
    }

    /// <summary>Joins the original resource closes before attempting optional worker diagnostics.</summary>
    internal static async ValueTask ReportAfterCleanupAsync(Task<(long StartedAt, TimeSpan Remaining)> cleanup,
        string? marker, Func<ReadOnlyMemory<char>, CancellationToken, Task> writeLine, TimeProvider clock)
    {
        var budget = await cleanup.ConfigureAwait(false);
        await ReportWorkerDiagnosticAsync(marker, writeLine, clock, budget).ConfigureAwait(false);
    }

    /// <summary>Returns the original detached data only after cleanup, caller cancellation and run failure checks.</summary>
    /// <remarks>All native joins and verification stay in the caller. This check cannot manufacture a manifest.</remarks>
    internal static EvidenceManifest RequireResult(EvidenceManifest? manifest, bool failed, bool cleanupFailed,
        EvidenceNativeObservationFailureLatch failures, CancellationToken token)
    {
        if (cleanupFailed) throw failures.Rejected();
        token.ThrowIfCancellationRequested();
        if (failed || manifest is null) throw failures.Rejected();
        return manifest;
    }

    /// <summary>Reads a closed worker-failure marker after checking the original identity and joined output.</summary>
    /// <remarks>Call before cleanup closes the identity owner; diagnostic faults return no marker and preserve the operation failure.</remarks>
    internal static string? CaptureWorkerFailureMarker(Action<CancellationToken> requireIdentity,
        Func<SupervisionOutputReceipt?> joinedOutput, CancellationToken token)
    {
        try
        {
            requireIdentity(token);
            return LinuxObservationWorkerFailure.Read(joinedOutput());
        }
        catch (Exception error) when (Recoverable(error)) { return null; }
    }

    /// <summary>Writes the captured worker diagnostic after custody transfer and resource cleanup.</summary>
    /// <remarks>Owner disposal cancels its borrowed token. Give the write only the unused part of the original
    /// monotonic budget. Writers may block, so cleanup must finish first. Diagnostic faults preserve the worker verdict.</remarks>
    internal static async ValueTask ReportWorkerDiagnosticAsync(string? marker,
        Func<ReadOnlyMemory<char>, CancellationToken, Task> writeLine, TimeProvider clock,
        (long StartedAt, TimeSpan Remaining) budget)
    {
        if (marker is null) return;
        try
        {
            var remaining = RequireFinalClose(clock, budget.StartedAt, budget.Remaining);
            using var diagnostic = new CancellationTokenSource(remaining, clock);
            var token = diagnostic.Token;
            // A TextWriter can block before returning a task. Keep that synchronous work off the
            // execution path and bound the wait by the original diagnostic budget.
            var write = Task.Run(async () =>
            {
                try
                {
                    token.ThrowIfCancellationRequested();
                    await writeLine(marker.AsMemory(), token).ConfigureAwait(false);
                }
                catch (Exception error) when (Recoverable(error)) { }
            });
            await write.WaitAsync(token).ConfigureAwait(false);
        }
        catch (Exception error) when (Recoverable(error)) { }
    }

    /// <summary>Checks captured timing data after native owners close; it neither renews a deadline nor issues authority.</summary>
    /// <remarks>
    /// Native composition supplies the original monotonic clock and remaining interval immediately before
    /// closing its owner. Deliberate owner disposal cancellation is not an expiry signal. Portable clock
    /// controls cannot establish native completion, account release, admission or a successful run.
    /// </remarks>
    /// <returns>The time still available after the original owner's final closes.</returns>
    internal static TimeSpan RequireFinalClose(TimeProvider clock, long startedAt, TimeSpan remaining,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (clock is null || remaining <= TimeSpan.Zero || remaining > TimeSpan.FromSeconds(660)) throw Rejected();
        var elapsed = clock.GetElapsedTime(startedAt);
        if (elapsed < TimeSpan.Zero || elapsed >= remaining) throw Rejected();
        token.ThrowIfCancellationRequested();
        return remaining - elapsed;
    }

    /// <summary>Shares phase recording and the failure latch across the original cleanup closes.</summary>
    internal sealed class ResourceCloser
    {
        private readonly Action<EvidenceNativeObservationPhase> _setPhase;
        private readonly Action<Exception> _record;
        private Exception? _fatalServerFault;

        /// <summary>Creates a closer using the execution's phase setter and first-fault recorder.</summary>
        /// <param name="setPhase">The phase setter used immediately before each close attempt.</param>
        /// <param name="record">The existing cleanup failure recorder.</param>
        internal ResourceCloser(Action<EvidenceNativeObservationPhase> setPhase, Action<Exception> record)
        {
            _setPhase = setPhase;
            _record = record;
        }

        /// <summary>Whether any recoverable resource close failed.</summary>
        internal bool Failed { get; private set; }

        /// <summary>Whether the server join retained a process-level fault for rethrow after owner cleanup.</summary>
        internal bool HasFatalServerFault => _fatalServerFault is not null;

        /// <summary>Retains the first process-level server fault until all original owner closes have been attempted.</summary>
        internal void RetainFatalServerFault(Exception error) => _fatalServerFault ??= error;

        /// <summary>Interrupts control I/O and joins its original operations before stopping the worker.</summary>
        /// <param name="cancelServer">Interrupts the original control server lifetime.</param>
        /// <param name="listener">The original listener, when acquired.</param>
        /// <param name="server">The original server task, when dispatched.</param>
        /// <param name="stopWorker">The original worker's retained stop and join operation, when acquired.</param>
        /// <returns>False on server join failure. Recoverable resource close failures are recorded through <see cref="Failed"/>.</returns>
        /// <remarks>The original server task can also be the reason execution entered cleanup. Its process-level fault
        /// must survive this second await without skipping worker or owner release. Finish with <see cref="CloseExecutionResources"/>.</remarks>
        internal async ValueTask<bool> DrainServerAndWorkerAsync(Action cancelServer, IAsyncDisposable? listener,
            Task? server, Func<Task>? stopWorker)
        {
            Close(EvidenceNativeObservationPhase.ServerCancel, cancelServer);
            if (listener is not null)
                await CloseAsync(EvidenceNativeObservationPhase.ListenerClose, listener.DisposeAsync).ConfigureAwait(false);
            var serverJoined = true;
            if (server is not null)
            {
                _setPhase(EvidenceNativeObservationPhase.ServerJoin);
                try { await server.ConfigureAwait(false); }
                catch (Exception error)
                {
                    serverJoined = false;
                    if (Recoverable(error)) _record(error);
                    else RetainFatalServerFault(error);
                }
            }
            if (stopWorker is not null)
                await CloseAsync(EvidenceNativeObservationPhase.WorkerJoin, () => new ValueTask(stopWorker())).ConfigureAwait(false);
            return serverJoined;
        }

        /// <summary>Joins the registered transfer after a failed execution unless the holder is already retained.</summary>
        /// <remarks>Setup can fail before registration. The owner supplies its original cleanup token and
        /// one transfer operation. Failure is sticky and still permits the remaining resource closes.</remarks>
        internal async ValueTask<T?> JoinCleanupCustodyAsync<T>(T? retained, Func<CancellationToken, Task<T>>? transfer,
            CancellationToken token) where T : class
        {
            if (retained is not null || transfer is null) return retained;
            _setPhase(EvidenceNativeObservationPhase.CleanupCustody);
            try { return await transfer(token).ConfigureAwait(false); }
            catch (Exception error) when (ContinueCleanup(error)) { RecordFailure(error); return null; }
        }

        /// <summary>Closes accounts through their acquired custody, then the original worker and workspace owners.</summary>
        /// <param name="closeCustodyAccounts">The original custody-owned account close, when custody was acquired.</param>
        /// <param name="closeAccounts">The original direct account close for setup that did not acquire custody.</param>
        /// <param name="worker">The original worker, whose stop task may already have joined.</param>
        /// <param name="custody">The retained workspace custody, when acquired.</param>
        /// <param name="workspace">The original workspace, when acquired.</param>
        /// <remarks>A failed custody close still drains the remaining owners. Direct account close is reserved for setup without custody.</remarks>
        internal async ValueTask CloseWorkspaceResourcesAsync(Func<Task>? closeCustodyAccounts,
            Func<Task>? closeAccounts, IAsyncDisposable? worker, IDisposable? custody, IDisposable? workspace)
        {
            if (closeCustodyAccounts is not null)
                await CloseAsync(EvidenceNativeObservationPhase.AccountsClose,
                    () => new ValueTask(closeCustodyAccounts())).ConfigureAwait(false);
            else if (closeAccounts is not null)
                await CloseAsync(EvidenceNativeObservationPhase.AccountsClose,
                    () => new ValueTask(closeAccounts())).ConfigureAwait(false);
            // Transfer can close these same owners first. The original disposers remain responsible for those joins.
            if (worker is not null)
                await CloseAsync(EvidenceNativeObservationPhase.WorkerClose, worker.DisposeAsync).ConfigureAwait(false);
            Close(EvidenceNativeObservationPhase.CustodyClose, () => custody?.Dispose());
            Close(EvidenceNativeObservationPhase.WorkspaceClose, () => workspace?.Dispose());
        }

        /// <summary>Closes the original execution owners and checks the captured deadline before publication.</summary>
        /// <param name="clock">The original monotonic clock used by <paramref name="sampleFinalCloseBudget"/>.</param>
        /// <param name="sampleFinalCloseBudget">The retained owner's original validation and deadline sample, when acquired.</param>
        /// <param name="serverLifetime">The original server lifetime, when created.</param>
        /// <param name="job">The original job lifetime, when created.</param>
        /// <param name="owner">The original native owner, when acquired.</param>
        /// <param name="input">The original protected launch input, when opened.</param>
        /// <param name="backend">The original backend, when connected.</param>
        /// <remarks>Expected cancellation from closing the owner does not replace the captured monotonic deadline.
        /// Any retained process-level server fault propagates after these final closes.</remarks>
        /// <returns>The original deadline sample for post-close diagnostics, or zero when no sample was obtained.</returns>
        internal (long StartedAt, TimeSpan Remaining) CloseExecutionResources(TimeProvider clock,
            Func<(long StartedAt, TimeSpan Remaining)>? sampleFinalCloseBudget,
            CancellationTokenSource? serverLifetime, CancellationTokenSource? job,
            IDisposable? owner, IDisposable? input, IDisposable? backend)
        {
            (long StartedAt, TimeSpan Remaining) budget = default;
            if (sampleFinalCloseBudget is not null)
                Close(EvidenceNativeObservationPhase.OwnerFinalCheck, () => budget = sampleFinalCloseBudget());
            Close(EvidenceNativeObservationPhase.ServerLifetimeClose, () => serverLifetime?.Dispose());
            Close(EvidenceNativeObservationPhase.JobClose, () => job?.Dispose());
            Close(EvidenceNativeObservationPhase.OwnerClose, () => owner?.Dispose());
            Close(EvidenceNativeObservationPhase.InputClose, () => input?.Dispose());
            Close(EvidenceNativeObservationPhase.BackendClose, () => backend?.Dispose());
            if (sampleFinalCloseBudget is not null)
                Close(EvidenceNativeObservationPhase.FinalDeadline, () => RequireFinalClose(clock, budget.StartedAt, budget.Remaining));
            if (_fatalServerFault is not null) ExceptionDispatchInfo.Throw(_fatalServerFault);
            return budget;
        }

        /// <summary>Closes one synchronous resource and records recoverable errors for later rejection.</summary>
        /// <param name="closePhase">The stage assigned before the close attempt.</param>
        /// <param name="close">The original synchronous close operation.</param>
        internal void Close(EvidenceNativeObservationPhase closePhase, Action close)
        {
            _setPhase(closePhase);
            try { close(); }
            catch (Exception error) when (ContinueCleanup(error)) { RecordFailure(error); }
        }

        /// <summary>Closes one asynchronous resource and records recoverable errors for later rejection.</summary>
        internal async ValueTask CloseAsync(EvidenceNativeObservationPhase closePhase, Func<ValueTask> close)
        {
            _setPhase(closePhase);
            try { await close().ConfigureAwait(false); }
            catch (Exception error) when (ContinueCleanup(error)) { RecordFailure(error); }
        }

        // A second fault cannot replace the server fault or cut short the remaining releases.
        private bool ContinueCleanup(Exception error) => HasFatalServerFault || Recoverable(error);

        private void RecordFailure(Exception error)
        {
            if (HasFatalServerFault) return;
            _record(error);
            Failed = true;
        }
    }

    private static EvidenceAdmissionException Rejected() =>
        new("ASEVD410", "The protected empty Observation execution or final cleanup could not be established.");
}
