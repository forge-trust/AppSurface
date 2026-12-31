#if EVIDENCE_PRIVATE_SLOT || EVIDENCE_PRIVATE_N11 || EVIDENCE_PRIVATE_N12 || EVIDENCE_PRIVATE_N16
#define OBSERVE_READY_DESCRIPTOR
#endif

using System.Runtime.ExceptionServices;
using ForgeTrust.AppSurface.Evidence.Contracts;
using static ForgeTrust.AppSurface.Evidence.Supervision.SupervisionCleanup;

namespace ForgeTrust.AppSurface.Evidence.Supervision;

/// <summary>Owns actual authenticated ready/stop/wait/exit I/O for the genuine empty-targeted Observation checkpoint.</summary>
/// <remarks>
/// The factory accepts only the same native owners and an already started same-image worker. It
/// independently resolves protected policy/diff bytes; no caller-injected plan, handler, producer or join
/// assertion can enroll a workload. Run, artifact and application requests reject. Only the private
/// N16 image registers a fixed process-local body with no descendants. The worker
/// itself is excluded: its stop/wait request cannot join its own process or active control handler.
/// Exit ACK is only protocol completion. The outer root owner must subsequently join the worker's original
/// native/output tasks, recheck custody, close filesystem ownership and delete accounts strictly.
/// </remarks>
internal sealed class LinuxEmptyObservationControlServer
{
    private readonly LinuxOwnerActivation _owner;
    private readonly LinuxControlListener _listener;
    private readonly LinuxWorkerProcess _worker;
    private readonly EvidenceProtectedLaunchInput _input;
    private readonly LinuxRunAccounts _accounts;
    private readonly LinuxRunWorkspace _workspace;
    private readonly SupervisionWorkRegistry _ledger = new();
#if EVIDENCE_PRIVATE_N16
    private readonly LinuxAcceptedWorkObservation _acceptedWork;
#endif
    private readonly SupervisionControlSequence _sequence;
    private readonly SupervisionSingleAttempt _run = new();
    private readonly SemaphoreSlim _replyOrder = new(1, 1);
    private readonly TaskCompletionSource _exitCommitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _exitIntent = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _executionGate = new();
    private Task? _execution;
    private readonly ControlFailureRecorder _failureRecorder;
    private int _ioJoined;
    private int _localOwnersClosed;
#if OBSERVE_READY_DESCRIPTOR
    private string? _committedReadyDescriptorSha256;
#endif
#if EVIDENCE_PRIVATE_N04 || EVIDENCE_PRIVATE_N07 || EVIDENCE_PRIVATE_N08 || EVIDENCE_PRIVATE_N09
    /// <summary>Gets the original workspace observation only after the selected operation completed.</summary>
    internal byte[]? AllocationCheckpoint { get; private set; }
    /// <summary>Gets the successful pidfd signal number, or zero when the case sent no signal.</summary>
    internal int AllocationSignal { get; private set; }
#endif
#if EVIDENCE_PRIVATE_N11
    /// <summary>Gets the original monotonic sample before the authenticated READY response.</summary>
    internal long? ReadyStartedAt { get; private set; }
    /// <summary>True only after the authenticated positive WAIT reply has committed on the original server.</summary>
    internal bool StallWaitCommitted { get; private set; }
#endif
    private readonly LinuxControlFailureLatch _failures = new();

    /// <summary>Gets first caught server-fault data; this establishes no protocol or native outcome.</summary>
    internal LinuxControlFailure? FirstFailure => _failures.First;

    private LinuxEmptyObservationControlServer(EvidenceProtectedLaunchInput input, LinuxOwnerActivation owner,
        LinuxRunAccounts accounts, LinuxRunWorkspace workspace, LinuxControlListener listener, LinuxWorkerProcess worker)
    {
        _input = input; _owner = owner; _listener = listener; _worker = worker;
        _accounts = accounts; _workspace = workspace;
#if EVIDENCE_PRIVATE_N16
        _acceptedWork = new(_ledger);
        _sequence = new(_ledger, StopAcceptedWorkAsync, _failures);
#else
        _sequence = new(_ledger, StopEmptyDescendantsAsync, _failures);
#endif
        _failureRecorder = new(_failures, _sequence);
    }

    /// <summary>Binds the original actual owners and verifies a genuine resolved empty targeted policy before server construction.</summary>
    /// <remarks>This cannot activate the reserved supervisor entry or qualify an application/consumer.</remarks>
    internal static LinuxEmptyObservationControlServer Create(EvidenceProtectedLaunchInput input,
        LinuxOwnerActivation owner, LinuxRunAccounts accounts, LinuxRunWorkspace workspace,
        LinuxControlListener listener, LinuxWorkerProcess worker, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(input); ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(accounts); ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(listener); ArgumentNullException.ThrowIfNull(worker);
        worker.ClaimControlServer(input, owner, accounts, workspace, listener, token);
        _ = EvidenceEmptyObservationPlan.FromInput(input, token);
        _ = worker.RequireWorker(token);
        worker.RequireServerOwner(input, owner, accounts, workspace, listener, token);
        return new(input, owner, accounts, workspace, listener, worker);
    }

    /// <summary>Registers and joins every original accept, handler, response write and accepted connection close.</summary>
    /// <param name="token">Independent root/control lifetime; a worker's per-operation cancellation never owns this token.</param>
    /// <remarks>
    /// One pending accept and at most 32 handlers are retained. Per-request I/O is capped by the protected
    /// admission bound and original job remainder. Cleanup has one cumulative stop/cleanup bound; later
    /// requests cannot reset it. The reply semaphore orders ACK commits, including a client which sends
    /// its next request immediately after receiving LF while the prior server continuation still runs.
    /// No handler calls this drain or the worker's final stop/join. Caller cancellation closes actual I/O;
    /// every original operation remains joined before return, including ignored cancellation.
    /// A process-level STOP fault is retained across the handler and control joins and cannot authorize custody.
    /// A valid EXIT claim signals intent, forbids further accept dispatch and joins listening admission before
    /// ACK bytes. Intent grants no successful commit. Current handlers and connections remain retained through
    /// writes, release and final owner checks, then full listener disposal closes the native named handles.
    /// </remarks>
    internal Task RunAsync(CancellationToken token)
    {
        var dispatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task execution;
        lock (_executionGate)
        {
            _run.Claim();
            execution = RunOwnedAsync(dispatch.Task, token);
            _execution = execution;
        }
        dispatch.SetResult();
        return execution;
    }

    /// <summary>Requires actual completed server I/O and original native references before filesystem custody.</summary>
    /// <remarks>Protocol failure may remain; this guard grants neither successful execution nor account deletion.</remarks>
    internal void RequireCustodyOwner(EvidenceProtectedLaunchInput input, LinuxOwnerActivation owner,
        LinuxRunAccounts accounts, LinuxRunWorkspace workspace, LinuxWorkerProcess worker, CancellationToken token)
    {
        RequireOriginalOwners(input, owner, accounts, workspace, worker);
        owner.RequireControlIdentity(token);
        lock (_executionGate)
            if (_execution?.IsCompleted != true || Volatile.Read(ref _ioJoined) == 0
                || Volatile.Read(ref _localOwnersClosed) == 0 || _failureRecorder.ConnectionCloseFailed
                || !_ledger.IsControlAdmissionClosed || _ledger.ActiveControls != 0
                || !_ledger.IsWorkloadAdmissionClosed || _ledger.ActiveWorkloads != 0) throw Rejected();
        owner.RequireControlIdentity(token);
    }

#if OBSERVE_READY_DESCRIPTOR
    /// <summary>Returns the original descriptor digest after the original READY write and server drain.</summary>
    /// <remarks>The digest remains observation data only. It cannot replace the sealed-workspace comparison.</remarks>
    internal string RequireCommittedReadyDescriptor(EvidenceProtectedLaunchInput input, LinuxOwnerActivation owner,
        LinuxRunAccounts accounts, LinuxRunWorkspace workspace, LinuxWorkerProcess worker, CancellationToken token)
    {
        RequireCustodyOwner(input, owner, accounts, workspace, worker, token);
        var digest = Volatile.Read(ref _committedReadyDescriptorSha256);
        if (digest is null
            || !string.Equals(digest, _workspace.DescriptorSha256, StringComparison.Ordinal)) throw Rejected();
        owner.RequireControlIdentity(token);
        return digest;
    }
#endif

    private void RequireOriginalOwners(EvidenceProtectedLaunchInput input, LinuxOwnerActivation owner,
        LinuxRunAccounts accounts, LinuxRunWorkspace workspace, LinuxWorkerProcess worker)
    {
        if (!ReferenceEquals(input, _input) || !ReferenceEquals(owner, _owner)
            || !ReferenceEquals(accounts, _accounts) || !ReferenceEquals(workspace, _workspace)
            || !ReferenceEquals(worker, _worker)) throw Rejected();
    }

    /// <summary>Obtains the actual drained listener's original named-inode comparison data for native custody.</summary>
    /// <remarks>Does not seal an inode, clear any failure or release accounts.</remarks>
    internal LinuxProtectedMetadata RequireCustodySocket(CancellationToken token)
    {
        RequireCustodyOwner(_input, _owner, _accounts, _workspace, _worker, token);
        return _listener.RequireCustodySocket(_owner, _accounts, _workspace, token);
    }

    /// <summary>Requires the original successful server task and all committed protocol steps before final-file claims.</summary>
    /// <remarks>Physical custody after a failed protocol remains possible, but cannot pass this success guard.</remarks>
    internal void RequireSuccessfulCompletion(CancellationToken token)
    {
        RequireCustodyOwner(_input, _owner, _accounts, _workspace, _worker, token);
        lock (_executionGate)
            if (_execution?.IsCompletedSuccessfully != true || !_sequence.ExitAcknowledged
                || !_ledger.IsSettled) throw Rejected();
#if EVIDENCE_PRIVATE_N16
        _acceptedWork.RequireComplete(_sequence);
#endif
        _owner.RequireControlIdentity(token);
    }

    private async Task RunOwnedAsync(Task dispatch, CancellationToken token)
    {
        await dispatch.ConfigureAwait(false);
        try
        {
            await RunCoreAsync(token).ConfigureAwait(false);
        }
        finally
        {
            _failureRecorder.CloseReplyGate(_replyOrder);
            Interlocked.Exchange(ref _localOwnersClosed, 1);
        }
    }

    private async Task RunCoreAsync(CancellationToken token)
    {
        var stage = LinuxControlFailureStage.PeerCheck;
        try
        {
            var peer = _worker.RequireWorker(token);
            stage = LinuxControlFailureStage.WorkerExitTask;
            var naturalExit = _worker.WaitForExitAsync();
            stage = LinuxControlFailureStage.RequestLifetime;
            using var requests = CancellationTokenSource.CreateLinkedTokenSource(token, _owner.TeardownCancellation);
            stage = LinuxControlFailureStage.RequestLifetime;
            requests.CancelAfter(_owner.CleanupRemaining);
            stage = LinuxControlFailureStage.RequestLifetime;
            using var accepts = CancellationTokenSource.CreateLinkedTokenSource(requests.Token);
            stage = LinuxControlFailureStage.RequestLifetime;
            var handlers = new List<Task>(SupervisionWorkRegistry.MaximumActiveControls);
            Task[] acceptWakeSignals = [_exitIntent.Task, _exitCommitted.Task, naturalExit];
            Action<LinuxControlFailureStage> atStage = currentStage => stage = currentStage;
            Task<LinuxControlConnection>? pending = null;
            try
            {
                while (!_exitIntent.Task.IsCompleted && !_exitCommitted.Task.IsCompleted && !naturalExit.IsCompleted)
                {
                    stage = LinuxControlFailureStage.AcceptLoop;
                    requests.Token.ThrowIfCancellationRequested();
                    if (!await TryReclaimHandlerCapacityAsync(handlers, acceptWakeSignals, atStage, requests.Token)
                        .ConfigureAwait(false))
                        continue;
                    stage = LinuxControlFailureStage.Accept;
                    SupervisionAcceptOwnership<LinuxControlConnection>.RegisteredAccept registeredAccept;
                    lock (_executionGate)
                    {
                        if (_exitIntent.Task.IsCompleted) break;
                        registeredAccept = _listener.RegisterAccept(peer, accepts.Token);
                    }
                    pending = registeredAccept.Task;
                    registeredAccept.Dispatch(); // Actual accept work starts outside both admission gates.
                    stage = LinuxControlFailureStage.AcceptJoin;
                    var next = await Task.WhenAny(pending, _exitIntent.Task, _exitCommitted.Task, naturalExit)
                        .WaitAsync(requests.Token).ConfigureAwait(false);
                    if (_exitIntent.Task.IsCompleted || !ReferenceEquals(next, pending)) break;
                    stage = LinuxControlFailureStage.AcceptJoin;
                    var connection = await pending.ConfigureAwait(false);
                    pending = null;
                    stage = LinuxControlFailureStage.ControlRegistration;
                    var dispatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    lock (_executionGate)
                    {
                        if (_exitIntent.Task.IsCompleted) break; // Published result remains listener-owned for final close.
                        var control = _ledger.BeginControl();
                        stage = LinuxControlFailureStage.HandlerDispatch;
                        handlers.Add(HandleRegisteredAsync(dispatch.Task, connection, control, requests.Token));
                    }
                    dispatch.SetResult();
                }
            }
            catch (Exception error) when (Recoverable(error))
            {
                _failureRecorder.RecordRunLoopFailure(stage, error, () => _listener.FirstFailure);
            }
            finally
            {
                var ioJoined = true;
                stage = LinuxControlFailureStage.AcceptCancel;
                _failureRecorder.CancelAccepts(accepts);
                // Valid EXIT intent retains live handlers through their writes. Failure without EXIT still
                // closes all results first to interrupt their original I/O, as before.
                var exitIntent = _exitIntent.Task.IsCompleted;
                stage = LinuxControlFailureStage.ListenerClose;
                ioJoined &= await _failureRecorder.JoinAsync(() => exitIntent
                    ? _listener.CloseAcceptAdmissionAsync()
                    : _listener.DisposeAsync().AsTask(), stage,
                    previousFailure: () => _listener.FirstFailure).ConfigureAwait(false);
                if (pending is not null)
                {
                    stage = LinuxControlFailureStage.PendingAcceptJoin;
                    try { await pending.ConfigureAwait(false); }
                    catch (Exception error) when (Recoverable(error)) { /* Listener drain independently latches unexpected failure; pending accept cancellation is expected. */ }
                }
                stage = LinuxControlFailureStage.HandlersJoin;
                ioJoined &= await _failureRecorder.JoinAsync(() => Task.WhenAll(handlers), stage).ConfigureAwait(false);
                if (exitIntent)
                {
                    stage = LinuxControlFailureStage.ListenerClose;
                    ioJoined &= await _failureRecorder.JoinAsync(() => _listener.DisposeAsync().AsTask(), stage,
                        previousFailure: () => _listener.FirstFailure).ConfigureAwait(false);
                }
                stage = LinuxControlFailureStage.DescendantsStop;
                await _failureRecorder.JoinAsync(() => _sequence.StopAsync(CleanupToken(), finalDrain: true), stage)
                    .ConfigureAwait(false);
                stage = LinuxControlFailureStage.ControlsJoin;
                ioJoined &= await _failureRecorder.JoinAsync(() => _ledger.CloseAndJoinControlsAsync(), stage).ConfigureAwait(false);
                _failureRecorder.ThrowIfFatalJoin();
                if (ioJoined && !_failureRecorder.ConnectionCloseFailed)
                    Interlocked.Exchange(ref _ioJoined, 1);
            }
            stage = LinuxControlFailureStage.FinalCancellation;
            token.ThrowIfCancellationRequested();
            stage = LinuxControlFailureStage.CleanupBound;
            RequireCleanupBound();
            stage = LinuxControlFailureStage.OwnerCheck;
            _owner.RequireControlIdentity(default);
            _failureRecorder.RequireCompletedProtocol(_ledger, naturalExit, _exitCommitted.Task);
            stage = LinuxControlFailureStage.CleanupBound;
            RequireCleanupBound();
        }
        catch (Exception error) when (Recoverable(error))
        { _failures.Capture(stage, null, error); throw; }
    }

    /// <summary>Reclaims completed handlers or waits for an original task to wake a full accept loop.</summary>
    /// <param name="handlers">The accept loop's retained handler tasks, owned exclusively by that loop.</param>
    /// <param name="wakeSignals">The original signals that can interrupt a wait for handler capacity.</param>
    /// <param name="atStage">Records the active join or wait for the caller's failure diagnostics.</param>
    /// <param name="token">The original request-lifetime token for the capacity wait.</param>
    /// <returns>True if the caller may proceed to its accept checks. After a wake, false requires the
    /// caller to recheck exit and cancellation and reclaim capacity before accepting.</returns>
    /// <remarks>A wake does not join its task. Only a successful await removes a retained handler.</remarks>
    internal static async ValueTask<bool> TryReclaimHandlerCapacityAsync(List<Task> handlers,
        IReadOnlyList<Task> wakeSignals, Action<LinuxControlFailureStage> atStage, CancellationToken token)
    {
        for (var index = handlers.Count - 1; index >= 0; index--)
            if (handlers[index].IsCompleted)
            {
                atStage(LinuxControlFailureStage.HandlerJoin);
                await handlers[index].ConfigureAwait(false);
                handlers.RemoveAt(index);
            }

        if (handlers.Count != SupervisionWorkRegistry.MaximumActiveControls) return true;
        atStage(LinuxControlFailureStage.CapacityWait);
        await Task.WhenAny(handlers.Concat(wakeSignals)).WaitAsync(token).ConfigureAwait(false);
        return false;
    }

    private async Task HandleRegisteredAsync(Task dispatch, LinuxControlConnection connection,
        SupervisionWorkRegistry.Control control, CancellationToken token)
    {
        await dispatch.ConfigureAwait(false);
        await HandleAsync(connection, control, token).ConfigureAwait(false);
    }

    private async Task HandleAsync(LinuxControlConnection connection, SupervisionWorkRegistry.Control control,
        CancellationToken rootToken)
    {
        SupervisionControlSequence.Reply? claim = null;
        var heldReplyOrder = false;
        var released = false;
        var committedExit = false;
        CancellationTokenRegistration cleanupCancellation = default;
        var isCleanupRequest = false;
        var stage = LinuxControlFailureStage.RequestLifetime;
        EvidenceControlOperation? operation = null;
#if OBSERVE_READY_DESCRIPTOR
        string? readyDescriptorSha256 = null;
#endif
        try
        {
            using var io = CancellationTokenSource.CreateLinkedTokenSource(rootToken);
            try
            {
                io.CancelAfter(TimeSpan.FromTicks(Math.Min(_owner.CleanupRemaining.Ticks,
                    TimeSpan.FromSeconds(_input.Request.AdmissionSeconds).Ticks)));
                stage = LinuxControlFailureStage.RequestRead;
                var request = await connection.ReadRequestAsync(io.Token).ConfigureAwait(false);
                operation = request.Operation;
                stage = LinuxControlFailureStage.RequestClassify;
                isCleanupRequest = request is EvidenceStopControlRequest or EvidenceWaitControlRequest or EvidenceExitControlRequest;
                if (isCleanupRequest)
                {
                    stage = LinuxControlFailureStage.CleanupRegistration;
                    var cleanupToken = CleanupToken();
                    cleanupCancellation = cleanupToken.UnsafeRegister(static state =>
                        ((CancellationTokenSource)state!).Cancel(), io);
                    cleanupToken.ThrowIfCancellationRequested();
                }
                // STOP closes work admission before waiting behind an earlier response. It never joins
                // this control handler or the worker that issued the request.
                if (request is EvidenceStopControlRequest)
                {
                    stage = LinuxControlFailureStage.Stop;
                    await _sequence.StopAsync(CleanupToken()).ConfigureAwait(false);
                }
                // WAIT joins only an already owned STOP, outside response ordering. It never starts
                // containment itself or holds the reply gate while that original procedure is pending.
                else if (request is EvidenceWaitControlRequest)
                {
                    stage = LinuxControlFailureStage.WaitJoin;
#if EVIDENCE_PRIVATE_N16
                    await _acceptedWork.WaitAsync(_sequence, io.Token).ConfigureAwait(false);
#else
                    await _sequence.JoinStartedStopAsync().ConfigureAwait(false);
#endif
                }
#if EVIDENCE_PRIVATE_N16
                else if (request is EvidenceAcceptedWorkControlRequest)
                {
                    stage = LinuxControlFailureStage.ResponseWrite;
                    await HoldAcceptedWorkAsync(connection, io.Token).ConfigureAwait(false);
                }
#endif
                stage = LinuxControlFailureStage.ReplyGate;
                await _replyOrder.WaitAsync(io.Token).ConfigureAwait(false);
                heldReplyOrder = true;
                byte[] response;
                switch (request)
                {
                    case EvidenceReadyControlRequest:
                        stage = LinuxControlFailureStage.ReadyAuthorization;
                        _owner.RequireActive(io.Token);
                        // Connect/read above kept its Admission bound. Report the original job
                        // allowance to the authenticated worker without creating a new deadline.
                        io.Token.ThrowIfCancellationRequested();
                        io.CancelAfter(Timeout.InfiniteTimeSpan);
                        await connection.WritePreparationAsync((long)_owner.Remaining.TotalMilliseconds, io.Token).ConfigureAwait(false);
                        io.Token.ThrowIfCancellationRequested(); _owner.RequireActive(io.Token);
                        io.CancelAfter(TimeSpan.FromTicks(Math.Min(_owner.Remaining.Ticks,
                            TimeSpan.FromSeconds(_input.Request.AdmissionSeconds).Ticks)));
                        await connection.WriteAdmissionStartAsync(io.Token).ConfigureAwait(false);
                        stage = LinuxControlFailureStage.ReadyClaim;
                        claim = _sequence.ClaimReady();
#if EVIDENCE_PRIVATE_N11
                        ReadyStartedAt = TimeProvider.System.GetTimestamp();
#endif
                        stage = LinuxControlFailureStage.ReadyData;
                        response = _worker.CreateReadyData(io.Token).ReadyBytes;
#if OBSERVE_READY_DESCRIPTOR
                        readyDescriptorSha256 = _workspace.DescriptorSha256 ?? throw Rejected();
#if EVIDENCE_PRIVATE_N04 || EVIDENCE_PRIVATE_N07
                        // Retain the empty parent before READY delivery. Only N07 changes it.
                        AllocationCheckpoint = _workspace.CaptureAllocationCheckpoint(_owner, _accounts, io.Token);
#endif
#endif
                        break;
#if EVIDENCE_PRIVATE_N16
                    case EvidenceAcceptedWorkControlRequest:
#endif
                    case EvidenceStopControlRequest:
                        stage = LinuxControlFailureStage.CleanupBound;
                        RequireCleanupBound();
                        stage = LinuxControlFailureStage.ResponseData;
                        response = EvidenceCanonicalJson.Serialize(new { ok = true });
                        break;
                    case EvidenceWaitControlRequest:
                        stage = LinuxControlFailureStage.CleanupBound;
                        RequireCleanupBound();
                        stage = LinuxControlFailureStage.WaitClaim;
                        claim = _sequence.ClaimWait();
                        stage = LinuxControlFailureStage.ResponseData;
                        response = EvidenceCanonicalJson.Serialize(new { ok = true, owned_exit = claim.Positive });
                        break;
                    case EvidenceExitControlRequest:
                        stage = LinuxControlFailureStage.CleanupBound;
                        RequireCleanupBound();
                        stage = LinuxControlFailureStage.OwnerCheck;
                        _owner.RequireControlIdentity(io.Token);
                        stage = LinuxControlFailureStage.ExitClaim;
                        claim = _sequence.ClaimExit();
                        lock (_executionGate) _exitIntent.TrySetResult(); // Intent is not ACK or success.
                        stage = LinuxControlFailureStage.ListenerClose;
                        await _listener.CloseAcceptAdmissionAsync().ConfigureAwait(false);
                        RequireCleanupBound();
                        stage = LinuxControlFailureStage.ResponseData;
                        response = EvidenceCanonicalJson.Serialize(new { ok = true });
                        break;
                    default:
                        throw Rejected();
                }
                stage = LinuxControlFailureStage.ResponseWrite;
                await connection.WriteResponseAsync(response, io.Token).ConfigureAwait(false);
                stage = LinuxControlFailureStage.ConnectionRelease;
                await _listener.ReleaseAsync(connection).ConfigureAwait(false);
                released = true;
                stage = LinuxControlFailureStage.PostWriteCheck;
                if (isCleanupRequest) RequireCleanupBound();
                stage = LinuxControlFailureStage.OwnerCheck;
                _owner.RequireControlIdentity(io.Token);
                stage = LinuxControlFailureStage.PostWriteCheck;
                if (isCleanupRequest) RequireCleanupBound();
#if EVIDENCE_PRIVATE_N16
                _acceptedWork.CommitResponse(request.Operation);
#endif
                if (claim is not null)
                {
                    stage = LinuxControlFailureStage.ReplyCommit;
#if OBSERVE_READY_DESCRIPTOR
                    var committedReady = claim.Operation == EvidenceControlOperation.Ready;
                    if (committedReady && readyDescriptorSha256 is null) throw Rejected();
#endif
                    _sequence.CompleteWrite(claim, true);
#if EVIDENCE_PRIVATE_N11
                    if (claim.Operation == EvidenceControlOperation.Wait && claim.Positive) StallWaitCommitted = true;
#endif
#if OBSERVE_READY_DESCRIPTOR
                    if (committedReady
                        && Interlocked.CompareExchange(ref _committedReadyDescriptorSha256, readyDescriptorSha256, null) is not null)
                        throw Rejected();
#endif
                    committedExit = claim.Operation == EvidenceControlOperation.Exit;
                    claim = null;
#if EVIDENCE_PRIVATE_N08 || EVIDENCE_PRIVATE_N09
                    // The original READY handler owns the wait and the signal. No new timeout
                    // or unjoined task can outlive its existing request and worker deadline.
                    if (committedReady)
                    {
                        await _worker.WaitForWorkerPhaseAsync(io.Token).ConfigureAwait(false);
                        var identity = _worker.RequireWorker(io.Token);
                        var checkpoint = _workspace.CaptureAllocationCheckpoint(_owner, _accounts, io.Token);
                        AllocationSignal = LinuxAllocationCancellation.Send(_worker, identity, _owner, io.Token);
                        AllocationCheckpoint = checkpoint;
                    }
#elif EVIDENCE_PRIVATE_N13 || EVIDENCE_PRIVATE_N14
                    if (operation == EvidenceControlOperation.Ready)
                    {
                        await _worker.WaitForWorkerPhaseAsync(io.Token).ConfigureAwait(false);
                        _worker.ReportActivatedWorker(io.Token);
                    }
#endif
                }
            }
            catch (Exception error) when (Recoverable(error))
            {
                _failureRecorder.RecordHandlerFailure(stage, operation, error, claim,
                    stage == LinuxControlFailureStage.ListenerClose ? _listener.FirstFailure : null);
            }
            catch (Exception error)
            {
                _failureRecorder.RetainFatalJoin(error);
                throw;
            }
            finally
            {
                await _failureRecorder.ReleaseHandlerResourcesAsync(
                    released ? null : () => _listener.ReleaseAsync(connection),
                    heldReplyOrder ? _replyOrder : null, control, cleanupCancellation, operation,
                    currentStage => stage = currentStage).ConfigureAwait(false);
                stage = LinuxControlFailureStage.ExitCommit;
                if (committedExit)
                {
                    _exitCommitted.TrySetResult();
                }
            }
        }
        catch (Exception error) when (Recoverable(error))
        {
            _failures.Capture(stage, operation, error,
                stage == LinuxControlFailureStage.ListenerClose ? _listener.FirstFailure : null);
            throw;
        }
    }

#if EVIDENCE_PRIVATE_N16
    private async Task HoldAcceptedWorkAsync(LinuxControlConnection connection, CancellationToken token)
    {
        // Order acceptance after the READY commit, then release the reply gate before waiting
        // for the body. STOP and WAIT must be able to finish independently of this handler.
        Task body;
        await _replyOrder.WaitAsync(token).ConfigureAwait(false);
        try
        {
            lock (_owner.WorkAdmissionGate)
            {
                _owner.RequireActive(token);
                if (!_sequence.ReadyAcknowledged) throw Rejected();
                body = _acceptedWork.Begin(token);
            }
        }
        finally { _replyOrder.Release(); }

        try
        {
            await connection.WriteAcceptedAsync(token).ConfigureAwait(false);
            _owner.RequireControlIdentity(token);
            _acceptedWork.CommitAcceptance();
        }
        catch
        {
            _acceptedWork.Abort();
            try { await body.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            throw;
        }
        await body.ConfigureAwait(false);
    }

    private async Task<SupervisionControlJoinFacts> StopAcceptedWorkAsync(CancellationToken token)
    {
        await _acceptedWork.StopAsync(token).ConfigureAwait(false);
        return await StopEmptyDescendantsAsync(token).ConfigureAwait(false);
    }

    /// <summary>Reports the authenticated overlap only after the original server and handler drain.</summary>
    internal object CaptureAcceptedWork(CancellationToken token)
    {
        RequireSuccessfulCompletion(token);
        return _acceptedWork.Capture(_sequence);
    }
#endif

    private Task<SupervisionControlJoinFacts> StopEmptyDescendantsAsync(CancellationToken token)
    {
        _owner.RequireControlIdentity(token);
        if (!_ledger.IsWorkloadAdmissionClosed || _ledger.ActiveWorkloads != 0) throw Rejected();
        // This server has no descendant dispatch path or external workload registration API.
        // These are observations of the genuine empty descendant set, not worker exit assertions.
        return Task.FromResult(new SupervisionControlJoinFacts(true, true, true));
    }


    private CancellationToken CleanupToken()
    {
        _owner.BeginRootTeardown();
        return _owner.RootTeardownToken;
    }

    private void RequireCleanupBound()
    {
        var token = CleanupToken();
        token.ThrowIfCancellationRequested();
        _owner.RequireControlIdentity(default);
        token.ThrowIfCancellationRequested();
    }

    /// <summary>Records handler and drain failures and joins the original handler resource release.</summary>
    internal sealed class ControlFailureRecorder
    {
        private readonly LinuxControlFailureLatch _failures;
        private readonly SupervisionControlSequence _sequence;
        private int _connectionCloseFailed;
        private Exception? _fatalJoin;

        /// <summary>Uses the server's original first-failure latch and control sequence.</summary>
        internal ControlFailureRecorder(LinuxControlFailureLatch failures, SupervisionControlSequence sequence)
        {
            ArgumentNullException.ThrowIfNull(failures);
            ArgumentNullException.ThrowIfNull(sequence);
            _failures = failures;
            _sequence = sequence;
        }

        /// <summary>Whether any original connection failed to close. Such a failure blocks joined I/O and custody.</summary>
        internal bool ConnectionCloseFailed => Volatile.Read(ref _connectionCloseFailed) != 0;

        /// <summary>Preserves the listener's earlier fault only when its accept operation failed.</summary>
        internal void RecordRunLoopFailure(LinuxControlFailureStage stage, Exception error,
            Func<LinuxControlFailure?> listenerFailure)
        {
            var earlier = stage is LinuxControlFailureStage.Accept or LinuxControlFailureStage.AcceptJoin
                ? listenerFailure() : null;
            _failures.Capture(stage, null, error, earlier);
            _sequence.RecordFailure();
        }

        /// <summary>Closes admission on a failed interrupt while allowing all original I/O joins to run.</summary>
        internal void CancelAccepts(CancellationTokenSource accepts)
        {
            try { accepts.Cancel(); }
            catch (Exception error) when (Recoverable(error))
            {
                _failures.Capture(LinuxControlFailureStage.AcceptCancel, null, error);
                _sequence.RecordFailure();
            }
        }

        /// <summary>Fails the final server close if the reply gate cannot be disposed, preserving an earlier fatal join.</summary>
        internal void CloseReplyGate(IDisposable gate)
        {
            try { gate.Dispose(); }
            catch (Exception) when (_fatalJoin is not null) { ThrowIfFatalJoin(); }
            catch (Exception error) when (Recoverable(error))
            {
                _failures.Capture(LinuxControlFailureStage.ReplyGateClose, null, error);
                _sequence.RecordFailure();
                throw Rejected();
            }
        }

        /// <summary>Rejects a missing exit acknowledgement or unsettled ledger after all control joins.</summary>
        /// <remarks>Worker exit before the final write is a distinct diagnostic, never an acknowledgement.</remarks>
        internal void RequireCompletedProtocol(SupervisionWorkRegistry ledger, Task naturalExit, Task exitCommitted)
        {
            if (_sequence.ExitAcknowledged && ledger.IsSettled) return;
            _failures.Capture(naturalExit.IsCompleted && !exitCommitted.IsCompleted
                ? LinuxControlFailureStage.WorkerTerminalTaskCompleted : LinuxControlFailureStage.ProtocolIncomplete, null, null);
            throw Rejected();
        }

        /// <summary>Closes the control sequence after a handler failure and preserves the original diagnostic.</summary>
        /// <param name="stage">The fixed server stage active when the request failed.</param>
        /// <param name="operation">The parsed control operation, when available.</param>
        /// <param name="error">The original handler failure.</param>
        /// <param name="claim">The handler's pending reply, if it reserved one.</param>
        /// <param name="previousFailure">The listener's earlier observation when listener closure failed.</param>
        internal void RecordHandlerFailure(LinuxControlFailureStage stage, EvidenceControlOperation? operation,
            Exception error, SupervisionControlSequence.Reply? claim, LinuxControlFailure? previousFailure)
        {
            _failures.Capture(stage, operation, error, previousFailure);
            if (claim is not null)
            {
                try { _sequence.CompleteWrite(claim, false); }
                catch (EvidenceAdmissionException commitError)
                {
                    // A failed write consumes the claim. Keep the original handler fault as the first diagnostic.
                    _failures.Capture(LinuxControlFailureStage.HandlerFailureCommit, operation, commitError);
                }
            }

            _sequence.RecordFailure();
        }

        /// <summary>Joins any remaining connection release before returning the handler's other resources.</summary>
        /// <param name="releaseConnection">The listener's original release operation, if still owned.</param>
        /// <param name="heldReplyOrder">The original reply semaphore, when this handler holds it.</param>
        /// <param name="control">The handler's original registered control scope.</param>
        /// <param name="cleanupCancellation">The cleanup callback registration owned by the handler.</param>
        /// <param name="operation">The parsed control operation, when available.</param>
        /// <param name="atStage">Updates the handler's active diagnostic stage before each release.</param>
        /// <remarks>A failed connection close blocks custody. Return the control registration even after a
        /// process-level fault so the server's final control drain cannot wait on a departed handler.</remarks>
        internal async ValueTask ReleaseHandlerResourcesAsync(Func<Task>? releaseConnection, SemaphoreSlim? heldReplyOrder,
            SupervisionWorkRegistry.Control control, CancellationTokenRegistration cleanupCancellation,
            EvidenceControlOperation? operation, Action<LinuxControlFailureStage> atStage)
        {
            if (releaseConnection is not null)
            {
                atStage(LinuxControlFailureStage.ConnectionRelease);
                try { await releaseConnection().ConfigureAwait(false); }
                catch (Exception error)
                {
                    if (Recoverable(error)) _failures.Capture(LinuxControlFailureStage.ConnectionRelease, operation, error);
                    else RetainFatalJoin(error);
                    Interlocked.Exchange(ref _connectionCloseFailed, 1);
                    _sequence.RecordFailure();
                }
            }
            atStage(LinuxControlFailureStage.ReplyGateRelease);
            heldReplyOrder?.Release();
            atStage(LinuxControlFailureStage.ControlRelease);
            control.Dispose();
            atStage(LinuxControlFailureStage.CleanupRegistrationClose);
            cleanupCancellation.Dispose();
        }

        /// <summary>Retains a process-level handler or drain fault before subsequent resource releases can replace it.</summary>
        /// <remarks>Handlers can fail concurrently. Only the server drain propagates the first retained fault.</remarks>
        internal void RetainFatalJoin(Exception error) => Interlocked.CompareExchange(ref _fatalJoin, error, null);

        /// <summary>Propagates the first process-level join fault after the server drains every control.</summary>
        internal void ThrowIfFatalJoin()
        {
            if (_fatalJoin is not null) ExceptionDispatchInfo.Throw(_fatalJoin);
        }

        /// <summary>Awaits the supplied original operation and records a caught drain failure.</summary>
        /// <param name="join">The original synchronous or asynchronous operation, invoked inside failure capture.</param>
        /// <param name="stage">The fixed server stage active for this join.</param>
        /// <param name="previousFailure">An earlier listener observation, read only if this join fails.</param>
        /// <param name="expectedCancellation">The original signal lifetime token whose requested cancellation is expected.</param>
        /// <returns>True if the original operation joined or its original signal cancellation was expected.</returns>
        /// <remarks>The server drains serially. Call <see cref="ThrowIfFatalJoin"/> after the final control join,
        /// before publishing I/O completion. Process-level faults never enter the closed diagnostic.</remarks>
        internal async Task<bool> JoinAsync(Func<Task> join, LinuxControlFailureStage stage,
            Func<LinuxControlFailure?>? previousFailure = null, CancellationToken expectedCancellation = default)
        {
            try
            {
                await join().ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException) when (expectedCancellation.IsCancellationRequested)
            {
                return true;
            }
            catch (Exception error)
            {
                if (Recoverable(error)) _failures.Capture(stage, null, error, previousFailure?.Invoke());
                else RetainFatalJoin(error);
                _sequence.RecordFailure();
                return false;
            }
        }
    }

    private static EvidenceAdmissionException Rejected() =>
        new("ASEVD410", "The protected empty Observation control operation was rejected.");
}
