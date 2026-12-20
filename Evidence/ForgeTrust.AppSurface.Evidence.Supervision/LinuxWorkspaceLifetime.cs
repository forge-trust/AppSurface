using ForgeTrust.AppSurface.Evidence.Contracts;
using static ForgeTrust.AppSurface.Evidence.Supervision.SupervisionCleanup;

namespace ForgeTrust.AppSurface.Evidence.Supervision;

/// <summary>Tracks irreversible closure and quarantine for one set of workspace handles.</summary>
/// <param name="quarantineParent">For root custody only, latches failure on the original workspace too.</param>
/// <remarks>
/// The workspace and its root holder each retain a separate instance under their own lock. Neither
/// instance issues a holder, opens a handle, authenticates a caller or permits account deletion.
/// Quarantine forbids use but still allows the original handles to be closed.
/// </remarks>
internal sealed class LinuxWorkspaceLifetime(Action? quarantineParent = null)
{
    private bool _closed;
    private bool _quarantined;
    private bool _outputFailed;
    private bool _evidenceRejected;

    /// <summary>Runs a workspace acquisition and always unwinds the handles that have not transferred.</summary>
    /// <remarks>Failures involving an existing workspace quarantine it before cleanup. Cancellation
    /// propagates unchanged. Each owner supplies its fixed rejection and retains its own close order.</remarks>
    internal static T Acquire<T>(Func<T> acquire, Action closeRemaining, Func<EvidenceAdmissionException> reject,
        Action? quarantine = null)
    {
        try { return acquire(); }
        catch (OperationCanceledException) { quarantine?.Invoke(); throw; }
        catch (Exception error) when (Recoverable(error)) { quarantine?.Invoke(); throw reject(); }
        finally { closeRemaining(); }
    }

    /// <summary>Gets whether the owner can proceed to its independent native checks.</summary>
    internal bool Available => ControlAvailable && !_outputFailed;

    /// <summary>Allows an independent control inspection only. It grants no work or custody authority.</summary>
    internal bool ControlAvailable => !_closed && !_quarantined;

    /// <summary>Checks just a worker output or raw-results directory while holding the workspace lock.</summary>
    /// <remarks>Only the fixed output inspections may use this path. Identity, control and descriptor
    /// checks stay outside it and still quarantine the entire workspace on failure.</remarks>
    internal void InspectOutput(Action inspect)
    {
        RequireOpen();
        try { inspect(); }
        catch (Exception error) when (Recoverable(error))
        {
            _outputFailed = true;
            throw;
        }
    }

    /// <summary>Rejects any further use after close or quarantine.</summary>
    internal void RequireOpen()
    {
        if (!Available) throw LinuxWorkspaceLayout.Invalid();
    }

    /// <summary>Rejects the holder under its own lock, then quarantines the workspace outside that lock.</summary>
    internal void QuarantineAfterAccountClose(object gate)
    {
        lock (gate) _quarantined = true;
        quarantineParent?.Invoke();
    }

    /// <summary>Irreversibly rejects use of this owner and its parent, preserving the original handles.</summary>
    internal void Quarantine()
    {
        _quarantined = true;
        quarantineParent?.Invoke();
    }

    /// <summary>External workspace disposal waits for the original transfer, even after it closed the handles.</summary>
    internal void CloseWorkspace(bool started, Task? transfer, Func<bool> close)
    {
        if (started && transfer?.IsCompleted != true) throw LinuxWorkspaceLayout.Invalid();
        Close(null, close);
    }

    /// <summary>Closes once after the account task settles. Repeated holder disposal is always a no-op.</summary>
    /// <param name="pending">The account task using the holder, if any.</param>
    /// <param name="close">The owner's reverse-order close of every retained handle.</param>
    internal void Close(Task? pending, Func<bool> close)
    {
        if (_closed) return;
        if (pending is { IsCompleted: false }) throw LinuxWorkspaceLayout.Invalid();
        _closed = true;
        if (close()) return;
        Quarantine();
        throw LinuxWorkspaceLayout.Invalid();
    }

    /// <summary>Rechecks work. Cancellation or an output-only fault closes admission and retains control.</summary>
    internal void RecheckWork(Action inspect, CancellationToken workToken, Action closeAdmission)
    {
        ArgumentNullException.ThrowIfNull(closeAdmission);
        RequireOpen();
        Recheck(inspect, new WorkInspection(workToken, closeAdmission));
    }

    /// <summary>Rechecks control independently of output faults. Any interrupted inspection quarantines it.</summary>
    internal void RecheckControl(Action inspect)
    {
        if (!ControlAvailable) throw LinuxWorkspaceLayout.Invalid();
        Recheck(inspect, null);
    }

    private readonly record struct WorkInspection(CancellationToken Token, Action CloseAdmission);

    private void Recheck(Action inspect, WorkInspection? work)
    {
        try { inspect(); }
        catch (OperationCanceledException) when (work is { Token.IsCancellationRequested: true } canceled)
        {
            canceled.CloseAdmission();
            throw;
        }
        catch (Exception error) when (work is { } failed && _outputFailed && Recoverable(error))
        {
            failed.CloseAdmission();
            throw LinuxWorkspaceLayout.Invalid();
        }
        catch (Exception error) when (Recoverable(error))
        {
            Quarantine();
            throw LinuxWorkspaceLayout.Invalid();
        }
    }

    /// <summary>Preserves the original transfer diagnostic and closes an unissued holder after failure.</summary>
    /// <remarks>Quarantines both owners before cleanup. A recoverable close failure cannot replace the cause.</remarks>
    internal EvidenceAdmissionException AbortTransfer(SupervisionCustodyTransfer transfer, Exception error, Action close)
    {
        transfer.Diagnostics.Report(transfer.FirstFailure, error);
        Quarantine();
        try { close(); }
        catch (Exception closeError) when (Recoverable(closeError)) { /* All handles were attempted. */ }
        return LinuxWorkspaceLayout.Invalid();
    }

    /// <summary>Runs a post-transfer inspection under the holder lock, quarantining on recoverable failure.</summary>
    /// <remarks>Only the original holder selects the operation. Nested reads keep the first diagnostic.</remarks>
    internal T Inspect<T>(SupervisionCustodyTransfer transfer, Func<T> inspect)
    {
        try { return inspect(); }
        catch (Exception error) when (Recoverable(error))
        {
            transfer.Diagnostics.ReportAfterTransfer(transfer.FirstFailure, error);
            Quarantine();
            throw LinuxWorkspaceLayout.Invalid();
        }
    }

    /// <summary>Rejects failed detached verification permanently without forfeiting the tree needed for cleanup.</summary>
    /// <remarks>Native reads and custody checks still use <see cref="Inspect{T}"/>. A failed read therefore
    /// quarantines the holder even during verification. Only the issued holder can close accounts, after
    /// rechecking the whole terminal tree and original owners before and after deletion.</remarks>
    internal T VerifyEvidence<T>(SupervisionCustodyTransfer transfer, Func<T> verify)
    {
        RequireOpen();
        if (_evidenceRejected) throw LinuxWorkspaceLayout.Invalid();
        try { return verify(); }
        catch (Exception error) when (Recoverable(error))
        {
            _evidenceRejected = true;
            transfer.Diagnostics.ReportAfterTransfer(transfer.FirstFailure, error);
            throw LinuxWorkspaceLayout.Invalid();
        }
    }
}
