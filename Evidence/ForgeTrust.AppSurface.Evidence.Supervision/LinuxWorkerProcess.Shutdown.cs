#if EVIDENCE_PRIVATE_SHUTDOWN
#if EVIDENCE_PRIVATE_SLOT || (EVIDENCE_PRIVATE_N10 && (EVIDENCE_PRIVATE_N11 || EVIDENCE_PRIVATE_N12 || EVIDENCE_PRIVATE_N16)) || (EVIDENCE_PRIVATE_N11 && (EVIDENCE_PRIVATE_N12 || EVIDENCE_PRIVATE_N16)) || (EVIDENCE_PRIVATE_N12 && EVIDENCE_PRIVATE_N16)
#error A private shutdown image must select exactly one case.
#endif
using System.Text.Json;

namespace ForgeTrust.AppSurface.Evidence.Supervision;

/// <summary>Compile-selected observations over the original worker, output pumps and retained unit.</summary>
internal sealed partial class LinuxWorkerProcess
{
    private LinuxUnitProperties? _joinedUnit;

    // Only the selected case constructs the anonymous JSON details. No caller supplies these facts.
    private sealed record ShutdownObservation(
        string Control, LinuxProcessSample Leader, string? DescriptorSha256, object Details);

#if EVIDENCE_PRIVATE_N10
    private readonly TaskCompletionSource _pendingReply = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _firstStop = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private LinuxProcessSample? _pendingLeader;
    private string? _lateReply;

    /// <summary>Stops a real pending worker before the original start can publish its reply.</summary>
    /// <remarks>The pending coordinator retains the start and both stops. The original failure must escape.</remarks>
    internal async Task CancelPendingStartAsync(CancellationToken token)
    {
        var start = StartAsync(token);
        if (await Task.WhenAny(start, _pendingReply.Task).ConfigureAwait(false) == _pendingReply.Task)
        {
            var stop = StopAndJoinAsync();
            // The lifetime rejects the stop as well when the original startup was cancelled.
            // Observe both tasks and preserve the startup cancellation as the first failure.
            try { await Task.WhenAll(start, stop).ConfigureAwait(false); }
            catch when (start.IsCanceled && stop.IsFaulted) { await start.ConfigureAwait(false); }
        }
        await start.ConfigureAwait(false);
        throw LinuxSystemdBackend.InvalidControl();
    }

    private async Task<string> HoldStartReplyAsync(Task<string> dispatched, CancellationToken token)
    {
        var reply = await dispatched.ConfigureAwait(false);
        using var leader = await CapturePendingLeaderAsync(token).ConfigureAwait(false);
        // Give the independent, post-exec observer a window under the existing start deadline.
        // A missing or mismatched sample still rejects the case.
        await Task.Delay(TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
        RequireActive(token);
        leader.Recheck(token);
        _pendingLeader = leader.SampledFacts;
        var remaining = _owner.Remaining;
        var cleanup = _owner.TeardownCancellation;
        _pendingReply.SetResult();
        await _firstStop.Task.WaitAsync(remaining, cleanup).ConfigureAwait(false);
        if (!token.IsCancellationRequested || _successfulStops != 1
            || _pending.Snapshot is not { StartReserved: true, Closed: true, Started: false, StartJoined: false })
            throw LinuxSystemdBackend.InvalidControl();
        _lateReply = reply;
        return reply; // The ordinary coordinator must reject this reply on its cancelled token.
    }

    private async Task StopPendingUnitAsync(CancellationToken token)
    {
        try { await StopSelectedUnitAsync(token).ConfigureAwait(false); }
        finally { _firstStop.TrySetResult(); }
    }

    private ShutdownObservation RequireCancelledStart(LinuxEmptyObservationControlServer? server, bool failed)
    {
        if (!failed || server is not null || _worker is not null || _settlement.Monitor is not null
            || _workspace.DescriptorWritten || _workspace.DescriptorSha256 is not null
            || _pendingLeader is not { } leader || _lateReply is null || !_lifetime.Failed
            || _pending.Snapshot is not { Started: false, FirstFailure: SupervisionPendingStartFailure.StartCancelled })
            throw LinuxSystemdBackend.InvalidControl();
        return new("N10", leader, null, new { late_job = _lateReply, start_published = false, start_cancelled = true });
    }
#elif EVIDENCE_PRIVATE_N11
    private ShutdownObservation RequireStalledCallback(LinuxEmptyObservationControlServer server, bool failed,
        LinuxUnitProperties unit, ReadOnlySpan<byte> stderr, LinuxProcessSample leader, string digest)
    {
        if (!failed || _settlement.Monitor?.IsFaulted != true || !server.StallWaitCommitted
            || server.ReadyStartedAt is not { } ready || _settlement.MonitorFailedAt is not { } ended
            || unit.ExecMainCode is not (2 or 3) || unit.ExecMainStatus != 6
            || !LinuxObservationWorkerFailure.HasStalledCallbackDiagnostic(stderr))
            throw LinuxSystemdBackend.InvalidControl();
        // The original worker owns both deadlines. The root only samples elapsed time.
        var elapsed = TimeProvider.System.GetElapsedTime(ready, ended);
        if (elapsed < TimeSpan.FromSeconds(_input.Request.StoppingSeconds))
            throw LinuxSystemdBackend.InvalidControl();
        return new("N11", leader, digest, new
        {
            callback = "resolve",
            grace_seconds = _input.Request.StoppingSeconds,
            ready_to_terminal_ms = (long)elapsed.TotalMilliseconds,
            wait_committed = true,
            disposer_invoked = false,
        });
    }
#elif EVIDENCE_PRIVATE_N12
    private LinuxProcessSample? _descendant;
    private LinuxCgroupSample? _populatedGroup;

    /// <summary>Requires a live same-unit child and an unfinished collector after actual leader exit, before STOP.</summary>
    /// <remarks>The reported PID only selects a candidate. Root rechecks its credentials, start and cgroup.</remarks>
    internal async Task ObserveDescendantAsync(CancellationToken token)
    {
        if (_settlement.Monitor?.IsCompletedSuccessfully != true || _worker is null || _pipes is null
            || _settlement.NaturalTerminal is not { ExecMainCode: 1, ExecMainStatus: 0 } terminal
            || terminal.ExecMainPid != _worker.Pid || _lifetime.IsClosed)
            throw LinuxSystemdBackend.InvalidControl();
        _owner.RequireCleanupLaunchInput(_input, token);
        var pid = await _pipes.DescendantPid.WaitAsync(_owner.CleanupRemaining, token).ConfigureAwait(false);
        if (pid is 0 or > int.MaxValue || pid == _worker.Pid) throw LinuxSystemdBackend.InvalidControl();
        using var child = LinuxProcessIdentity.CaptureWorker(pid, _accountData.WorkerUid, _accountData.WorkerGid, Unit, token);
        var group = LinuxCgroupProbe.Read(Unit, token);
        if (group is not { Exists: true, Populated: true, Frozen: false } || _pipes.JoinAsync().IsCompleted)
            throw LinuxSystemdBackend.InvalidControl();
        _owner.RequireCleanupLaunchInput(_input, token);
        child.Recheck(token);
        _descendant = child.SampledFacts;
        _populatedGroup = group;
    }

    private ShutdownObservation RequireSurvivingChild(bool failed, ReadOnlySpan<byte> stderr,
        LinuxProcessSample leader, string digest)
    {
        RequireSuccessfulCompletion();
        if (failed || _descendant is not { } child || _populatedGroup?.KernelInode is not { } inode
            || !stderr.SequenceEqual(LinuxDescendantFrame.Encode(child.Stat.Pid)))
            throw LinuxSystemdBackend.InvalidControl();
        return new("N12", leader, digest, new
        {
            child_pid = child.Stat.Pid,
            child_ticks = child.Stat.StartTimeTicks,
            child_group = child.ControlGroup,
            group_inode = inode,
            populated_after_exit = true,
            output_joined_at_exit = false,
        });
    }
#endif

    /// <summary>Copies one bounded shutdown observation after actual native, stop and output joins.</summary>
    /// <remarks>The data is diagnostic only. It cannot authorize custody, publication or a worker retry.</remarks>
    internal string CaptureShutdown(EvidenceProtectedLaunchInput input, LinuxOwnerActivation owner,
        LinuxRunAccounts accounts, LinuxRunWorkspace workspace, LinuxEmptyObservationControlServer? server,
        bool failed, CancellationToken token)
    {
        if (!HasOriginalOwners(input, owner, accounts, workspace) || _recipe is null || !PhysicallySettled
            || !_lifetime.StartJoined || !_lifetime.StopJoined || _successfulStops != 2
            || !_pending.Snapshot.ReservedStartAndStopJoined || _joinedUnit is not { } unit || !_recipe.HasStopped(unit)
            || Output is not { Successful: true, Stdout.ReceivedBytes: 0, Stderr.AllBytesRetained: true } output)
            throw LinuxSystemdBackend.InvalidControl();
        owner.RequireControlIdentity(token);
        input.Recheck(token);
        var group = LinuxCgroupProbe.Read(Unit, token);
        if (!LinuxAccountUtility.GroupEmpty(group)) throw LinuxSystemdBackend.InvalidControl();
        var stderr = output.Stderr.Prefix.AsSpan();
#if EVIDENCE_PRIVATE_N10
        var sample = RequireCancelledStart(server, failed);
#else
        if (server is null || _worker is null || !_pending.Snapshot.IsSettled)
            throw LinuxSystemdBackend.InvalidControl();
        var digest = server.RequireCommittedReadyDescriptor(input, owner, accounts, workspace, this, token);
#if EVIDENCE_PRIVATE_N11
        var sample = RequireStalledCallback(server, failed, unit, stderr, _worker.SampledFacts, digest);
#elif EVIDENCE_PRIVATE_N12
        var sample = RequireSurvivingChild(failed, stderr, _worker.SampledFacts, digest);
#elif EVIDENCE_PRIVATE_N16
        RequireSuccessfulCompletion();
        if (failed || !stderr.IsEmpty || unit.ExecMainCode != 1 || unit.ExecMainStatus != 0)
            throw LinuxSystemdBackend.InvalidControl();
        var sample = new ShutdownObservation("N16", _worker.SampledFacts, digest, server.CaptureAcceptedWork(token));
#else
#error Missing shutdown selector.
#endif
#endif
        if (sample.Leader.Stat.Pid != unit.ExecMainPid) throw LinuxSystemdBackend.InvalidControl();
        var ids = _accountData;
        var frame = JsonSerializer.Serialize(new
        {
            schema = "issue779-shutdown-v1",
            control = sample.Control,
            generation = owner.RunId.ToString("N"),
            source = input.Request.SubjectRevision,
            @base = input.Request.BaseRevision,
            workflow = input.Request.WorkflowIdentity,
            entry_sha256 = input.EntrySha256,
            policy_sha256 = input.PolicySha256,
            descriptor_sha256 = sample.DescriptorSha256,
            accounts = new[] { ids.WorkerUid, ids.WorkerGid, ids.SubjectUid, ids.SubjectGid, ids.ResultsGid },
            pid = sample.Leader.Stat.Pid,
            ticks = sample.Leader.Stat.StartTimeTicks,
            unit = unit.Id,
            status = unit.ExecMainStatus,
            code = unit.ExecMainCode,
            stopped = unit.ActiveState,
            stops = _successfulStops,
            group_empty = true,
            stdout_eof = output.Stdout.EndOfStream,
            stderr_eof = output.Stderr.EndOfStream,
            stderr_bytes = output.Stderr.ReceivedBytes,
            stderr_sha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(stderr)),
            observation = sample.Details,
            native_authority = false,
        });
        owner.RequireControlIdentity(token);
        return frame.Length <= 4096 ? frame : throw LinuxSystemdBackend.InvalidControl();
    }
}
#endif
