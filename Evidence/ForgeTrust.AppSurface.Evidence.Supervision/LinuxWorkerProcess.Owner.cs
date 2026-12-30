#if EVIDENCE_PRIVATE_OWNER
#if EVIDENCE_PRIVATE_SLOT || EVIDENCE_PRIVATE_SHUTDOWN || (EVIDENCE_PRIVATE_N13 && EVIDENCE_PRIVATE_N14) || (EVIDENCE_PRIVATE_N15 && (EVIDENCE_PRIVATE_N13 || EVIDENCE_PRIVATE_N14))
#error A private owner image must select exactly one case.
#endif
using System.Text.Json;

namespace ForgeTrust.AppSurface.Evidence.Supervision;

/// <summary>Reports a single private synchronization point before the fixture observes loss of this owner.</summary>
/// <remarks>The owner cannot attest its own exit. Only the independent observer can record the terminal state.</remarks>
internal sealed partial class LinuxWorkerProcess
{
#if EVIDENCE_PRIVATE_N15
    private const string OwnerCase = "N15";

    // Hold the real systemd reply inside the original pending-start reservation. The startup
    // token remains in force, and an expired hold can never publish the worker or descriptor.
    private async Task<string> HoldPendingOwnerStartAsync(Task<string> dispatched, CancellationToken token)
    {
        var reply = await dispatched.ConfigureAwait(false);
        var running = await WaitForRunningMainAsync(_recipe!, ct => _backend!.ReadUnitAsync(Unit, ct),
            RequireOutputNotFailed, token).ConfigureAwait(false);
        using var leader = LinuxProcessIdentity.CaptureWorker(running.MainPid, _accountData.WorkerUid,
            _accountData.WorkerGid, Unit, token);
        if (_pending.Snapshot is not { StartReserved: true, Closed: false, Started: false, StartJoined: false }
            || _worker is not null || _workspace.DescriptorWritten || _workspace.DescriptorSha256 is not null)
            throw LinuxSystemdBackend.InvalidControl();
        ReportOwnerPhase(leader, reply, token);
        await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
        throw LinuxSystemdBackend.InvalidControl();
    }
#else
#if EVIDENCE_PRIVATE_N13
    private const string OwnerCase = "N13";
#elif EVIDENCE_PRIVATE_N14
    private const string OwnerCase = "N14";
#else
#error Missing owner case.
#endif
    /// <summary>First stderr frame emitted by the blocked worker only after output activation.</summary>
    internal const string ActivatedFrame = "ASEVDOBS-ACTIVATED:" + OwnerCase + "\n";

    /// <summary>Records the joined start and descriptor after READY commits and the stderr pump sees activation.</summary>
    /// <param name="token">Original READY handler bound, never a new work allowance.</param>
    internal void ReportActivatedWorker(CancellationToken token)
    {
        if (_pending.Snapshot is not { Started: true, StartJoined: true, Closed: false }
            || !_workspace.DescriptorWritten || _workspace.DescriptorSha256 is null)
            throw LinuxSystemdBackend.InvalidControl();
        ReportOwnerPhase(RequireWorker(token), null, token);
    }
#endif

    private void ReportOwnerPhase(LinuxProcessIdentity leader, string? pendingJob, CancellationToken token)
    {
        RequireActive(token);
        leader.Recheck(token);
        _owner.RequireControlIdentity(token);
        var ids = _accountData;
        var frame = JsonSerializer.Serialize(new
        {
            schema = "issue779-owner-phase-v1",
            control = OwnerCase,
            generation = _owner.RunId.ToString("N"),
            source = _input.Request.SubjectRevision,
            @base = _input.Request.BaseRevision,
            workflow = _input.Request.WorkflowIdentity,
            entry_sha256 = _input.EntrySha256,
            policy_sha256 = _input.PolicySha256,
            accounts = new[] { ids.WorkerUid, ids.WorkerGid, ids.SubjectUid, ids.SubjectGid, ids.ResultsGid },
            owner_pid = Environment.ProcessId,
            owner_ticks = _owner.OwnerStartTicks,
            worker_pid = leader.Pid,
            worker_ticks = leader.SampledFacts.Stat.StartTimeTicks,
            descriptor_sha256 = _workspace.DescriptorSha256,
            phase = pendingJob is null ? "activated" : "pending-start",
            pending_job = pendingJob,
        });
        if (frame.Length > 4096) throw LinuxSystemdBackend.InvalidControl();
        Console.Error.WriteLine(frame);
    }
}
#endif
