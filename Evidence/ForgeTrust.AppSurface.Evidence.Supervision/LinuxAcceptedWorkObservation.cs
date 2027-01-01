#if EVIDENCE_PRIVATE_N16
namespace ForgeTrust.AppSurface.Evidence.Supervision;

/// <summary>Owns the one process-local body behind the authenticated N16 request.</summary>
/// <remarks>The body starts no processes or output pumps. STOP joins the body, never its
/// handler. The original server still owns all replies, handler joins and physical custody.</remarks>
internal sealed class LinuxAcceptedWorkObservation(SupervisionWorkRegistry ledger)
{
    private readonly SupervisionSingleAttempt _attempt = new();
    private readonly TaskCompletionSource _accepted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _stopping = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _overlap = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _body;
    private bool _joined;
    private bool _responseWritten;
    private bool _stopWritten;

    /// <summary>Registers before dispatch, under the original owner's work admission gate.</summary>
    internal Task Begin(CancellationToken token)
    {
        _attempt.Claim();
        token.ThrowIfCancellationRequested();
        return _body = HoldAsync(ledger.BeginWorkload(), token);
    }

    private async Task HoldAsync(SupervisionWorkRegistry.Workload registration, CancellationToken token)
    {
        try { await _overlap.Task.WaitAsync(token).ConfigureAwait(false); }
        finally
        {
            if (!registration.Complete()) throw LinuxSystemdBackend.InvalidControl();
        }
    }

    /// <summary>Records the completed acceptance frame before WAIT may release the body.</summary>
    internal void CommitAcceptance() => _accepted.SetResult();

    /// <summary>Unblocks the original body on failure without manufacturing a successful overlap.</summary>
    internal void Abort()
    {
        _accepted.TrySetCanceled();
        _overlap.TrySetCanceled();
    }

    /// <summary>Joins the actual registered body from the original STOP callback, including on cancellation.</summary>
    internal async Task StopAsync(CancellationToken token)
    {
        if (_body is not { } body || !ledger.IsWorkloadAdmissionClosed)
        {
            Abort();
            throw LinuxSystemdBackend.InvalidControl();
        }
        using var cancellation = token.Register(Abort);
        _stopping.SetResult();
        await body.ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        _joined = true;
    }

    /// <summary>Waits for STOP registration even if WAIT won the socket race, then joins that same pending STOP.</summary>
    internal async Task WaitAsync(SupervisionControlSequence sequence, CancellationToken token)
    {
        Task? stopJoin = null;
        try
        {
            await _accepted.Task.WaitAsync(token).ConfigureAwait(false);
            await _stopping.Task.WaitAsync(token).ConfigureAwait(false);
            stopJoin = sequence.JoinStartedStopAsync();
            // The request, STOP and WAIT handlers must all be live before releasing the body.
            if (stopJoin.IsCompleted || _body is not { IsCompleted: false }
                || ledger.ActiveWorkloads != 1 || ledger.ActiveControls < 3 || !_overlap.TrySetResult())
                throw LinuxSystemdBackend.InvalidControl();
        }
        catch
        {
            Abort();
            throw;
        }
        finally
        {
            // Release or cancel the held body before joining the STOP that owns it.
            if (stopJoin is not null) await stopJoin.ConfigureAwait(false);
        }
    }

    /// <summary>Records final responses after write, connection release and owner checks under the reply gate.</summary>
    internal void CommitResponse(EvidenceControlOperation operation)
    {
        if (operation == EvidenceControlOperation.AcceptedWork) _responseWritten = true;
        if (operation == EvidenceControlOperation.Stop) _stopWritten = true;
    }

    /// <summary>Rejects a missing overlap, uncommitted reply, failed sequence or incomplete drain.</summary>
    internal void RequireComplete(SupervisionControlSequence sequence)
    {
        if (!_accepted.Task.IsCompletedSuccessfully || !_overlap.Task.IsCompletedSuccessfully
            || !_joined || !_responseWritten || !_stopWritten || !sequence.PositiveWaitAcknowledged
            || !sequence.ExitAcknowledged || !ledger.IsSettled) throw LinuxSystemdBackend.InvalidControl();
    }

    /// <summary>Copies the diagnostic facts only after the server has joined all original handlers.</summary>
    internal object Capture(SupervisionControlSequence sequence)
    {
        RequireComplete(sequence);
        return new
        {
            accepted_write_committed = _accepted.Task.IsCompletedSuccessfully,
            request_blocked_during_control_overlap = _overlap.Task.IsCompletedSuccessfully,
            original_body_joined = _joined,
            original_request_response_committed = _responseWritten,
            stop_write_committed = _stopWritten,
            positive_wait_write_committed = sequence.PositiveWaitAcknowledged,
            exit_write_committed = sequence.ExitAcknowledged,
            handlers_joined = ledger.IsSettled,
            active_workloads = ledger.ActiveWorkloads,
            active_controls = ledger.ActiveControls,
        };
    }
}
#endif
