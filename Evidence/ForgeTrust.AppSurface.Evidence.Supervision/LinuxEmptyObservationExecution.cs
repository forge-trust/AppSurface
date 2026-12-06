using ForgeTrust.AppSurface.Evidence.Contracts;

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
        // Capture the original owners after server creation and before dispatch. Track the server task separately.
        (EvidenceProtectedLaunchInput Input, LinuxOwnerActivation Owner, LinuxRunAccounts Accounts,
            LinuxRunWorkspace Workspace, LinuxWorkerProcess Worker, LinuxEmptyObservationControlServer Server)?
            controlOwners = null;
        LinuxRunWorkspace.RootCustody? custody = null;
        CancellationTokenSource? job = null;
        CancellationTokenSource? serverLifetime = null;
        Task? serverTask = null;
        EvidenceManifest? manifest = null;
        var failures = new EvidenceNativeObservationFailureLatch();
        var phase = EvidenceNativeObservationPhase.Unknown;
        void Record(Exception error)
        {
            try
            {
                failures.Capture(phase, error,
                phase is EvidenceNativeObservationPhase.ServerRun or EvidenceNativeObservationPhase.ServerCompletion
                    ? controlOwners?.Server.FirstFailure : null,
                phase is EvidenceNativeObservationPhase.Custody or EvidenceNativeObservationPhase.CleanupCustody
                    or EvidenceNativeObservationPhase.FileVerification or EvidenceNativeObservationPhase.AccountsClose
                    ? workspace?.FirstCustodyFailure : null);
            }
            catch (Exception) { } // Diagnostic capture cannot replace the actual execution/cleanup error.
        }
        var failed = false;
        var cleanupFailed = false;
        var resourceCloser = new ResourceCloser(currentPhase => phase = currentPhase, Record);
#if EVIDENCE_PRIVATE_N07
        var n07FailureProjectionWriteAttempted = false;
#endif
        var cancellationProjectionWritten = false;
        var cancellationProjectionWriteAttempted = false;
        var cancellationProjectionStage = LinuxCancellationProjectionStage.Unknown;
        bool accountsClosedUnderCustody;
        uint cancellationResultsGid = 0;
#if EVIDENCE_PRIVATE_N16
        var acceptedWorkProjectionWritten = false;
        var acceptedWorkProjectionWriteAttempted = false;
        uint acceptedWorkResultsGid = 0;
        LinuxN16ProgressDiagnostic.Snapshot? n16ProgressDiagnostic = null;
#endif
        var cleanupToken = CancellationToken.None;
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
            // The compile-time case seeds this exact retained worker output parent before the worker starts.
            // Ordinary images do not compile or call the fixture setup.
            var slotSetup = workspace.PrepareSlotNegativeFixture(owner, accounts, job.Token);
            await WriteSlotObservationAsync([slotSetup], owner, job.Token).ConfigureAwait(false);
#endif
            phase = EvidenceNativeObservationPhase.ListenerBind;
            listener = LinuxControlListener.Bind(owner, accounts, workspace, job.Token);
            phase = EvidenceNativeObservationPhase.WorkerCreate;
            worker = LinuxWorkerProcess.Create(input, owner, accounts, workspace, listener, job.Token);
            phase = EvidenceNativeObservationPhase.WorkerStart;
            await worker.StartAsync(job.Token).ConfigureAwait(false);
            phase = EvidenceNativeObservationPhase.ServerCreate;
            var server = LinuxEmptyObservationControlServer.Create(input, owner, accounts, workspace, listener, worker, job.Token);
            controlOwners = (input, owner, accounts, workspace, worker, server);
            phase = EvidenceNativeObservationPhase.ServerLifetime;
            serverLifetime = CancellationTokenSource.CreateLinkedTokenSource(job.Token);
            phase = EvidenceNativeObservationPhase.ServerRun;
            serverTask = server.RunAsync(serverLifetime.Token);
            await serverTask.ConfigureAwait(false);
            phase = EvidenceNativeObservationPhase.ServerCompletion;
            server.RequireSuccessfulCompletion(job.Token);
            phase = EvidenceNativeObservationPhase.WorkerExit;
            await worker.WaitForExitAsync().ConfigureAwait(false);
            if (EvidenceNativeQualification.DescendantEnabled)
                await worker.ObserveLeaderExitWithDescendantAsync(job.Token).ConfigureAwait(false);
            phase = EvidenceNativeObservationPhase.WorkerStop;
            await worker.StopAndJoinAsync().ConfigureAwait(false);
            phase = EvidenceNativeObservationPhase.WorkerCompletion;
            worker.RequireSuccessfulCompletion();
            if (EvidenceNativeQualification.DescendantEnabled)
            {
                var bytes = worker.CaptureJoinedDescendantObservation();
                owner.RequireCleanup(default);
                using var error = Console.OpenStandardError();
                await error.WriteAsync(bytes, owner.RootTeardownToken).ConfigureAwait(false);
                await error.WriteAsync(new byte[] { (byte)'\n' }, owner.RootTeardownToken).ConfigureAwait(false);
                await error.FlushAsync(owner.RootTeardownToken).ConfigureAwait(false);
                owner.RequireCleanup(default);
            }
            phase = EvidenceNativeObservationPhase.BeginTeardown;
            owner.BeginRootTeardown();
            cleanupToken = owner.RootTeardownToken;
            phase = EvidenceNativeObservationPhase.Custody;
            custody = await workspace.TakeRootCustodyAsync(input, owner, accounts, worker, server, cleanupToken).ConfigureAwait(false);
            phase = EvidenceNativeObservationPhase.FileVerification;
            manifest = custody.VerifyObservationFiles(cleanupToken);
        }
        catch (Exception error) when (Recoverable(error)) { Record(error); failed = true; }
        finally
        {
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
            cleanupFailed |= resourceCloser.Failed;
            if (failed && worker is not null && owner is not null
                && (EvidenceNativeQualification.Current == EvidenceNativeQualificationKind.None
                    || EvidenceNativeQualification.DescendantEnabled))
                try
                {
                    owner.RequireControlIdentity(cleanupToken);
                    if (worker.CaptureObservationWorkerFailure() is { } marker)
                        await Console.Error.WriteLineAsync(marker.AsMemory(), cleanupToken).ConfigureAwait(false);
                }
                catch (Exception error) when (Recoverable(error)) { } // The original failure and cleanup still own the outcome.
#if EVIDENCE_PRIVATE_N10
            // Emit only after the original worker lifetime returned from its joined two-stop/finalization path.
            // The record retains sticky cancellation and reports its physical-settlement projection verbatim.
            if (EvidenceNativeQualification.PendingStartRaceEnabled && failed
                && input is not null && owner is not null && accounts is not null
                && workspace is not null && worker is not null)
                try
                {
                    var observation = worker.CaptureN10PendingStartObservation(input, owner, accounts,
                        workspace, cleanupToken);
                    using var stderr = Console.OpenStandardError();
                    await LinuxObservationDiagnosticOutput.WriteLineAndFlushAsync(stderr, observation, cleanupToken)
                        .ConfigureAwait(false);
                    owner.RequireControlIdentity(cleanupToken);
                }
                catch (Exception error) when (Recoverable(error)) { Record(error); cleanupFailed = true; }
#endif
            if (controlOwners is { } run)
            {
#if EVIDENCE_PRIVATE_N05 || EVIDENCE_PRIVATE_N06
                if (failed || cleanupFailed)
                    try
                    {
                        // The original holder checks physical group/monitor/pump and server joins before any fixture capture.
                        var kernel = run.Worker.CaptureNegativeObservation(
                            run.Input, run.Owner, run.Accounts, run.Workspace, run.Server, cleanupToken);
                        var caseId = EvidenceNativeQualification.Current == EvidenceNativeQualificationKind.SymlinkWorkerOutputSlot ? "N06" : "N05";
                        var joined = LinuxSlotNegativeObservation.EncodeJoinedOutput(caseId,
                            run.Worker.Output ?? throw Rejected());
                        var inspection = run.Workspace.CloseAndCaptureSlotNegativeFixture(cleanupToken);
                        await WriteSlotObservationAsync([inspection, joined.Projection, kernel.Bytes, joined.Raw],
                            run.Owner, cleanupToken).ConfigureAwait(false);
                    }
                    catch (Exception error) when (Recoverable(error)) { Record(error); cleanupFailed = true; }
#endif
                if (EvidenceNativeQualification.ParentReplacementEnabled && failed && !cleanupFailed)
                    try
                    {
                        var evidence = run.Worker.CaptureFailureSettlement(
                            run.Input, run.Owner, run.Accounts, run.Workspace, run.Server, cleanupToken);
#if EVIDENCE_PRIVATE_N07
                        n07FailureProjectionWriteAttempted = true; // A partial strict write forbids a second large record.
#endif
                        await LinuxN07FailureEmitter.WriteAsync(evidence.Settlement, evidence.ReadyDescriptorSha256,
                            run.Server.N07ExecutionStatus, cleanupToken).ConfigureAwait(false);
                    }
                    catch (Exception error) when (Recoverable(error)) { Record(error); cleanupFailed = true; }
#if EVIDENCE_PRIVATE_N07
                // Earlier failed stop/monitor joins must not suppress the separate failure-only transfer.
                // The original-holder guard still rejects missing actual joins or committed READY.
                if (EvidenceNativeQualification.ParentReplacementEnabled && (failed || cleanupFailed)
                    && !n07FailureProjectionWriteAttempted)
                    try
                    {
                        var observation = run.Worker.CaptureN07RejectedFrameObservation(run.Input, run.Owner, run.Accounts,
                            run.Workspace, run.Server, cleanupToken);
                        run.Owner.RequireControlIdentity(cleanupToken);
                        cleanupToken.ThrowIfCancellationRequested();
                        n07FailureProjectionWriteAttempted = true;
                        await Console.Error.WriteLineAsync(System.Text.Encoding.UTF8.GetString(observation.Bytes).AsMemory(),
                            cleanupToken).ConfigureAwait(false);
                        await Console.Error.FlushAsync(cleanupToken).ConfigureAwait(false);
                        run.Owner.RequireControlIdentity(cleanupToken);
                        cleanupToken.ThrowIfCancellationRequested();
                    }
                    catch (Exception error) when (Recoverable(error)) { } // Preserve the original first fault and sticky failure.
#endif
#if EVIDENCE_PRIVATE_N16
                // The negative private control exports only actual past authenticated writes and
                // original joined task/kernel data. It never replaces the worker's nonzero failure.
                if (EvidenceNativeQualification.AcceptedBlockedWorkEnabled && failed && !cleanupFailed)
                    try
                    {
                        var control = run.Server.CaptureAcceptedBlockedWork(
                            run.Input, run.Owner, run.Accounts, run.Workspace, run.Worker, cleanupToken);
                        var kernel = run.Worker.CaptureNegativeObservation(
                            run.Input, run.Owner, run.Accounts, run.Workspace, run.Server, cleanupToken);
                        acceptedWorkResultsGid = run.Accounts.RequireControlOwnedBy(run.Owner, cleanupToken).ResultsGid;
                        cleanupToken.ThrowIfCancellationRequested();
                        acceptedWorkProjectionWriteAttempted = true;
                        using (var stderr = Console.OpenStandardError())
                        {
                            foreach (var bytes in new[] { control, kernel.Bytes })
                                await LinuxObservationDiagnosticOutput.WriteLineAsync(stderr, bytes, cleanupToken).ConfigureAwait(false);
                            await stderr.FlushAsync(cleanupToken).ConfigureAwait(false);
                        }
                        cleanupToken.ThrowIfCancellationRequested();
                        run.Owner.RequireControlIdentity(cleanupToken);
                        acceptedWorkProjectionWritten = true;
                    }
                    catch (Exception error) when (Recoverable(error)) { Record(error); cleanupFailed = true; }
#endif
#if EVIDENCE_PRIVATE_N16
                // Retain one detached snapshot after the original server and worker joins. The CLI can
                // attach it to the already-owned terminal error path without another cleanup-token write.
                if (EvidenceNativeQualification.AcceptedBlockedWorkEnabled && !token.IsCancellationRequested
                    && (failed || cleanupFailed)
                    && !acceptedWorkProjectionWriteAttempted && serverTask?.IsCompleted == true)
                    try
                    {
                        n16ProgressDiagnostic = run.Server.CaptureN16ProgressDiagnostic() with
                        {
                            Client = run.Worker.CaptureJoinedN16ClientProgress()
                        };
                    }
                    catch (Exception error) when (Recoverable(error)) { } // Detached diagnostics never change the first fault or cleanup result.
#endif
                // N11 and N04 are mutually exclusive. Both report from the original joined
                // holders before custody and account closure, retaining their distinct record limits.
                var recordStalledWorker = EvidenceNativeQualification.WorkerStallEnabled;
                if ((recordStalledWorker || EvidenceNativeQualification.PeerReplacementEnabled)
                    && (failed || cleanupFailed) && serverTask is not null)
                    try
                    {
                        var (bytes, maximumBytes) = recordStalledWorker
                            ? (run.Worker.CaptureFailedSettlementObservation(
                                run.Input, run.Owner, run.Accounts, run.Workspace, run.Server, cleanupToken).Bytes,
                                LinuxFailedSettlementObservation.MaximumJsonBytes)
                            : (run.Worker.CaptureNegativeObservation(
                                run.Input, run.Owner, run.Accounts, run.Workspace, run.Server, cleanupToken).Bytes,
                                LinuxNegativeKernelObservation.MaximumJsonBytes);
                        if (bytes.Length == 0 || bytes.Length > maximumBytes) throw Rejected();
                        cleanupToken.ThrowIfCancellationRequested();
                        using (var stderr = Console.OpenStandardError())
                            await LinuxObservationDiagnosticOutput.WriteLineAndFlushAsync(stderr, bytes, cleanupToken)
                                .ConfigureAwait(false);
                        cleanupToken.ThrowIfCancellationRequested();
                        run.Owner.RequireControlIdentity(cleanupToken);
                    }
                    catch (Exception error) when (Recoverable(error)) { Record(error); cleanupFailed = true; }
#if EVIDENCE_PRIVATE_N09
                // The actual workspace holder was acquired before the original SIGINT. After
                // server/worker joins, recheck the empty slot and close both retained descriptors
                // before root custody can release the generated accounts.
                try
                {
                    var allocation = run.Server.CaptureAndCloseN09AllocationSlot(
                        run.Input, run.Owner, run.Accounts, run.Workspace, run.Worker, cleanupToken);
                    if (allocation is not null)
                    {
                        cleanupToken.ThrowIfCancellationRequested();
                        run.Owner.RequireControlIdentity(cleanupToken);
                        using var stderr = Console.OpenStandardError();
                        await LinuxObservationDiagnosticOutput.WriteLineAndFlushAsync(stderr, allocation, cleanupToken)
                            .ConfigureAwait(false);
                        run.Owner.RequireControlIdentity(cleanupToken);
                    }
                }
                catch (Exception error) when (Recoverable(error)) { Record(error); cleanupFailed = true; }
#endif
                // Fixed private cancellation image: original holder projection after server/native/pump joins.
                if (EvidenceNativeQualification.CancellationEnabled && failed)
                    try
                    {
                        // Teardown has closed work admission. The retained control owner still
                        // authenticates cleanup identity without reopening account work access.
                        cancellationResultsGid = run.Accounts.RequireControlOwnedBy(run.Owner, cleanupToken).ResultsGid;
                        var observed = run.Worker.CaptureCancellationJoinedObservation(
                            run.Input, run.Owner, run.Accounts, run.Workspace, run.Server, cleanupToken,
                            ref cancellationProjectionStage);
                        cancellationProjectionStage = LinuxCancellationProjectionStage.SignalProvenance;
                        var signal = run.Server.CaptureCancellationSignal(
                            run.Input, run.Owner, run.Accounts, run.Workspace, run.Worker, cleanupToken);
                        // Even a faulted write may have emitted a partial line. Do not append another
                        // potentially large projection once any original output write was attempted.
                        cancellationProjectionWriteAttempted = true;
                        await WriteCancellationRecordsAsync(signal, () => observed.Kernel.Bytes, observed.JoinedStreams,
                            currentStage => cancellationProjectionStage = currentStage, static () => Console.Error, cleanupToken)
                            .ConfigureAwait(false);
                        cancellationProjectionWritten = true;
                    }
                    catch (Exception error) when (Recoverable(error))
                    {
                        Record(error); cleanupFailed = true;
                        // This separate, bounded checkpoint explains a later capture failure without
                        // replacing the earlier server failure or any original settlement predicate.
                        // A joined nonzero worker can lack the successful negative-kernel projection.
                        // Retain the original post-pump unit/group and lifetime state if READY committed.
                        // A pre-READY or otherwise unjoined failure keeps the existing pump-only fallback.
                        // Neither diagnostic replaces the first fault or upgrades settlement/cleanup.
                        await WriteCancellationFailureRecordsAsync(
                            () => LinuxCancellationProjectionFailure.EncodeDetached(run.Owner.RunId, cancellationProjectionStage, error),
                            cancellationProjectionWriteAttempted ? [] :
                            [
                                () => run.Worker.CaptureFailedSettlementObservation(run.Input, run.Owner, run.Accounts,
                                    run.Workspace, run.Server, cleanupToken).Bytes,
                                () => run.Worker.CaptureJoinedOutputDiagnostic(run.Owner.RunId),
                            ],
                            () => run.Owner.RequireControlIdentity(cleanupToken), Record, Console.OpenStandardError, cleanupToken)
                            .ConfigureAwait(false);
                    }
                if (custody is null)
                    try
                    {
                        phase = EvidenceNativeObservationPhase.CleanupCustody;
                        custody = await run.Workspace.TakeRootCustodyAsync(
                            run.Input, run.Owner, run.Accounts, run.Worker, run.Server, cleanupToken)
                            .ConfigureAwait(false);
                    }
                    catch (Exception error) when (Recoverable(error)) { Record(error); cleanupFailed = true; }
            }
            accountsClosedUnderCustody = await resourceCloser.CloseWorkspaceResourcesAsync(
                custody is { } ownedCustody ? () => ownedCustody.CloseAccountsAsync(cleanupToken) : null,
                accounts is { } ownedAccounts ? () => ownedAccounts.CloseAsync(cleanupToken) : null,
                worker, custody, workspace).ConfigureAwait(false);
            var clock = TimeProvider.System;
            resourceCloser.CloseExecutionResources(clock, owner is null ? null : () =>
            {
                cleanupToken.ThrowIfCancellationRequested();
                owner.RequireControlIdentity(cleanupToken);
                return (clock.GetTimestamp(), owner.CleanupRemaining);
            }, serverLifetime, job, owner, input, backend);
        }
        if (cleanupFailed || resourceCloser.Failed)
        {
#if EVIDENCE_PRIVATE_N16
            throw failures.RejectedWithN16Progress(n16ProgressDiagnostic);
#else
            throw failures.Rejected();
#endif
        }
        token.ThrowIfCancellationRequested();
        // The optional diagnostic is attached only after every original cleanup and deadline check.
        // No earlier first-fault projection can conceal a failed finalization behind this record.
        if (failed && cancellationProjectionWritten && accountsClosedUnderCustody && owner is not null)
            throw failures.Rejected(owner.RunId, cancellationResultsGid);
#if EVIDENCE_PRIVATE_N16
        if (failed && acceptedWorkProjectionWritten && accountsClosedUnderCustody && owner is not null)
            throw failures.RejectedWithN16Progress(n16ProgressDiagnostic, owner.RunId, acceptedWorkResultsGid,
                LinuxNegativeCleanupKind.AcceptedBlockedWork);
#endif
        if (failed || manifest is null)
        {
#if EVIDENCE_PRIVATE_N16
            throw failures.RejectedWithN16Progress(n16ProgressDiagnostic);
#else
            throw failures.Rejected();
#endif
        }
        return manifest;
    }

    /// <summary>Writes the original cancellation signal, kernel and joined-stream records in order.</summary>
    /// <param name="signal">The already captured signal record.</param>
    /// <param name="copyKernelRecord">Copies the already captured kernel record at its write stage.</param>
    /// <param name="joinedStreams">The already encoded joined output record.</param>
    /// <param name="setStage">Records the checkpoint before each write and the final token check.</param>
    /// <param name="getError">Returns the caller-owned error writer for each original write.</param>
    /// <param name="token">The original cleanup token used for the joined-stream write and final check.</param>
    /// <remarks>The caller authenticates and captures the records and marks the attempt before calling.
    /// A failed or cancelled write stops the sequence and keeps the failing checkpoint.</remarks>
    internal static async Task WriteCancellationRecordsAsync(string signal, Func<byte[]> copyKernelRecord,
        byte[] joinedStreams, Action<LinuxCancellationProjectionStage> setStage, Func<TextWriter> getError, CancellationToken token)
    {
        setStage(LinuxCancellationProjectionStage.SignalWrite);
        await getError().WriteLineAsync(signal).ConfigureAwait(false);
        setStage(LinuxCancellationProjectionStage.KernelWrite);
        await getError().WriteLineAsync(System.Text.Encoding.UTF8.GetString(copyKernelRecord())).ConfigureAwait(false);
        setStage(LinuxCancellationProjectionStage.JoinedStreamWrite);
        token.ThrowIfCancellationRequested();
        await getError().WriteLineAsync(System.Text.Encoding.UTF8.GetString(joinedStreams).AsMemory(), token).ConfigureAwait(false);
        setStage(LinuxCancellationProjectionStage.FinalBound);
        token.ThrowIfCancellationRequested();
    }

    /// <summary>Writes the bounded cancellation diagnostic and at most one fallback payload.</summary>
    /// <param name="describeFailure">Captures the bounded diagnostic for the original projection failure.</param>
    /// <param name="fallbacks">Ordered capture attempts for the original joined holders. Empty after earlier payload I/O.</param>
    /// <param name="requireCurrentOwner">The caller's original owner check, before capture and after flushing.</param>
    /// <param name="recordFailure">Records recoverable errors without altering the existing terminal result.</param>
    /// <param name="openError">Opens a writer that the attempt owns through its recheck and close.</param>
    /// <param name="token">The original cleanup token for the write and flush.</param>
    /// <remarks>The caller supplies all native checks and data. Once payload output is attempted, even a partial
    /// write or failed close forbids any later fallback payload. Failure of the small diagnostic is recorded
    /// independently of that payload limit.</remarks>
    internal static async Task WriteCancellationFailureRecordsAsync(Func<byte[]> describeFailure,
        IReadOnlyList<Func<byte[]>> fallbacks, Action requireCurrentOwner, Action<Exception> recordFailure,
        Func<Stream> openError, CancellationToken token)
    {
        await TryWriteAsync(describeFailure).ConfigureAwait(false);
        foreach (var capture in fallbacks)
            if (await TryWriteAsync(capture).ConfigureAwait(false))
                break;

        async Task<bool> TryWriteAsync(Func<byte[]> capture)
        {
            var writeAttempted = false;
            try
            {
                requireCurrentOwner();
                var bytes = capture();
                writeAttempted = true;
                using var error = openError();
                await LinuxObservationDiagnosticOutput.WriteLineAndFlushAsync(error, bytes, token).ConfigureAwait(false);
                requireCurrentOwner();
            }
            catch (Exception error) when (Recoverable(error)) { recordFailure(error); }
            return writeAttempted;
        }
    }

#if EVIDENCE_PRIVATE_N05 || EVIDENCE_PRIVATE_N06
    private static async Task WriteSlotObservationAsync(byte[][] records, LinuxOwnerActivation owner, CancellationToken token)
    {
        owner.RequireControlIdentity(token);
        using var stderr = Console.OpenStandardError();
        foreach (var record in records)
        {
            token.ThrowIfCancellationRequested();
            await LinuxObservationDiagnosticOutput.WriteLineAsync(stderr, record, token).ConfigureAwait(false);
        }
        await stderr.FlushAsync(token).ConfigureAwait(false);
        owner.RequireControlIdentity(token);
    }
#endif

    /// <summary>Encodes fixed private cancellation cleanup data; it creates no native ownership or completion capability.</summary>
    /// <param name="generation">Original generation data; native composition supplies the actual owner generation.</param>
    /// <param name="resultsGid">Original nonroot results group ID, copied through the retained control owner
    /// before account cleanup changes NSS.</param>
    /// <returns>Bounded JSON with no raw exception, path, message, admission or successful-run claim.</returns>
    /// <exception cref="EvidenceAdmissionException">Fixed ASEVD410 for empty generation or reserved group data.</exception>
    /// <remarks>
    /// Detached calls prove encoding only. RunAsync emits these bytes solely after the original root
    /// custody account-close task, every local-owner close and final remaining-interval check succeed.
    /// Native validation must separately bind the exact root image and process exit, require root-owned
    /// terminal filesystem custody and independently observe all generated NSS names and IDs absent.
    /// </remarks>
    internal static string EncodeCancellationCleanupDetached(Guid generation, uint resultsGid)
        => EncodeNegativeCleanupDetached(generation, resultsGid, LinuxNegativeCleanupKind.Cancellation);

    /// <summary>Encodes one closed failure-only cleanup record; detached calls establish encoding only.</summary>
    /// <param name="generation">Original owner generation data, not a caller capability.</param>
    /// <param name="resultsGid">Original nonreserved results group, copied before account deletion.</param>
    /// <param name="kind">One of the two closed negative cleanup diagnostic families.</param>
    /// <returns>Bounded fixed-schema JSON with no raw error or native authority.</returns>
    /// <exception cref="EvidenceAdmissionException">Fixed ASEVD410 for invalid generation, group or kind.</exception>
    /// <remarks>
    /// The cancellation schema remains unchanged. Accepted-work cleanup is a separate schema required
    /// in addition to its pre-custody event and kernel records. Native composition alone attaches it
    /// after strict original account/handle closure and the final captured monotonic deadline check.
    /// An expected nonzero root exit without this record cannot prove successful negative-run cleanup.
    /// </remarks>
    internal static string EncodeNegativeCleanupDetached(Guid generation, uint resultsGid, LinuxNegativeCleanupKind kind)
    {
        if (generation == Guid.Empty || resultsGid is 0 or uint.MaxValue || !Enum.IsDefined(kind)) throw Rejected();
        return System.Text.Encoding.UTF8.GetString(EvidenceCanonicalJson.Serialize(new
        {
            schema = kind == LinuxNegativeCleanupKind.Cancellation
                ? "issue779-cancellation-root-cleanup-v1" : "issue779-accepted-work-root-cleanup-v1",
            generation = generation.ToString("N"),
            results_gid = resultsGid,
            accounts_closed = true,
            root_custody_closed = true,
            original_owners_closed = true,
            observation_only = true,
            native_authority = false,
            native_acceptance = false
        }));
    }

    /// <summary>Checks captured timing data after native owners close; it neither renews a deadline nor issues authority.</summary>
    /// <remarks>
    /// Native composition supplies the original monotonic clock and remaining interval immediately before
    /// closing its owner. Deliberate owner disposal cancellation is not an expiry signal. Portable clock
    /// controls cannot establish native completion, account release, admission or a successful run.
    /// </remarks>
    internal static void RequireFinalClose(TimeProvider clock, long startedAt, TimeSpan remaining,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (clock is null || remaining <= TimeSpan.Zero || remaining > TimeSpan.FromSeconds(660)) throw Rejected();
        var elapsed = clock.GetElapsedTime(startedAt);
        if (elapsed < TimeSpan.Zero || elapsed >= remaining) throw Rejected();
        token.ThrowIfCancellationRequested();
    }

    /// <summary>Shares phase recording and the failure latch across the original cleanup closes.</summary>
    internal sealed class ResourceCloser
    {
        private readonly Action<EvidenceNativeObservationPhase> _setPhase;
        private readonly Action<Exception> _record;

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

        /// <summary>Interrupts control I/O and joins its original operations before stopping the worker.</summary>
        /// <param name="cancelServer">Interrupts the original control server lifetime.</param>
        /// <param name="listener">The original listener, when acquired.</param>
        /// <param name="server">The original server task, when dispatched.</param>
        /// <param name="stopWorker">The original worker's retained stop and join operation, when acquired.</param>
        /// <returns>False on a recoverable server join failure. Resource close failures are recorded through <see cref="Failed"/>.</returns>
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
                catch (Exception error) when (Recoverable(error)) { _record(error); serverJoined = false; }
            }
            if (stopWorker is not null)
                await CloseAsync(EvidenceNativeObservationPhase.WorkerJoin, () => new ValueTask(stopWorker())).ConfigureAwait(false);
            return serverJoined;
        }

        /// <summary>Closes accounts through their acquired custody, then the original worker and workspace owners.</summary>
        /// <param name="closeCustodyAccounts">The original custody-owned account close, when custody was acquired.</param>
        /// <param name="closeAccounts">The original direct account close for setup that did not acquire custody.</param>
        /// <param name="worker">The original worker, whose stop task may already have joined.</param>
        /// <param name="custody">The retained workspace custody, when acquired.</param>
        /// <param name="workspace">The original workspace, when acquired.</param>
        /// <returns>Whether accounts closed successfully through custody.</returns>
        /// <remarks>A failed custody close still drains the remaining owners. Direct account close is reserved for setup without custody.</remarks>
        internal async ValueTask<bool> CloseWorkspaceResourcesAsync(Func<Task>? closeCustodyAccounts,
            Func<Task>? closeAccounts, IAsyncDisposable? worker, IDisposable? custody, IDisposable? workspace)
        {
            var accountsClosedUnderCustody = false;
            if (closeCustodyAccounts is not null)
                accountsClosedUnderCustody = await CloseAsync(EvidenceNativeObservationPhase.AccountsClose,
                    () => new ValueTask(closeCustodyAccounts())).ConfigureAwait(false);
            else if (closeAccounts is not null)
                await CloseAsync(EvidenceNativeObservationPhase.AccountsClose,
                    () => new ValueTask(closeAccounts())).ConfigureAwait(false);
            // Transfer can close these same owners first. The original disposers remain responsible for those joins.
            if (worker is not null)
                await CloseAsync(EvidenceNativeObservationPhase.WorkerClose, worker.DisposeAsync).ConfigureAwait(false);
            Close(EvidenceNativeObservationPhase.CustodyClose, () => custody?.Dispose());
            Close(EvidenceNativeObservationPhase.WorkspaceClose, () => workspace?.Dispose());
            return accountsClosedUnderCustody;
        }

        /// <summary>Closes the original execution owners and checks the captured deadline before publication.</summary>
        /// <param name="clock">The original monotonic clock used by <paramref name="sampleFinalCloseBudget"/>.</param>
        /// <param name="sampleFinalCloseBudget">The retained owner's original validation and deadline sample, when acquired.</param>
        /// <param name="serverLifetime">The original server lifetime, when created.</param>
        /// <param name="job">The original job lifetime, when created.</param>
        /// <param name="owner">The original native owner, when acquired.</param>
        /// <param name="input">The original protected launch input, when opened.</param>
        /// <param name="backend">The original backend, when connected.</param>
        /// <remarks>Expected cancellation from closing the owner does not replace the captured monotonic deadline.</remarks>
        internal void CloseExecutionResources(TimeProvider clock, Func<(long StartedAt, TimeSpan Remaining)>? sampleFinalCloseBudget,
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
        }

        /// <summary>Closes one synchronous resource and records recoverable errors for later rejection.</summary>
        /// <param name="closePhase">The stage assigned before the close attempt.</param>
        /// <param name="close">The original synchronous close operation.</param>
        internal void Close(EvidenceNativeObservationPhase closePhase, Action close)
        {
            _setPhase(closePhase);
            try { close(); }
            catch (Exception error) when (Recoverable(error)) { RecordFailure(error); }
        }

        /// <summary>Closes one asynchronous resource and reports whether that close succeeded.</summary>
        /// <param name="closePhase">The stage assigned before the close attempt.</param>
        /// <param name="close">The original asynchronous close operation.</param>
        /// <returns><see langword="true"/> after successful closure, otherwise <see langword="false"/>.</returns>
        internal async ValueTask<bool> CloseAsync(EvidenceNativeObservationPhase closePhase, Func<ValueTask> close)
        {
            _setPhase(closePhase);
            try
            {
                await close().ConfigureAwait(false);
                return true;
            }
            catch (Exception error) when (Recoverable(error))
            {
                RecordFailure(error);
                return false;
            }
        }

        private void RecordFailure(Exception error)
        {
            _record(error);
            Failed = true;
        }
    }

    private static bool Recoverable(Exception error) =>
        error is not (OutOfMemoryException or StackOverflowException or AccessViolationException);
    private static EvidenceAdmissionException Rejected() =>
        new("ASEVD410", "The protected empty Observation execution or final cleanup could not be established.");
}
