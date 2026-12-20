using System.Runtime.ExceptionServices;

namespace ForgeTrust.AppSurface.Evidence.Supervision;

/// <summary>Executes fixed root account commands under the actual single-use owner's original lifetime.</summary>
/// <remarks>
/// No process, argument, path, environment or transport callback is supplied by request JSON. Pending
/// ownership and both pumps precede the start call. A canceled start remains owned through an independent
/// authenticated stop, actual start join, second stop, kernel group inspection and both pump joins.
/// The original starting connection retains AddRef until completion. Neither a job reply, an exited
/// main PID nor absent cgroup data alone can complete the operation. Output is private bounded data.
/// A synchronous kernel/NSS/client stall remains contained by the independent OS owner lifetime.
/// </remarks>
internal sealed class LinuxAccountUtility
{
    private readonly LinuxOwnerActivation _owner;
    private readonly LinuxRunAccountCommand _command;
    private readonly bool _cleanup;
    private readonly LinuxAccountFailureLatch _failures = new();
    private int _attempted;
    private int _physicallySettled;

    private LinuxAccountUtility(LinuxOwnerActivation owner, LinuxRunAccountCommand command, bool cleanup)
    { _owner = owner; _command = command; _cleanup = cleanup; }

    /// <summary>Gets whether this actual attempt has joined pending dispatch, native group and all owned pipes.</summary>
    /// <remarks>Failure can remain latched; this permits strict account rollback, never an admission or passed result.</remarks>
    internal bool PhysicallySettled => Volatile.Read(ref _physicallySettled) != 0;

    /// <summary>Gets detached first execution/cleanup fault, captured before normalization or teardown.</summary>
    internal LinuxAccountFailure? FirstFailure => _failures.First;

    /// <summary>Creates retained ownership before execution; requires an actual owner, not metadata.</summary>
    internal static LinuxAccountUtility Create(LinuxOwnerActivation owner, LinuxRunAccountCommand command, bool cleanup)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(command);
        RequireOwner(owner, cleanup, default);
        return new(owner, command, cleanup);
    }

    /// <summary>Claims the single execution attempt synchronously, before any native dispatch.</summary>
    internal Task ExecuteAsync(CancellationToken token)
    {
        if (Interlocked.Exchange(ref _attempted, 1) != 0) throw LinuxSystemdBackend.InvalidControl();
        return ExecuteCoreAsync(token);
    }
    /// <summary>Runs one closed utility and returns only after successful execution and physical/output joins.</summary>
    /// <param name="token">Caller cancellation within the original owner lifetime.</param>
    private async Task ExecuteCoreAsync(CancellationToken token)
    {
        var owner = _owner;
        var command = _command;
        var cleanup = _cleanup;
        var stopping = owner.UtilityStopping;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);

        LinuxOutputPipes? pipes = null;
        LinuxSystemdBackend? backend = null;
        var pending = new SupervisionPendingStart(LinuxUnitName.Create(LinuxUnitRole.AccountUtility, Guid.NewGuid()));
        var outcome = new AttemptOutcome(_failures, cleanup, command.Operation,
            () => backend?.FirstStartFailure?.DBusCategory);
        var startAttempted = false;
        try
        {
            // Even a pre-dispatch rejection passes through the ownership finalizer: no OS start
            // occurred, so safe rollback need not quarantine earlier successfully created identities.
            RequireOwner(owner, cleanup, token);
            var remaining = cleanup ? owner.CleanupRemaining : owner.Remaining;
            if (remaining <= stopping) throw LinuxSystemdBackend.InvalidControl();
            deadline.CancelAfter(TimeSpan.FromTicks(Math.Min(remaining.Ticks,
                TimeSpan.FromSeconds(10).Ticks + stopping.Ticks)));
            outcome.Stage = LinuxAccountUtilityStage.Pipes;
            pipes = LinuxOutputPipes.Create();
            _ = pipes.BeginCollectAsync(deadline.Token, receivedByteLimit: 128 * 1024, prefixByteLimit: 4096);
            outcome.Stage = LinuxAccountUtilityStage.BackendConnect;
            backend = await LinuxSystemdBackend.ConnectAsync(deadline.Token).ConfigureAwait(false);
            RequireOwner(owner, cleanup, deadline.Token);
            // Connection/acquisition time consumes the original remainder before OS properties are selected.
            outcome.Stage = LinuxAccountUtilityStage.Recipe;
            var recipe = LinuxAccountUnit.Create(pending.Unit, owner.Unit, command,
                cleanup ? owner.CleanupRemaining : owner.Remaining, stopping,
                pipes.StandardOutput, pipes.StandardError);
            outcome.Stage = LinuxAccountUtilityStage.Start;
            startAttempted = true; // The pending coordinator reserves before it can invoke StartTransientUnit.
            // Cancellation may interrupt this wait while the transport is still joining.
            // The pending coordinator retains the actual start through both stop attempts.
            await AwaitStartAsync(pending, ct => backend.StartAccountUtilityAsync(recipe, ct), deadline.Token)
                .ConfigureAwait(false);
            outcome.Stage = LinuxAccountUtilityStage.CloseWrites;
            pipes.CloseWriteCopies(); // Actual start task, including FD transfer, has joined.
            while (true)
            {
                outcome.Stage = LinuxAccountUtilityStage.OwnerCheck;
                RequireOwner(owner, cleanup, deadline.Token);
                outcome.Stage = LinuxAccountUtilityStage.UnitRead;
                var observed = await backend.ReadUnitAsync(pending.Unit, deadline.Token).ConfigureAwait(false);
                (outcome.ObservedCode, outcome.ObservedStatus) = ObserveTerminalData(observed, pending.Unit);
                outcome.Stage = LinuxAccountUtilityStage.TerminalCheck;
                if (recipe.HasFinished(observed)) break;
                outcome.Stage = LinuxAccountUtilityStage.ObservationDelay;
                await Task.Delay(TimeSpan.FromMilliseconds(25), deadline.Token).ConfigureAwait(false);
            }
        }
        catch (Exception error) { outcome.Fail(error, token); }
        finally
        {
            outcome.BeginRollback(token, owner.BeginRootTeardown);
            // This timer is bounded by the original run plus its protected cleanup reserve. It does not
            // reopen new work or replace either actual start/pump task with a timed-out wait wrapper.
            try
            {
                outcome.Stage = LinuxAccountUtilityStage.Stop;
                using var stopDeadline = outcome.UsesRootTeardownToken(token)
                    ? CancellationTokenSource.CreateLinkedTokenSource(owner.RootTeardownToken)
                    : new CancellationTokenSource();
                stopDeadline.CancelAfter(owner.CleanupAllowance);
                await StopAndWaitAsync(outcome, startAttempted, pending, async ct =>
                {
                    owner.RequireCleanup(ct);
                    using var stop = await LinuxSystemdBackend.ConnectAsync(ct).ConfigureAwait(false);
                    await stop.StopUnitAsync(pending.Unit, ct).ConfigureAwait(false);
                    owner.RequireCleanup(ct);
                }, () => pipes?.CloseWriteCopies(), owner.RequireCleanup,
                    ct => LinuxCgroupProbe.Read(pending.Unit, ct), stopDeadline.Token).ConfigureAwait(false);
            }
            catch (Exception error) { outcome.Fail(error); }

            // Keep the real owner and the settlement publication here. Even a failed stop must
            // drain the original pumps before the backend and the identity reservation can close.
            var joined = await outcome.FinishAsync(pipes?.Ownership, startAttempted, pending,
                () => LinuxCgroupProbe.Read(pending.Unit, default), owner.RequireCleanup, backend).ConfigureAwait(false);
            if (joined)
            {
                outcome.Stage = LinuxAccountUtilityStage.PhysicalSettlement;
                try { owner.RequireCleanup(default); Interlocked.Exchange(ref _physicallySettled, 1); }
                catch (Exception error) { outcome.Fail(error); }
            }
        }
        outcome.RequireFinalOwner(token, () => RequireOwner(owner, cleanup, token));
    }

    /// <summary>Waits for startup until cancellation while the coordinator retains the actual start.</summary>
    /// <param name="pending">The coordinator that joins the start during the stop sequence.</param>
    /// <param name="start">The original start operation, including output handle transfer.</param>
    /// <param name="token">The original forward deadline.</param>
    internal static Task<string> AwaitStartAsync(SupervisionPendingStart pending,
        Func<CancellationToken, Task<string>> start, CancellationToken token) =>
        pending.StartAsync(start, token).WaitAsync(token);

    /// <summary>Joins the stop sequence and checks the group even when a start or stop failed.</summary>
    /// <remarks>Failure stays latched. The caller still joins the original pumps and rechecks the group.</remarks>
    internal static async Task StopAndWaitAsync(AttemptOutcome outcome, bool started, SupervisionPendingStart pending,
        Func<CancellationToken, Task> stop, Action closeWrites, Action<CancellationToken> requireCleanup,
        Func<CancellationToken, LinuxCgroupSample> readGroup, CancellationToken token)
    {
        outcome.Stage = LinuxAccountUtilityStage.Stop;
        if (started)
        {
            try { await pending.StopAsync(stop, token).ConfigureAwait(false); }
            catch (Exception error) { outcome.Fail(error); }
        }
        outcome.Stage = LinuxAccountUtilityStage.CloseWrites;
        try { closeWrites(); }
        catch (Exception error) { outcome.Fail(error); }
        if (!started) return;
        outcome.Stage = LinuxAccountUtilityStage.GroupRead;
        await WaitForEmptyGroupAsync(requireCleanup, readGroup, token).ConfigureAwait(false);
    }

    /// <summary>Tracks a single utility's diagnostics and joins. Only the native executor can publish settlement.</summary>
    /// <param name="failures">The original attempt's diagnostic latch.</param>
    /// <param name="cleanup">Whether this is a cleanup utility.</param>
    /// <param name="operation">Selected account operation.</param>
    /// <param name="dbusCategory">Reads the closed category from the retained starting connection.</param>
    internal sealed class AttemptOutcome(LinuxAccountFailureLatch failures, bool cleanup,
        LinuxRunAccountOperation operation, Func<LinuxSystemdStartError?> dbusCategory)
    {
        private Exception? _fatal;

        /// <summary>Gets or sets the current diagnostic stage.</summary>
        internal LinuxAccountUtilityStage Stage { get; set; } = LinuxAccountUtilityStage.OwnerCheck;
        /// <summary>Gets or sets the last selected terminal code.</summary>
        internal int? ObservedCode { get; set; }
        /// <summary>Gets or sets the last selected terminal status.</summary>
        internal int? ObservedStatus { get; set; }
        /// <summary>Gets whether any execution or teardown step failed.</summary>
        internal bool Failed { get; private set; }
        /// <summary>Gets whether cancellation interrupted forward execution.</summary>
        internal bool CallerCancelled { get; private set; }

        /// <summary>Retains the first diagnostic without replacing it with a later cleanup error.</summary>
        private void Capture(Exception error) => failures.Capture(cleanup
            ? LinuxAccountPreparationStage.CleanupUtility : LinuxAccountPreparationStage.UtilityExecute,
            Stage, operation, error, ObservedCode, ObservedStatus, dbusCategory());

        /// <summary>Retains the first process-level fault through teardown. Only the execution catch supplies the caller's token.</summary>
        internal void Fail(Exception error, CancellationToken caller = default)
        {
            Failed = true;
            if (_fatal is not null) return;
            if (!SupervisionCleanup.Recoverable(error))
            {
                _fatal = error;
                return;
            }
            Capture(error);
            if (error is OperationCanceledException && caller.IsCancellationRequested) CallerCancelled = true;
        }

        /// <summary>Starts whole-run rollback on failure or cancellation, preserving any earlier diagnostic.</summary>
        internal void BeginRollback(CancellationToken token, Action begin)
        {
            Stage = LinuxAccountUtilityStage.BeginTeardown;
            if (!Failed && !token.IsCancellationRequested) return;
            try
            {
                if (_fatal is null)
                    CaptureCallerCancellationBeforeTeardown(failures, cleanup, operation, token,
                        ObservedCode, ObservedStatus, dbusCategory());
                begin();
            }
            catch (Exception error) { Fail(error); }
        }

        /// <summary>Selects the original teardown bound for cleanup, failure or cancellation.</summary>
        internal bool UsesRootTeardownToken(CancellationToken token) => cleanup || Failed || token.IsCancellationRequested;

        /// <summary>Joins the original output, rechecks the group, then closes pipes and backend in order.</summary>
        /// <remarks>Unsuccessful output fails execution but does not prevent physical cleanup. A failed
        /// physical join or close forbids settlement. No start means no unit or group to wait for.</remarks>
        internal async Task<bool> FinishAsync(SupervisionOutputPipeOwnership? pipes, bool started,
            SupervisionPendingStart pending, Func<LinuxCgroupSample> readGroup,
            Action<CancellationToken> requireCleanup, IDisposable? backend)
        {
            var joined = false;
            if (pipes is null) joined = !started;
            else
            {
                Stage = LinuxAccountUtilityStage.CloseWrites;
                try { pipes.CloseWriteCopies(); }
                catch (Exception error) { Fail(error); }
                Stage = LinuxAccountUtilityStage.OutputJoin;
                try
                {
                    var output = await pipes.JoinAsync().ConfigureAwait(false);
                    if (!output.Successful) Fail(LinuxSystemdBackend.InvalidControl());
                    Stage = LinuxAccountUtilityStage.GroupRead;
                    joined = StartStopTasksJoined(started, pending) && (!started || GroupEmpty(readGroup()));
                    if (!joined) Fail(LinuxSystemdBackend.InvalidControl());
                    requireCleanup(default);
                }
                catch (Exception error) { Fail(error); }
                Stage = LinuxAccountUtilityStage.PipeDispose;
                try { await pipes.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) { Fail(error); joined = false; }
            }
            Stage = LinuxAccountUtilityStage.BackendDispose;
            try { backend?.Dispose(); }
            catch (Exception error) { Fail(error); joined = false; }
            return joined;
        }

        /// <summary>Publishes the terminal outcome after the original joins and physical settlement check.</summary>
        /// <param name="token">The original caller token. Late cancellation fails the join.</param>
        /// <param name="requireOwner">Rechecks the original owner only after a successful attempt.</param>
        /// <remarks>The first process-level fault takes precedence over cancellation and recoverable failure.</remarks>
        internal void RequireFinalOwner(CancellationToken token, Action requireOwner)
        {
            Stage = LinuxAccountUtilityStage.FinalOwnerCheck;
            if (_fatal is not null) ExceptionDispatchInfo.Throw(_fatal);
            if (CallerCancelled) throw new OperationCanceledException(token);
            if (Failed || token.IsCancellationRequested)
            {
                if (token.IsCancellationRequested) Capture(new OperationCanceledException(token));
                throw LinuxSystemdBackend.InvalidControl();
            }
            try { requireOwner(); }
            catch (Exception error) when (SupervisionCleanup.Recoverable(error)) { Capture(error); throw; }
        }
    }

    /// <summary>Rechecks the owner before every group sample, using the original stop token for each wait.</summary>
    /// <remarks>The executor still requires the actual start, stop, pump and final group joins after this loop.</remarks>
    internal static async Task WaitForEmptyGroupAsync(Action<CancellationToken> requireCleanup,
        Func<CancellationToken, LinuxCgroupSample> readGroup, CancellationToken token)
    {
        while (true)
        {
            requireCleanup(token);
            if (GroupEmpty(readGroup(token))) return;
            await Task.Delay(TimeSpan.FromMilliseconds(25), token).ConfigureAwait(false);
        }
    }

    /// <summary>Retains observed caller cancellation before any teardown operation can fail.</summary>
    /// <param name="failures">The same attempt's sticky detached diagnostic latch.</param>
    /// <param name="cleanup">Whether this attempt performs account cleanup rather than preparation.</param>
    /// <param name="operation">The attempt's existing closed account operation.</param>
    /// <param name="token">The original caller token, observed without changing rejection priority.</param>
    /// <param name="observedCode">Previously selected terminal unit data, or null.</param>
    /// <param name="observedStatus">Previously selected terminal unit data, or null.</param>
    /// <param name="dbusCategory">Previously retained closed start-error data, or null.</param>
    /// <remarks>No token, timer, native action or outcome is changed; an earlier fault remains first.</remarks>
    internal static void CaptureCallerCancellationBeforeTeardown(LinuxAccountFailureLatch failures,
        bool cleanup, LinuxRunAccountOperation operation, CancellationToken token,
        int? observedCode = null, int? observedStatus = null, LinuxSystemdStartError? dbusCategory = null)
    {
        if (token.IsCancellationRequested)
            failures.Capture(cleanup ? LinuxAccountPreparationStage.CleanupUtility
                : LinuxAccountPreparationStage.UtilityExecute, LinuxAccountUtilityStage.BeginTeardown,
                operation, new OperationCanceledException(token), observedCode, observedStatus, dbusCategory);
    }

    /// <summary>Checks actual start and stop task joins independently from procedure success.</summary>
    /// <param name="startAttempted">Whether this utility attempted its retained pending start.</param>
    /// <param name="pending">The same coordinator that owns the actual start and stop tasks.</param>
    /// <returns>True when no start was attempted, or both actual start and stop tasks have completed.</returns>
    /// <remarks>A failed procedure may still be fully joined for safe rollback; group emptiness remains separate.</remarks>
    internal static bool StartStopTasksJoined(bool startAttempted, SupervisionPendingStart pending) =>
        !startAttempted || pending.Snapshot is { StartJoined: true, StopJoined: true };

    /// <summary>Copies bounded numeric data only from a selected, initialized terminal unit sample.</summary>
    /// <remarks>This data predicate establishes neither successful utility execution nor physical exit.</remarks>
    internal static (int? Code, int? Status) ObserveTerminalData(LinuxUnitProperties? value, LinuxUnitName selected)
    {
        if (value is null || selected is null || value.Id != selected.Value || value.LoadState != "loaded"
            || value.MainPid != 0 || value.ExecMainPid == 0 || value.ExecMainCode is < 1 or > 6
            || value.ExecMainStatus is < 0 or > 255
            || !((value.ActiveState == "active" && value.SubState == "exited")
                || (value.ActiveState == "inactive" && value.SubState == "dead")
                || (value.ActiveState == "failed" && value.SubState == "failed"))) return (null, null);
        return (value.ExecMainCode, value.ExecMainStatus);
    }

    /// <summary>Validates detached empty-group sample shape; it cannot prove unit settlement or native exit.</summary>
    internal static bool GroupEmpty(LinuxCgroupSample value)
    {
        if (value is null) throw LinuxSystemdBackend.InvalidControl();
        if (!value.Exists)
        {
            if (value.Populated is not null || value.Frozen is not null || value.DeviceMajor is not null
                || value.DeviceMinor is not null || value.KernelInode is not null) throw LinuxSystemdBackend.InvalidControl();
            return true;
        }
        if (value.Populated is null || value.Frozen is null || value.DeviceMajor is null || value.DeviceMinor is null
            || value.KernelInode is null or 0) throw LinuxSystemdBackend.InvalidControl();
        return value.Populated == false && value.Frozen == false;
    }

    private static void RequireOwner(LinuxOwnerActivation owner, bool cleanup, CancellationToken token)
    {
        if (cleanup) owner.RequireCleanup(token);
        else owner.RequireActive(token);
    }
}
