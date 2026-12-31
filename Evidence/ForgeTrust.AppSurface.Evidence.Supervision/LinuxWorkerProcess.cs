#if EVIDENCE_PRIVATE_N08 || EVIDENCE_PRIVATE_N09 || EVIDENCE_PRIVATE_N13 || EVIDENCE_PRIVATE_N14
#define OBSERVE_WORKER_PHASE
#endif

using System.Security.Cryptography;

using ForgeTrust.AppSurface.Evidence.Contracts;

namespace ForgeTrust.AppSurface.Evidence.Supervision;

/// <summary>Retains one actual same-image worker from pre-start acquisition through native/output settlement.</summary>
/// <remarks>
/// Only the private native factory can construct this holder. It binds the same authenticated owner,
/// retained launch input, accounts, workspace and listener by reference before claiming the owner's only
/// worker attempt. The whole startup is reserved before pipe/backend acquisition; the separate pending
/// unit coordinator owns ambiguous D-Bus acceptance. The original starting connection retains AddRef.
/// This worker is deliberately outside the producer workload ledger: a worker's stop/wait request cannot
/// join its own process. The control server must join its handlers before disposing this holder.
/// PhysicallySettled permits subsequent custody work after failure; it is not successful execution,
/// artifact custody, account deletion permission, worker admission or accepted consumer proof.
/// </remarks>
internal sealed partial class LinuxWorkerProcess : IAsyncDisposable
{
    private static readonly TimeSpan UnitPollInterval = TimeSpan.FromMilliseconds(25);
    private readonly object _gate = new();
    private readonly EvidenceProtectedLaunchInput _input;
    private readonly LinuxOwnerActivation _owner;
    private readonly LinuxRunAccounts _accounts;
    private readonly LinuxRunWorkspace _workspace;
    private readonly LinuxControlListener _listener;
    private readonly LinuxRunAccountSnapshot _accountData;
    private readonly SupervisionWorkerLifetime _lifetime = new();
    private readonly SupervisionSingleAttempt _serverCreation = new();
    private readonly SupervisionPendingStart _pending;
    private LinuxOutputPipes? _pipes;
    private LinuxSystemdBackend? _backend;
    private LinuxSystemdBackend? _observations;
    private LinuxProcessIdentity? _worker;
    private LinuxWorkerUnit? _recipe;
    private CancellationTokenSource? _jobDeadline;
    private CancellationTokenSource? _outputDeadline;
    private CancellationTokenSource? _cleanupDeadline;
    private readonly LinuxWorkerSettlement _settlement;
    private TaskCompletionSource? _dispose;
    private int _dispatchAttempted;
    private int _successfulStops;
    private bool _containmentUnavailable;

    private LinuxWorkerProcess(EvidenceProtectedLaunchInput input, LinuxOwnerActivation owner,
        LinuxRunAccounts accounts, LinuxRunWorkspace workspace, LinuxControlListener listener,
        LinuxRunAccountSnapshot accountData)
    {
        _input = input; _owner = owner; _accounts = accounts; _workspace = workspace;
        _listener = listener; _accountData = accountData;
        _settlement = new(_lifetime, workspace.Quarantine);
        _pending = new(LinuxUnitName.Create(LinuxUnitRole.Worker, owner.RunId));
    }

    /// <summary>Gets the generated unit name as data, not an ownership or exit receipt.</summary>
    internal LinuxUnitName Unit => _pending.Unit;
    /// <summary>Gets actual dispatch/group/monitor/pipe settlement, even if the run remains failed.</summary>
    /// <remarks>Accounts still require separate retained filesystem custody and strict cleanup.</remarks>
    internal bool PhysicallySettled => _settlement.PhysicallySettled;
    /// <summary>Gets the original output observations only after actual native and pump joins.</summary>
    internal SupervisionOutputReceipt? Output => _settlement.JoinedOutput;

    /// <summary>Claims a single holder using actual retained native owners, before startup or acquisition.</summary>
    internal static LinuxWorkerProcess Create(EvidenceProtectedLaunchInput input, LinuxOwnerActivation owner,
        LinuxRunAccounts accounts, LinuxRunWorkspace workspace, LinuxControlListener listener,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(input); ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(accounts); ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(listener);
        owner.ClaimWorkerCreation(input, token);
        accounts.RequireOwnedBy(owner, token);
        workspace.RequireOwnedBy(owner, accounts, token);
        listener.RequireOwnedBy(owner, accounts, workspace, token);
        var snapshot = new LinuxRunAccountSnapshot(accounts.WorkerUid, accounts.WorkerGid,
            accounts.SubjectUid, accounts.SubjectGid, accounts.ResultsGid);
        owner.RequireLaunchInput(input, token);
        var worker = new LinuxWorkerProcess(input, owner, accounts, workspace, listener, snapshot);
        accounts.RetainWorkerForCustody(worker, owner);
        return worker;
    }

    /// <summary>Checks exact native account/owner references for the account holder's pre-start retention gate.</summary>
    /// <remarks>This establishes no exit or custody and cannot release account retention.</remarks>
    internal void RequireAccountOwner(LinuxRunAccounts accounts, LinuxOwnerActivation owner)
    {
        if (!ReferenceEquals(accounts, _accounts) || !ReferenceEquals(owner, _owner))
            throw LinuxSystemdBackend.InvalidControl();
    }

    // Compare only the retained references. Each caller still checks its own task and native state.
    private bool HasOriginalOwners(EvidenceProtectedLaunchInput input, LinuxOwnerActivation owner,
        LinuxRunAccounts accounts, LinuxRunWorkspace workspace) =>
        ReferenceEquals(input, _input) && ReferenceEquals(owner, _owner)
        && ReferenceEquals(accounts, _accounts) && ReferenceEquals(workspace, _workspace);

    /// <summary>Requires the actual server's original input, owner, accounts, workspace and listener references.</summary>
    /// <remarks>Equal descriptor fields do not establish this native binding or allow another server to adopt the worker.</remarks>
    internal void RequireServerOwner(EvidenceProtectedLaunchInput input, LinuxOwnerActivation owner,
        LinuxRunAccounts accounts, LinuxRunWorkspace workspace, LinuxControlListener listener, CancellationToken token)
    {
        if (!HasOriginalOwners(input, owner, accounts, workspace)
            || !ReferenceEquals(listener, _listener)) throw LinuxSystemdBackend.InvalidControl();
        owner.RequireLaunchInput(input, token);
        accounts.RequireOwnedBy(owner, token);
        workspace.RequireOwnedBy(owner, accounts, token);
        listener.RequireOwnedBy(owner, accounts, workspace, token);
    }

    /// <summary>Claims this actual worker's one control-server holder before any server acquisition or policy read.</summary>
    /// <remarks>A failed attempt cannot adopt this generation again or replace its retained handler ownership.</remarks>
    internal void ClaimControlServer(EvidenceProtectedLaunchInput input, LinuxOwnerActivation owner,
        LinuxRunAccounts accounts, LinuxRunWorkspace workspace, LinuxControlListener listener, CancellationToken token)
    {
        RequireServerOwner(input, owner, accounts, workspace, listener, token);
        _serverCreation.Claim();
        RequireServerOwner(input, owner, accounts, workspace, listener, token);
    }

    /// <summary>Checks original native references and fresh selected cgroup emptiness after actual worker settlement.</summary>
    /// <remarks>
    /// Called only by native filesystem custody. A public settlement Boolean or unit metadata is insufficient;
    /// original startup/stop/monitor/output joins and irreversible pending-start closure must all exist.
    /// Failed execution remains failed, even when its retained paths can safely become root owned.
    /// </remarks>
    internal void RequireCustodyOwner(EvidenceProtectedLaunchInput input, LinuxOwnerActivation owner,
        LinuxRunAccounts accounts, LinuxRunWorkspace workspace, LinuxEmptyObservationControlServer server,
        CancellationToken token)
    {
        _ = RequireCustodyOwnerCore(input, owner, accounts, workspace, server, token);
    }

    private LinuxCgroupSample RequireCustodyOwnerCore(EvidenceProtectedLaunchInput input, LinuxOwnerActivation owner,
        LinuxRunAccounts accounts, LinuxRunWorkspace workspace, LinuxEmptyObservationControlServer server,
        CancellationToken token)
    {
        if (!HasOriginalOwners(input, owner, accounts, workspace))
            throw LinuxSystemdBackend.InvalidControl();
        server.RequireCustodyOwner(input, owner, accounts, workspace, this, token);
        owner.RequireControlIdentity(token);
        _settlement.RequireCustodyJoins(_pending.Snapshot);
        var group = LinuxCgroupProbe.Read(Unit, token);
        if (!LinuxAccountUtility.GroupEmpty(group)) throw LinuxSystemdBackend.InvalidControl();
        owner.RequireControlIdentity(token);
        input.Recheck(token);
        owner.RequireControlIdentity(token);
        return group;
    }

#if OBSERVE_WORKER_PHASE
    private Task<bool>? _workerPhase;

    /// <summary>Requires the on-time first phase frame from this worker's original stderr collector.</summary>
    /// <remarks>The READY handler owns this wait. A missing frame never triggers a signal.</remarks>
    internal async Task WaitForWorkerPhaseAsync(CancellationToken token)
    {
        var phase = _workerPhase ?? throw LinuxSystemdBackend.InvalidControl();
        if (!await phase.WaitAsync(token).ConfigureAwait(false))
            throw LinuxSystemdBackend.InvalidControl();
    }
#endif

#if EVIDENCE_PRIVATE_SLOT
    /// <summary>Copies detached negative-control kernel facts after the original worker, server, and output joins.</summary>
    /// <param name="input">Reference-equal original protected launch input.</param>
    /// <param name="owner">Original authenticated root owner.</param>
    /// <param name="accounts">Original retained account holder.</param>
    /// <param name="workspace">Original retained workspace.</param>
    /// <param name="server">Original control server with joined handlers and a committed READY write.</param>
    /// <param name="token">Original teardown token. This method creates no deadline or cancellation machinery.</param>
    /// <returns>Bounded copied data only. It grants no custody, admission, proof, or acceptance.</returns>
    /// <remarks>
    /// Uses the same original owner guard and fresh selected-cgroup read used by custody. The worker identity,
    /// normal terminal sample, joined output receipt, and READY descriptor all come from their retained owners.
    /// </remarks>
    internal LinuxNegativeKernelObservation CaptureNegativeObservation(EvidenceProtectedLaunchInput input,
        LinuxOwnerActivation owner, LinuxRunAccounts accounts, LinuxRunWorkspace workspace,
        LinuxEmptyObservationControlServer server, CancellationToken token)
    {
        var group = RequireCustodyOwnerCore(input, owner, accounts, workspace, server, token);
        var monitor = _settlement.Monitor;
        var terminal = _settlement.NaturalTerminal;
        var output = _settlement.JoinedOutput;
        if (_worker is null || monitor?.IsCompletedSuccessfully != true || terminal is null || output is null)
            throw LinuxSystemdBackend.InvalidControl();
        var readyDescriptorSha256 = server.RequireCommittedReadyDescriptor(input, owner, accounts, workspace, this, token);
        return LinuxNegativeKernelObservation.CreateDetached(owner.RunId, _worker.SampledFacts,
            terminal, group, output, readyDescriptorSha256, token);
    }
#endif

    /// <summary>Reserves the entire one-attempt startup before any native pipe, connection or unit start.</summary>
    /// <remarks>
    /// Registers both pumps before dispatch, captures actual running unit and kernel identity, then seals
    /// the descriptor before the server may authenticate ready. A failed/canceled startup must still be
    /// joined through StopAndJoinAsync; never delete accounts or retry this generation after rejection.
    /// </remarks>
    internal Task StartAsync(CancellationToken token) => _lifetime.StartAsync(StartCoreAsync, token);

    /// <summary>Gets the actual captured worker for the listener, only while this startup remains usable.</summary>
    internal LinuxProcessIdentity RequireWorker(CancellationToken token)
    {
        RequireActive(token);
        if (!_lifetime.StartJoined || _lifetime.IsClosed || _lifetime.Failed || _worker is null)
            throw LinuxSystemdBackend.InvalidControl();
        _worker.Recheck(token);
        RequireActive(token);
        return _worker;
    }

    /// <summary>Builds fresh ready allowance data after all actual startup bindings and descriptor sealing.</summary>
    /// <remarks>The fixed standalone descriptor remains unchanged; the ready remainder never reuses a stale startup sample.</remarks>
    internal EvidenceWorkerDescriptorData CreateReadyData(CancellationToken token)
    {
        var worker = RequireWorker(token);
        var data = Descriptor(worker, _owner.Remaining);
        if (!_workspace.DescriptorWritten || Convert.ToHexStringLower(SHA256.HashData(data.DescriptorBytes))
            != _workspace.DescriptorSha256) throw LinuxSystemdBackend.InvalidControl();
        RequireActive(token);
        worker.Recheck(token);
        return data;
    }

    /// <summary>Joins the original native exit monitor; no caller timeout wrapper detaches it.</summary>
    /// <remarks>
    /// Call after startup. For cancellation use StopAndJoinAsync, which cancels and joins this exact
    /// monitor. Returned service metadata alone is not physical exit; group/pump joins remain required.
    /// This API belongs to the server owner, never the worker's own stop/wait control handler.
    /// </remarks>
    internal Task<LinuxUnitProperties> WaitForExitAsync()
    {
        lock (_gate) return _settlement.RequireMonitor();
    }

    /// <summary>Closes startup and shares pending containment, full startup join, group and pump finalization.</summary>
    /// <remarks>
    /// Uses one cumulative cleanup allowance bounded by the unchanged original owner/job deadline.
    /// A failed stop/start still attempts finalization. Physical joins never become successful execution
    /// merely because a stop reply or main PID zero was observed. The listener stays owned by the server
    /// until its handlers join; disposal subsequently closes every retained connection before proc FDs.
    /// </remarks>
    internal Task StopAndJoinAsync()
    {
        return _lifetime.StopAsync(ContainAsync, FinalizeAsync);
    }

    /// <summary>Requires natural zero-status exit, successful original startup/cleanup/output and a live cleanup bound.</summary>
    /// <remarks>A force-stopped worker, nonzero exit, incomplete output or sticky earlier failure cannot pass this guard.</remarks>
    internal void RequireSuccessfulCompletion()
    {
        _settlement.RequireSuccessfulExit();
        _owner.RequireCleanup(default);
    }

    /// <summary>Requires the original natural zero exit and successful joined output as one success fact.</summary>
    /// <remarks>This data predicate grants no worker, owner, settlement, or custody authority by itself.</remarks>
    internal static bool HasSuccessfulTerminalAndOutput(LinuxUnitProperties? naturalTerminal,
        SupervisionOutputReceipt? output) =>
        naturalTerminal is { ExecMainCode: 1, ExecMainStatus: 0 } && output is { Successful: true };

    /// <summary>Shares actual worker settlement and listener/identity disposal; no paths or accounts are deleted.</summary>
    /// <remarks>The root server must first join all handler tasks; retained connection closes cannot substitute for handler joins.</remarks>
    public ValueTask DisposeAsync()
    {
        TaskCompletionSource completion;
        lock (_gate)
        {
            if (_dispose is not null) return new(_dispose.Task);
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _dispose = completion;
        }
        _ = DisposeCoreAsync(completion);
        return new(completion.Task);
    }

#if EVIDENCE_PRIVATE_N10 || EVIDENCE_PRIVATE_N15
    // A private start hold still owns the original bus connection. The caller disposes
    // this temporary identity without publishing it as the started worker.
    private async Task<LinuxProcessIdentity> CapturePendingLeaderAsync(CancellationToken token)
    {
        var running = await WaitForRunningMainAsync(_recipe!, ct => _backend!.ReadUnitAsync(Unit, ct),
            RequireOutputNotFailed, token).ConfigureAwait(false);
        return LinuxProcessIdentity.CaptureWorker(running.MainPid, _accountData.WorkerUid,
            _accountData.WorkerGid, Unit, token);
    }
#endif

    private async Task StartCoreAsync(CancellationToken token)
    {
        try
        {
            RequireActive(token);
            _jobDeadline = CancellationTokenSource.CreateLinkedTokenSource(token, _owner.TeardownCancellation);
            _jobDeadline.CancelAfter(_owner.Remaining);
            // Startup/monitor cancellation is independent from output draining. Stop must not invent EOF.
            _outputDeadline = CancellationTokenSource.CreateLinkedTokenSource(_owner.TeardownCancellation);
            _outputDeadline.CancelAfter(_owner.Remaining);
            _pipes = LinuxOutputPipes.Create();
#if EVIDENCE_PRIVATE_N08 || EVIDENCE_PRIVATE_N09
            _workerPhase = _pipes.ObserveWorkerPhase(LinuxAllocationCancellation.PhaseFrame(LinuxRunWorkspace.SlotCase));
#elif EVIDENCE_PRIVATE_N13 || EVIDENCE_PRIVATE_N14
            _workerPhase = _pipes.ObserveWorkerPhase(System.Text.Encoding.ASCII.GetBytes(ActivatedFrame));
#elif EVIDENCE_PRIVATE_N12
            _pipes.ObserveDescendant();
#endif
            _ = _pipes.BeginCollectAsync(_outputDeadline.Token);
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(_jobDeadline.Token);
            startup.CancelAfter(TimeSpan.FromTicks(Math.Min(_owner.Remaining.Ticks,
                TimeSpan.FromSeconds(_input.Request.StartSeconds).Ticks)));
            _backend = await LinuxSystemdBackend.ConnectAsync(startup.Token).ConfigureAwait(false);
            RequireActive(startup.Token);
            var request = _input.Request;
            _recipe = LinuxWorkerUnit.Create(
                worker: Unit,
                owner: _owner.Unit,
                runtimeHost: request.RuntimeHost,
                managedEntry: request.EntryPath,
                workerUid: _accountData.WorkerUid,
                workerGid: _accountData.WorkerGid,
                controlSocket: _workspace.ControlSocket,
                toolRoot: request.ToolRoot,
                preparedSubjectRoot: request.SubjectRoot,
                outputParent: _workspace.OutputParent,
                deniedSubjectResults: _workspace.RawResultsRoot,
                remainingJobAllowance: _owner.Remaining,
                stopping: TimeSpan.FromSeconds(request.StoppingSeconds),
                stdout: _pipes.StandardOutput,
                stderr: _pipes.StandardError);
            try
            {
                await _pending.StartAsync(ct =>
                {
                    RequireActive(ct);
                    Interlocked.Exchange(ref _dispatchAttempted, 1); // Before ambiguous OS I/O.
#if EVIDENCE_PRIVATE_N10
                    return HoldStartReplyAsync(_backend.StartWorkerAsync(_recipe, ct), ct);
#elif EVIDENCE_PRIVATE_N15
                    return HoldPendingOwnerStartAsync(_backend.StartWorkerAsync(_recipe, ct), ct);
#else
                    return _backend.StartWorkerAsync(_recipe, ct);
#endif
                }, startup.Token).ConfigureAwait(false);
            }
            finally { _pipes.CloseWriteCopies(); } // The original FD-transfer/start task is joined.
            // Observation cancellation may abort its bus connection. Keep it separate from the
            // original starting connection, whose AddRef must survive through final settlement.
            _observations = await LinuxSystemdBackend.ConnectAsync(startup.Token).ConfigureAwait(false);
            var running = await WaitForRunningMainAsync(_recipe, ct =>
            {
                RequireActive(ct);
                return _observations.ReadUnitAsync(Unit, ct);
            }, RequireOutputNotFailed, startup.Token).ConfigureAwait(false);
            _worker = LinuxProcessIdentity.CaptureWorker(running.MainPid, _accountData.WorkerUid,
                _accountData.WorkerGid, Unit, startup.Token);
            RequireActive(startup.Token);
            _workspace.WriteDescriptor(Descriptor(_worker, _owner.Remaining).DescriptorBytes, startup.Token);
            _worker.Recheck(startup.Token);
            RequireActive(startup.Token);
            var dispatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate)
            {
                if (_lifetime.IsClosed) throw LinuxSystemdBackend.InvalidControl();
                // The entire startup remains reserved until this original async task is retained.
                // There is no separate result TCS that could publish before the monitor really joins.
                _settlement.StartExitMonitor(dispatch.Task, ObserveNaturalExitAsync,
                    _owner.RequireControlIdentity, _jobDeadline.Token);
            }
            dispatch.TrySetResult(); // Native monitor work dispatches only outside the ownership lock.
        }
        catch { _settlement.Fail(); throw; }
    }

    private Task<LinuxUnitProperties> ObserveNaturalExitAsync(CancellationToken token) =>
        WaitForNaturalTerminalAsync(_recipe!, _worker!.Pid, ct =>
        {
            // The worker may exit naturally: owner/input remain live, proc liveness is not demanded here.
            _owner.RequireCleanupLaunchInput(_input, ct);
            RequireOutputNotFailed();
            return _observations!.ReadUnitAsync(Unit, ct);
        }, token);

    /// <summary>Waits for a matching running unit and rejects a terminal result before worker capture.</summary>
    /// <param name="recipe">The selected worker's expected unit policy.</param>
    /// <param name="readUnit">Reads the originally selected unit under the caller's existing owner checks.</param>
    /// <param name="requireOutput">Checks the original output while startup is pending.</param>
    /// <param name="token">The original startup token used for each read and delay.</param>
    /// <returns>The first matching running sample, before the caller captures the actual process identity.</returns>
    internal static async Task<LinuxUnitProperties> WaitForRunningMainAsync(LinuxWorkerUnit recipe,
        Func<CancellationToken, Task<LinuxUnitProperties>> readUnit, Action requireOutput, CancellationToken token)
    {
        while (true)
        {
            var facts = await readUnit(token).ConfigureAwait(false);
            var state = recipe.ClassifyStartup(facts);
            if (state == LinuxWorkerStartupState.Running) return facts;
            if (state == LinuxWorkerStartupState.Terminal) throw LinuxSystemdBackend.InvalidControl();
            requireOutput();
            await Task.Delay(UnitPollInterval, token).ConfigureAwait(false);
        }
    }

    /// <summary>Waits for the original main PID's natural terminal sample.</summary>
    /// <param name="recipe">The original worker's exact unit policy.</param>
    /// <param name="workerPid">The already retained main PID that every usable sample must match.</param>
    /// <param name="readUnit">Reads the original unit after owner, input and output checks.</param>
    /// <param name="token">The original monitor token used for each read and delay.</param>
    /// <returns>The matching terminal sample, which the caller still binds to its current owner.</returns>
    /// <remarks>A mixed zero-main, normal-exit sample is reread after the unit poll interval because the two
    /// systemd property interfaces may straddle the same exit. Control I/O separately rechecks the actual live
    /// process. Output, group and custody joins remain separate.</remarks>
    internal static async Task<LinuxUnitProperties> WaitForNaturalTerminalAsync(LinuxWorkerUnit recipe, uint workerPid,
        Func<CancellationToken, Task<LinuxUnitProperties>> readUnit, CancellationToken token)
    {
        while (true)
        {
            var facts = await readUnit(token).ConfigureAwait(false);
            if (recipe.HasFinished(facts))
            {
                if (facts.ExecMainPid != workerPid) throw LinuxSystemdBackend.InvalidControl();
                return facts;
            }
            var runningMain = recipe.HasRunningMain(facts);
            if (runningMain && facts.MainPid == workerPid)
            {
                await Task.Delay(UnitPollInterval, token).ConfigureAwait(false);
                continue;
            }
            if (facts.MainPid != 0 || facts.ExecMainPid != workerPid || facts.ExecMainCode != 1)
                throw LinuxSystemdBackend.InvalidControl();
            await Task.Delay(UnitPollInterval, token).ConfigureAwait(false);
        }
    }

    private async Task ContainAsync()
    {
        var (deadline, teardownStarted) = OpenContainmentDeadline(() =>
        {
            _owner.BeginRootTeardown();
            return _owner.RootTeardownToken;
        });
        _cleanupDeadline = deadline;
        if (!teardownStarted)
        {
            _containmentUnavailable = true;
            _settlement.Fail();
        }
#if EVIDENCE_PRIVATE_N10
        await _pending.StopAsync(StopPendingUnitAsync, deadline.Token).ConfigureAwait(false);
#else
        await _pending.StopAsync(StopSelectedUnitAsync, deadline.Token).ConfigureAwait(false);
#endif
    }

    /// <summary>Links containment to the original owner teardown or returns an already-cancelled deadline.</summary>
    /// <param name="beginTeardown">Begins the original owner's teardown and returns its token.</param>
    /// <returns>The owned deadline and whether it could be linked to the existing owner.</returns>
    /// <remarks>Even with a cancelled deadline the caller still joins its reserved start. No allowance is renewed.</remarks>
    internal static (CancellationTokenSource Deadline, bool TeardownStarted) OpenContainmentDeadline(Func<CancellationToken> beginTeardown)
    {
        try { return (CancellationTokenSource.CreateLinkedTokenSource(beginTeardown()), true); }
        catch
        {
            var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            return (cancelled, false);
        }
    }

    private async Task StopSelectedUnitAsync(CancellationToken token)
    {
        if (Volatile.Read(ref _dispatchAttempted) == 0) return;
        _owner.RequireCleanup(token);
        using var stopDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        stopDeadline.CancelAfter(TimeSpan.FromTicks(Math.Min(_owner.CleanupRemaining.Ticks,
            TimeSpan.FromSeconds(_input.Request.StoppingSeconds).Ticks)));
        using (var stop = await LinuxSystemdBackend.ConnectAsync(stopDeadline.Token).ConfigureAwait(false))
        {
            await stop.StopUnitAsync(Unit, stopDeadline.Token).ConfigureAwait(false);
            _owner.RequireCleanup(stopDeadline.Token);
        }
        Interlocked.Increment(ref _successfulStops);
    }

    private async Task FinalizeAsync()
    {
        // The reserved startup has joined. Only a dispatched worker has a unit to observe.
        var reader = Volatile.Read(ref _dispatchAttempted) != 0
            ? new RetainedUnitReader(_backend!, _recipe!, _owner.RequireCleanup,
                static async ct => await LinuxSystemdBackend.ConnectAsync(ct).ConfigureAwait(false))
            : null;
        bool settled;
        try
        {
            settled = await FinalizeWorkerResourcesAsync(
                dispatched: reader is not null,
                waitForStoppedUnitAndGroup: WaitForStoppedUnitAndGroup,
                monitor: _settlement.Monitor,
                finalizeOutput: _pipes is { } pipes ? () => pipes.FinalizeWorkerOutputAsync(_settlement.ObserveOutput) : null,
                latchExecutionFailure: _settlement.Fail,
                disposeObservations: () => _observations?.Dispose(),
                sampleFinalState: SampleFinalStateAsync,
                backend: _backend,
                checkAfterBackendClose: CheckAfterBackendClose).ConfigureAwait(false);
        }
        finally
        {
            try { reader?.Dispose(); }
            catch { _settlement.Fail(); throw; }
        }
        _settlement.FinishJoins(settled);

        Task WaitForStoppedUnitAndGroup() =>
            WaitForStoppedUnitAndGroupAsync(_recipe!, _worker?.Pid, reader!.ReadAsync,
                ct => LinuxCgroupProbe.Read(Unit, ct), _cleanupDeadline!.Token, allowPreSpawnFailure: StopsJoined());

        async Task<(bool UnitJoined, bool GroupJoined)> SampleFinalStateAsync()
        {
            _owner.RequireCleanup(default);
            if (reader is null) return (true, true);
            // Keep the authenticated unit reference through the final terminal and cgroup observations.
            var stopped = await reader.ReadAsync(_cleanupDeadline!.Token).ConfigureAwait(false);
            var unitJoined = IsStoppedOriginalMain(_recipe!, stopped, _worker?.Pid, StopsJoined());
            var finalGroup = LinuxCgroupProbe.Read(Unit, _cleanupDeadline!.Token);
            var groupJoined = LinuxAccountUtility.GroupEmpty(finalGroup);
#if EVIDENCE_PRIVATE_SHUTDOWN
            if (unitJoined && groupJoined) _joinedUnit = stopped;
#endif
            return (unitJoined, groupJoined);
        }

        bool CheckAfterBackendClose()
        {
            var pendingSettled = reader is null ? _pending.Snapshot.IsSettled : StopsJoined();
            _owner.RequireCleanup(default);
            return pendingSettled;
        }

        bool StopsJoined() => HasJoinedWorkerProcedures(_pending.Snapshot,
            Volatile.Read(ref _successfulStops), _containmentUnavailable);
    }

    /// <summary>Retains one authenticated worker reference across sequential cleanup observations.</summary>
    /// <remarks>
    /// Borrows the starting connection. If it closes and loses its reference, authenticate the same
    /// unit once and own that replacement until after final sampling. A failed recovery stays rejected.
    /// </remarks>
    /// <param name="original">Borrowed starting connection. Its owner remains responsible for disposal.</param>
    /// <param name="recipe">The worker selected at dispatch, including its original owner and command.</param>
    /// <param name="requireCleanup">Checks the live owner and the original cleanup budget.</param>
    /// <param name="connect">Opens a separately authenticated connection only after loss of the original.</param>
    internal sealed class RetainedUnitReader(IWorkerUnitConnection original, LinuxWorkerUnit recipe,
        Action<CancellationToken> requireCleanup, Func<CancellationToken, Task<IWorkerUnitConnection>> connect) : IDisposable
    {
        private IWorkerUnitConnection? _recovery;
        private bool _recoveryRejected;

        /// <summary>Reads the selected worker and requires job data under the original cleanup deadline.</summary>
        internal async Task<LinuxUnitProperties> ReadAsync(CancellationToken token)
        {
            requireCleanup(token);
            if (_recoveryRejected) throw LinuxSystemdBackend.InvalidControl();
            if (_recovery is null && !original.IsClosed)
            {
                try { return RequireJobData(await original.ReadUnitAsync(recipe.Unit, token).ConfigureAwait(false)); }
                catch (Exception error) when (SupervisionCleanup.Recoverable(error)
                    && !token.IsCancellationRequested && original.IsClosed)
                {
                    // The read lost the starting connection. Only a verified replacement may retry it.
                }
            }
            if (_recovery is null)
            {
                if (original.FirstStartFailure?.DBusCategory is not null
                    and not LinuxSystemdStartError.NoReply) throw LinuxSystemdBackend.InvalidControl();
                try
                {
                    _recovery = await connect(token).ConfigureAwait(false);
                    await _recovery.ReferenceWorkerAsync(recipe, token).ConfigureAwait(false);
                }
                catch
                {
                    _recoveryRejected = true;
                    throw;
                }
            }
            requireCleanup(token);
            return RequireJobData(await _recovery.ReadUnitAsync(recipe.Unit, token).ConfigureAwait(false));
        }

        private static LinuxUnitProperties RequireJobData(LinuxUnitProperties facts)
        {
            if (facts.JobId is null || facts.JobPath is null) throw LinuxSystemdBackend.InvalidControl();
            return facts;
        }

        /// <summary>Closes only the replacement connection, even when authentication failed.</summary>
        public void Dispose() => _recovery?.Dispose();
    }

    /// <summary>Checks the original task joins and both successful stops, including after a failed start.</summary>
    /// <remarks>This is procedure bookkeeping only. Unit, job, group, output and owner checks remain required.</remarks>
    internal static bool HasJoinedWorkerProcedures(SupervisionPendingStartSnapshot pending, int successfulStops,
        bool containmentUnavailable) => !containmentUnavailable && successfulStops == 2
        && pending.ReservedStartAndStopJoined
        && (pending.FirstFailure is SupervisionPendingStartFailure.None or SupervisionPendingStartFailure.StartFailed
            or SupervisionPendingStartFailure.StartCancelled);

    /// <summary>Coordinates worker joins and final checks without creating owner, admission or custody authority.</summary>
    /// <param name="dispatched">Whether a start request may have reached the selected worker unit.</param>
    /// <param name="waitForStoppedUnitAndGroup">Joins the selected unit and its group after dispatch.</param>
    /// <param name="monitor">The original worker exit monitor.</param>
    /// <param name="finalizeOutput">Joins and closes both original output pumps.</param>
    /// <param name="latchExecutionFailure">Latches monitor/output failure without converting it into incomplete pipe closure.</param>
    /// <param name="disposeObservations">Closes the original observation backend.</param>
    /// <param name="sampleFinalState">Reads the final authenticated unit and group state.</param>
    /// <param name="backend">The original backend, retained through final sampling.</param>
    /// <param name="checkAfterBackendClose">Checks pending-start settlement and the original owner after backend close.</param>
    /// <returns>True only when physical joins, closes and final checks complete successfully.</returns>
    /// <remarks>Output failure is latched separately from pipe closure. This result grants no owner, worker, admission or custody capability.</remarks>
    internal static async Task<bool> FinalizeWorkerResourcesAsync(bool dispatched,
        Func<Task> waitForStoppedUnitAndGroup, Task? monitor,
        Func<Task<(bool Closed, bool Failed)>>? finalizeOutput, Action latchExecutionFailure, Action disposeObservations,
        Func<Task<(bool UnitJoined, bool GroupJoined)>> sampleFinalState, IDisposable? backend,
        Func<bool> checkAfterBackendClose)
    {
        var failed = false;
        var groupJoined = !dispatched;
        var unitJoined = groupJoined;
        if (!groupJoined)
        {
            try
            {
                await waitForStoppedUnitAndGroup().ConfigureAwait(false);
                groupJoined = true;
                unitJoined = true;
            }
            catch { failed = true; }
        }

        var (pipesClosed, outputFailed) = await JoinMonitorAndCloseOutputAsync(monitor, finalizeOutput).ConfigureAwait(false);
        if (outputFailed)
        {
            try { latchExecutionFailure(); }
            catch { failed = true; }
        }
        try { disposeObservations(); }
        catch { failed = true; unitJoined = false; }

        async Task SampleAndCaptureFinalStateAsync()
        {
            var finalState = await sampleFinalState().ConfigureAwait(false);
            unitJoined &= finalState.UnitJoined;
            groupJoined &= finalState.GroupJoined;
        }

        return await TryFinishWorkerObservationAsync(SampleAndCaptureFinalStateAsync, backend,
            () =>
            {
                var pendingAndOwnerValid = checkAfterBackendClose();
                return !failed && unitJoined && groupJoined && pipesClosed && pendingAndOwnerValid;
            }).ConfigureAwait(false);
    }

    /// <summary>Waits for matching stopped-unit metadata and an empty, unfrozen group.</summary>
    /// <param name="recipe">The originally selected worker unit and policy.</param>
    /// <param name="workerPid">The retained main PID, if startup reached identity capture.</param>
    /// <param name="readUnit">
    /// Checks cleanup ownership and reads the same unit through the original connection or a replacement
    /// authenticated for that unit after the original closes.
    /// </param>
    /// <param name="readGroup">Reads the actual selected group only after the unit sample matches.</param>
    /// <param name="token">The original cleanup token used for reads and delays.</param>
    /// <param name="allowPreSpawnFailure">Whether the original start and both successful stops joined.</param>
    /// <remarks>The caller still joins the monitor and output and performs its final post-pump inspection.</remarks>
    internal static async Task WaitForStoppedUnitAndGroupAsync(LinuxWorkerUnit recipe, uint? workerPid,
        Func<CancellationToken, Task<LinuxUnitProperties>> readUnit, Func<CancellationToken, LinuxCgroupSample> readGroup,
        CancellationToken token, bool allowPreSpawnFailure = false)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var stopped = await readUnit(token).ConfigureAwait(false);
            if (IsStoppedOriginalMain(recipe, stopped, workerPid, allowPreSpawnFailure))
            {
                token.ThrowIfCancellationRequested();
                if (LinuxAccountUtility.GroupEmpty(readGroup(token)))
                {
                    token.ThrowIfCancellationRequested();
                    return;
                }
            }
            await Task.Delay(UnitPollInterval, token).ConfigureAwait(false);
        }
    }

    private static bool IsStoppedOriginalMain(LinuxWorkerUnit recipe, LinuxUnitProperties stopped, uint? workerPid,
        bool allowPreSpawnFailure)
    {
        if (stopped.JobId is not null && (stopped.JobId != 0 || stopped.JobPath != "/")) return false;
        if (workerPid is null && allowPreSpawnFailure && recipe.HasPreSpawnFailure(stopped)) return true;
        return recipe.HasStopped(stopped) && (workerPid is null || stopped.ExecMainPid == workerPid);
    }

    /// <summary>Joins the original worker monitor before finalizing both original output streams.</summary>
    /// <param name="monitor">The original terminal monitor, when started.</param>
    /// <param name="finalizeOutput">Joins the original pumps and closes their handles, when allocated.</param>
    /// <returns>The joined output closure and any separately latched monitor or output failure.</returns>
    internal static async Task<(bool PipesClosed, bool Failed)> JoinMonitorAndCloseOutputAsync(Task? monitor,
        Func<Task<(bool Closed, bool Failed)>>? finalizeOutput)
    {
        var monitorFailed = false;
        if (monitor is not null)
        {
            try { await monitor.ConfigureAwait(false); }
            catch { monitorFailed = true; }
        }
        if (finalizeOutput is null) return (true, monitorFailed);
        var output = await finalizeOutput().ConfigureAwait(false);
        return (output.Closed, monitorFailed || output.Failed);
    }

    /// <summary>Completes the final observations, closes the original backend, then checks the owner's final state.</summary>
    /// <param name="sampleFinalState">The final authenticated terminal and cgroup observations.</param>
    /// <param name="backend">The original backend, retained through sampling and closed even if sampling fails.</param>
    /// <param name="checkAfterClose">The caller's final join, owner and deadline checks.</param>
    /// <returns>Whether sampling, closure and the caller's checks all succeeded.</returns>
    internal static async Task<bool> TryFinishWorkerObservationAsync(Func<Task> sampleFinalState, IDisposable? backend,
        Func<bool> checkAfterClose)
    {
        try
        {
            try { await sampleFinalState().ConfigureAwait(false); }
            finally { backend?.Dispose(); }
            return checkAfterClose();
        }
        catch { return false; }
    }

    private async Task DisposeCoreAsync(TaskCompletionSource completion)
    {
        var closed = await CloseOwnedResourcesAsync(StopAndJoinAsync, _listener,
            () => _worker?.Dispose(), () => [_jobDeadline, _outputDeadline, _cleanupDeadline]).ConfigureAwait(false);
        _settlement.CompleteDisposal(closed, completion);
    }

    /// <summary>Joins the original stop and attempts every retained resource close in ownership order.</summary>
    /// <param name="stopAndJoin">The original worker lifetime stop and finalization.</param>
    /// <param name="listener">The original listener whose close follows the stop join.</param>
    /// <param name="closeIdentity">Closes the process identity retained after the listener closes.</param>
    /// <param name="getDeadlines">Reads the retained deadline sources after the identity close attempt.</param>
    /// <returns>True only when every step succeeds. The caller still owns quarantine and terminal publication.</returns>
    /// <remarks>Startup and finalization can publish retained resources. Read them after the original joins.</remarks>
    internal static async Task<bool> CloseOwnedResourcesAsync(Func<Task> stopAndJoin, IAsyncDisposable listener,
        Action closeIdentity, Func<CancellationTokenSource?[]> getDeadlines)
    {
        var failed = false;
        try { await stopAndJoin().ConfigureAwait(false); }
        catch { failed = true; }
        try { await listener.DisposeAsync().ConfigureAwait(false); }
        catch { failed = true; }
        try { closeIdentity(); }
        catch { failed = true; }
        foreach (var source in getDeadlines())
        {
            try { source?.Dispose(); }
            catch { failed = true; }
        }
        return !failed;
    }

    private EvidenceWorkerDescriptorData Descriptor(LinuxProcessIdentity worker, TimeSpan remaining) =>
        EvidenceWorkerDescriptorData.Create(_input.Request, _owner.RunId, checked((int)worker.Pid),
            Environment.ProcessId, _accountData, _workspace.Layout, _workspace.OutputParentIdentity,
            _input.EntrySha256, _input.PolicySha256, remaining);

    private void RequireActive(CancellationToken token)
    {
        _settlement.RequireActive();
        _owner.RequireLaunchInput(_input, token);
        _accounts.RequireOwnedBy(_owner, token);
        _workspace.RequireOwnedBy(_owner, _accounts, token);
        _listener.RequireOwnedBy(_owner, _accounts, _workspace, token);
        _owner.RequireActive(token);
    }

    private void RequireOutputNotFailed()
    {
        RequireCollectorTaskNotFailed(_pipes!.JoinAsync());
    }

    /// <summary>Rejects an already-failed original collector without detaching or waiting on its task.</summary>
    internal static void RequireCollectorTaskNotFailed(Task<SupervisionOutputReceipt> collected)
    {
        if (collected.IsCompleted && (!collected.IsCompletedSuccessfully || !collected.Result.Successful))
            throw LinuxSystemdBackend.InvalidControl();
    }
}
