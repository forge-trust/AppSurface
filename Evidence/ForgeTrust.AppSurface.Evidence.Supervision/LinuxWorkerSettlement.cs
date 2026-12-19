namespace ForgeTrust.AppSurface.Evidence.Supervision;

/// <summary>Separates completed physical joins from successful execution for one worker.</summary>
/// <param name="lifetime">The original startup and stop coordinator.</param>
/// <param name="quarantine">Latches failure on the worker's workspace.</param>
/// <remarks>The native process privately owns these observations. No owner accepts a settlement
/// supplied by a caller. Custody still requires original references, owner checks and a fresh
/// kernel sample. A failed worker can have joined all resources without completing successfully.</remarks>
internal sealed class LinuxWorkerSettlement(SupervisionWorkerLifetime lifetime, Action quarantine)
{
    private int _failed;
    private int _physicallySettled;
    private SupervisionOutputReceipt? _output;

    /// <summary>Gets or sets the original exit task under the process lock before startup joins.</summary>
    internal Task<LinuxUnitProperties>? Monitor { get; set; }

    /// <summary>Gets or sets the natural terminal observation made before the monitor returns.</summary>
    internal LinuxUnitProperties? NaturalTerminal { get; set; }

    /// <summary>Gets whether final native joins and closes completed.</summary>
    internal bool PhysicallySettled => Volatile.Read(ref _physicallySettled) != 0;

    /// <summary>Gets joined diagnostic output, including after an unsuccessful exit.</summary>
    internal SupervisionOutputReceipt? JoinedOutput
    {
        get
        {
            if (!lifetime.StopJoined || !PhysicallySettled) throw LinuxSystemdBackend.InvalidControl();
            return _output;
        }
    }

    /// <summary>Returns the original exit task only after startup has joined.</summary>
    internal Task<LinuxUnitProperties> RequireMonitor()
    {
        if (!lifetime.StartJoined || Monitor is null) throw LinuxSystemdBackend.InvalidControl();
        return Monitor;
    }

    /// <summary>Retains the original collector receipt during finalization.</summary>
    internal void ObserveOutput(SupervisionOutputReceipt output) => _output = output;

    /// <summary>Records settlement only after all fallible final checks and closes.</summary>
    internal void FinishJoins(bool settled)
    {
        Interlocked.Exchange(ref _physicallySettled, settled ? 1 : 0);
        if (settled) return;
        Fail();
        throw LinuxSystemdBackend.InvalidControl();
    }

    /// <summary>Rejects new work after either failure or stop.</summary>
    internal void RequireActive()
    {
        if (Volatile.Read(ref _failed) != 0 || lifetime.IsClosed) throw LinuxSystemdBackend.InvalidControl();
    }

    /// <summary>Requires all original joins and successful output before the fresh custody sample.</summary>
    internal void RequireCustodyJoins(SupervisionPendingStartSnapshot pending)
    {
        if (!lifetime.StopJoined || !PhysicallySettled || !pending.IsSettled || Monitor?.IsCompleted != true
            || _output is not { Successful: true }) throw LinuxSystemdBackend.InvalidControl();
    }

    /// <summary>Also requires a clean lifetime and a natural zero exit for execution success.</summary>
    internal void RequireSuccessfulExit()
    {
        if (!lifetime.StopJoined || lifetime.Failed || !PhysicallySettled || Volatile.Read(ref _failed) != 0
            || !LinuxWorkerProcess.HasSuccessfulTerminalAndOutput(NaturalTerminal, _output))
            throw LinuxSystemdBackend.InvalidControl();
    }

    /// <summary>Publishes the shared disposal result only after quarantining on close failure.</summary>
    internal void CompleteDisposal(bool closed, TaskCompletionSource completion)
    {
        if (closed) completion.TrySetResult();
        else
        {
            Fail();
            completion.TrySetException(LinuxSystemdBackend.InvalidControl());
        }
    }

    /// <summary>Irreversibly fails execution and quarantines the original workspace.</summary>
    internal void Fail()
    {
        Interlocked.Exchange(ref _failed, 1);
        quarantine();
    }
}
