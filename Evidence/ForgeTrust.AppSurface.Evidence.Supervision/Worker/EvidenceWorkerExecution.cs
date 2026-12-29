using System.Runtime.ExceptionServices;
using ForgeTrust.AppSurface.Evidence.Supervision;

namespace ForgeTrust.AppSurface.Evidence.Contracts;

/// <summary>
/// Consumer-owned supervision operations required to stop work independently of a caller's
/// already-cancelled stage token. Implementations must acknowledge descendant and pump exit.
/// </summary>
internal interface IEvidenceExecutionSupervisor : IEvidenceArmedWorker
{
    /// <summary>Gets whether the original process and deadline still permit final collection after admission closes.</summary>
    bool HasCurrentCollectionLease { get; }

    /// <summary>Closes admission for new stages, child launches, and artifact writes.</summary>
    void CloseAdmission();

    /// <summary>Requests stop using a fresh host-owned token.</summary>
    ValueTask RequestStopAsync(CancellationToken stoppingToken);

    /// <summary>Waits for all supervisor-owned children and output pumps to acknowledge exit.</summary>
    ValueTask WaitForOwnedExitAsync(CancellationToken stoppingToken);
}

/// <summary>Outcome of one bounded callback stage.</summary>
internal enum EvidenceWorkerStageOutcome
{
    Passed,
    Failed,
    TimedOut,
    Cancelled,
    Rejected,
}

/// <summary>Stable, secret-free terminal failure codes retained for the run's lifetime.</summary>
internal enum EvidenceWorkerTerminalCode
{
    None,
    StageFailed,
    DeadlineExceeded,
    CallerCancelled,
    CleanupFailed,
    AdmissionClosed,
}

/// <summary>Test-only interruption thrown by the fatal-path seam and allowed to escape unchanged.</summary>
internal sealed class EvidenceWorkerTestInterruptionException(string message) : Exception(message);

/// <summary>
/// Runs callbacks away from the deadline-control thread, tracks all admitted owned work,
/// and applies the common stop/join-or-fail-stop rule. The cleanup allowance is cumulative
/// across stopping and serial disposal.
/// Completion is accepted only before the monotonic deadline, even when timer delivery is delayed.
/// </summary>
internal sealed class EvidenceWorkerExecution
{
    /// <summary>Terminal reason when an owned callback or write outlives the stopping grace.</summary>
    internal const string CallbackGraceExpired =
        "Owned Evidence callback or write remained active after its bounded grace.";

    private readonly object _gate = new();
    private readonly IEvidenceExecutionSupervisor _supervisor;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _jobAllowance;
    private readonly TimeSpan _cleanupAllowance;
    private readonly TimeSpan _stoppingAllowance;
    private readonly TimeSpan _collectionReserve;
    private readonly Func<string, Exception> _fatalTermination;
    private readonly string _runId;
    private readonly List<Task> _ownedWork = [];
    private readonly List<Func<CancellationToken, ValueTask>> _disposers = [];
    private Task? _stopAndJoinTask;
    private readonly long _startedAt;
    private long? _cleanupStartedAt;
    private readonly HashSet<StageCancellationLifetime> _activeStages = [];
    private EvidenceWorkerTerminalCode _terminalCode;
    private Exception? _terminalException;
    private bool _admissionClosed;
    private bool _cleanupStarted;
    private Task<bool>? _cleanupTask;
    private bool _cleanupFinished;
    private bool _cleanupSucceeded = true;
    private bool _ownedExitEstablished;
    private bool _collectionStarted;
    private bool _collectionCompleted;

    /// <summary>Keeps a stage token source alive while a reserved stop call cancels it outside lifecycle locks.</summary>
    /// <remarks>Stage completion and stop cancellation release independent ownership claims; disposal occurs after both.</remarks>
    internal sealed class StageCancellationLifetime
    {
        private readonly object _gate = new();
        private readonly CancellationTokenSource _source;
        private bool _stageReleased;
        private bool _stopOwnsLifetime;
        private bool _disposed;

        /// <summary>Wraps the linked token source created for one admitted stage.</summary>
        /// <param name="source">The original stage source, never shared with another stage.</param>
        internal StageCancellationLifetime(CancellationTokenSource source)
        {
            _source = source;
        }

        /// <summary>Gets the stage's original cancellation token while its lifetime remains retained.</summary>
        internal CancellationToken Token => _source.Token;

        /// <summary>Reserves the source for the one stop sequence before cancellation is dispatched.</summary>
        internal void AcquireStopLease()
        {
            lock (_gate)
            {
                if (_stageReleased || _stopOwnsLifetime || _disposed)
                    throw new InvalidOperationException("Stage cancellation lifetime is no longer available.");
                _stopOwnsLifetime = true;
            }
        }

        /// <summary>Releases the stage's ownership and disposes only when no stop lease remains.</summary>
        internal void ReleaseStage()
        {
            bool dispose;
            lock (_gate)
            {
                _stageReleased = true;
                dispose = MarkDisposedIfReleased();
            }
            if (dispose) _source.Dispose();
        }

        /// <summary>Cancels outside the lifecycle lock, then releases the stop's ownership even if callbacks fail.</summary>
        internal void CancelAndReleaseStopLease()
        {
            try { _source.Cancel(); }
            finally
            {
                bool dispose;
                lock (_gate)
                {
                    _stopOwnsLifetime = false;
                    dispose = MarkDisposedIfReleased();
                }
                if (dispose) _source.Dispose();
            }
        }

        private bool MarkDisposedIfReleased()
        {
            if (!_stageReleased || _stopOwnsLifetime || _disposed) return false;
            _disposed = true;
            return true;
        }
    }

    /// <summary>Creates a lifecycle with a monotonic job allowance and bounded teardown settings.</summary>
    /// <param name="supervisor">An armed consumer supervisor whose run identity remains current.</param>
    /// <param name="timeProvider">Clock and timer provider shared with deterministic tests.</param>
    /// <param name="jobRemaining">Monotonic duration remaining in the protected outer job at the sampled timestamp.</param>
    /// <param name="cleanupAllowance">Cumulative stop and disposal allowance, at most ten minutes.</param>
    /// <param name="stoppingAllowance">Stop/join portion of cleanup, at most thirty seconds.</param>
    /// <param name="fatalTermination">Test-only fatal interruption seam; production callers omit this argument.</param>
    /// <param name="collectionReserve">Protected final collection time reserved from stopping and disposal, at most sixty seconds.</param>
    /// <param name="jobAllowanceSampledAt">Original timestamp for the supplied allowance, or now for local callers.</param>
    internal EvidenceWorkerExecution(
        IEvidenceExecutionSupervisor supervisor,
        TimeProvider timeProvider,
        TimeSpan jobRemaining,
        TimeSpan cleanupAllowance,
        TimeSpan stoppingAllowance,
        Func<string, Exception>? fatalTermination = null,
        TimeSpan collectionReserve = default,
        long? jobAllowanceSampledAt = null)
    {
        ArgumentNullException.ThrowIfNull(supervisor);
        ArgumentNullException.ThrowIfNull(timeProvider);
        if (!supervisor.IsArmed || string.IsNullOrWhiteSpace(supervisor.RunId))
        {
            throw new ArgumentException("An armed worker with a run identity is required.", nameof(supervisor));
        }

        var now = timeProvider.GetTimestamp();
        _startedAt = jobAllowanceSampledAt ?? now;
        var elapsed = timeProvider.GetElapsedTime(_startedAt, now);
        if (elapsed < TimeSpan.Zero || elapsed >= jobRemaining
            || cleanupAllowance <= TimeSpan.Zero || cleanupAllowance > EvidenceRunBudgetLimits.Cleanup
            || stoppingAllowance <= TimeSpan.Zero || stoppingAllowance > EvidenceRunBudgetLimits.Stopping
            || stoppingAllowance > cleanupAllowance
            || collectionReserve < TimeSpan.Zero || collectionReserve > EvidenceRunBudgetLimits.Collection
            || collectionReserve >= jobRemaining - elapsed)
        {
            throw new ArgumentOutOfRangeException(nameof(cleanupAllowance), "Worker lifecycle budgets are outside their protected bounds.");
        }

        _supervisor = supervisor;
        _runId = supervisor.RunId;
        _timeProvider = timeProvider;
        _jobAllowance = jobRemaining;
        _cleanupAllowance = cleanupAllowance;
        _stoppingAllowance = stoppingAllowance;
        _collectionReserve = collectionReserve;
        _fatalTermination = fatalTermination ?? FatalTermination;
    }

    /// <summary>Gets the immutable first terminal code; None means the run remains eligible to proceed.</summary>
    internal EvidenceWorkerTerminalCode TerminalCode { get { lock (_gate) return _terminalCode; } }

    /// <summary>Gets the first terminal exception for internal control flow; its message is never surfaced.</summary>
    internal Exception? TerminalException { get { lock (_gate) return _terminalException; } }

    /// <summary>Gets whether new stages, owned work, and writes have been closed.</summary>
    internal bool IsAdmissionClosed { get { lock (_gate) return _admissionClosed; } }

    /// <summary>Gets whether callbacks, tracked writes/pumps, and supervisor-owned work have all acknowledged exit.</summary>
    internal bool OwnWorkStopped { get { lock (_gate) return _ownedExitEstablished && _ownedWork.All(static task => task.IsCompleted); } }

    /// <summary>Requires physical owned exit and the joined pre-disposal cleanup phase.</summary>
    /// <remarks>
    /// Only StopAndDisposeAsync enters this phase after the supervisor exit receipt and all admitted
    /// callbacks, writes and pumps have joined. A running registered disposer may check this guard;
    /// OwnWorkStopped also includes that disposer and therefore cannot be used from inside it.
    /// This guard grants no application, producer, admission or collection capability.
    /// </remarks>
    internal void RequireJoinedCleanupPhase()
    {
        lock (_gate)
        {
            if (!_admissionClosed || !_ownedExitEstablished || !_cleanupStarted)
                throw new EvidenceAdmissionException("ASEVD410", "Owned work has not entered joined cleanup.");
        }
    }

    /// <summary>Gets whether the cumulative teardown phase has completed successfully.</summary>
    internal bool CleanupCompleted { get { lock (_gate) return _cleanupFinished && _cleanupSucceeded; } }

    /// <summary>Gets whether bounded final collection completed successfully.</summary>
    internal bool CollectionCompleted { get { lock (_gate) return _collectionCompleted; } }

    /// <summary>Optional test signal completed after a late fault is observed.</summary>
    /// <remarks>Set before starting the operation. The signal carries no exception data and cannot establish owned exit.</remarks>
    internal TaskCompletionSource? LateFaultObservedForTests { get; set; }

    /// <summary>Closes admission to new work and records a stage failure if no earlier terminal cause exists.</summary>
    /// <remarks>The caller remains responsible for revoking any admission capability it holds.</remarks>
    internal void LatchFailure() => Latch(EvidenceWorkerTerminalCode.StageFailed, null);

    /// <summary>Latches a host-selected terminal cause, closes work admission, and stops/joins owned work.</summary>
    internal ValueTask RequestTerminalStopAsync(EvidenceWorkerTerminalCode code, CancellationToken callerCancellationToken = default)
    {
        if (code == EvidenceWorkerTerminalCode.None) throw new ArgumentOutOfRangeException(nameof(code));
        if (callerCancellationToken.IsCancellationRequested)
        {
            return StopAndJoinAsync(EvidenceWorkerTerminalCode.CallerCancelled, new OperationCanceledException(callerCancellationToken));
        }
        return StopAndJoinAsync(code, null);
    }

    /// <summary>Registers a serial, reverse-ownership-order disposer before terminal shutdown.</summary>
    internal bool RegisterDisposer(Func<CancellationToken, ValueTask> disposer)
    {
        ArgumentNullException.ThrowIfNull(disposer);
        lock (_gate)
        {
            if (_admissionClosed || _cleanupStarted)
            {
                return false;
            }

            _disposers.Add(disposer);
            return true;
        }
    }

    /// <summary>
    /// Tracks an already admitted child, pump, or write until its real task settles.
    /// The callback itself is dispatched with Task.Run, including synchronous work before its first await.
    /// </summary>
    internal Task? TrackOwnedWork(Func<CancellationToken, ValueTask> work, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        lock (_gate)
        {
            if (_admissionClosed || _terminalCode != EvidenceWorkerTerminalCode.None || !HasCurrentArmedLease())
            {
                return null;
            }

            var task = Task.Run(async () => await work(cancellationToken).ConfigureAwait(false), CancellationToken.None);
            _ownedWork.Add(task);
            return task;
        }
    }

    /// <summary>Runs one callback against its own deadline and caller cancellation.</summary>
    internal async ValueTask<(EvidenceWorkerStageOutcome Outcome, T? Value)> ExecuteAsync<T>(
        EvidenceRunStage stage,
        TimeSpan deadline,
        Func<CancellationToken, ValueTask<T>> callback,
        CancellationToken callerCancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(callback);
        if (deadline <= TimeSpan.Zero || !StageDeadlineAllowed(stage, deadline))
        {
            throw new ArgumentOutOfRangeException(nameof(deadline), "Stage deadline is outside its protected bound.");
        }

        StageCancellationLifetime? stageCancellation = null;
        Task<T>? callbackTask = null;
        long stageStartedAt = 0;
        EvidenceWorkerTerminalCode rejectedCode = EvidenceWorkerTerminalCode.None;
        lock (_gate)
        {
            if (callerCancellationToken.IsCancellationRequested)
            {
                LatchLocked(EvidenceWorkerTerminalCode.CallerCancelled, new OperationCanceledException(callerCancellationToken));
                _admissionClosed = true;
                rejectedCode = EvidenceWorkerTerminalCode.CallerCancelled;
            }
            else
            {
                if (_admissionClosed || _terminalCode != EvidenceWorkerTerminalCode.None
                    || !HasCurrentArmedLease() || !HasStageBudget(deadline))
                {
                    LatchLocked(EvidenceWorkerTerminalCode.AdmissionClosed, null);
                    _admissionClosed = true;
                    rejectedCode = _terminalCode;
                }
                else
                {
                    stageCancellation = new StageCancellationLifetime(
                        CancellationTokenSource.CreateLinkedTokenSource(callerCancellationToken));
                    _activeStages.Add(stageCancellation);
                    stageStartedAt = _timeProvider.GetTimestamp();
                    callbackTask = Task.Run(async () => await callback(stageCancellation.Token).ConfigureAwait(false), CancellationToken.None);
                    _ownedWork.Add(callbackTask);
                }
            }
        }

        if (callbackTask is null)
        {
            await StopAndJoinAsync(null, null).ConfigureAwait(false);
            return (rejectedCode == EvidenceWorkerTerminalCode.CallerCancelled
                ? EvidenceWorkerStageOutcome.Cancelled
                : EvidenceWorkerStageOutcome.Rejected, default);
        }

        var timeoutTask = DelayForRemainingAsync(Min(Remaining(deadline, stageStartedAt), JobRemaining));
        var cancelTask = Task.Delay(Timeout.InfiniteTimeSpan, _timeProvider, callerCancellationToken);
        var completed = await Task.WhenAny(callbackTask, timeoutTask, cancelTask).ConfigureAwait(false);
        if (completed == callbackTask)
        {
            try
            {
                var value = await callbackTask.ConfigureAwait(false);
                var ownershipTask = JoinAllOwnedWorkAsync();
                var ownershipResult = await Task.WhenAny(ownershipTask, timeoutTask, cancelTask).ConfigureAwait(false);
                if (ownershipResult != ownershipTask)
                {
                    // Stop joins the actual children under its own deadline. The interrupted
                    // wait can still fault independently when those children finish.
                    ObserveLateFault(ownershipTask);
                    var ownershipCause = callerCancellationToken.IsCancellationRequested
                        ? EvidenceWorkerTerminalCode.CallerCancelled
                        : EvidenceWorkerTerminalCode.DeadlineExceeded;
                    Exception ownershipException = ownershipCause == EvidenceWorkerTerminalCode.CallerCancelled
                        ? new OperationCanceledException(callerCancellationToken)
                        : new TimeoutException("Owned Evidence work exceeded the stage deadline.");
                    await StopAndJoinAsync(ownershipCause, ownershipException).ConfigureAwait(false);
                    return (ownershipCause == EvidenceWorkerTerminalCode.CallerCancelled
                        ? EvidenceWorkerStageOutcome.Cancelled
                        : EvidenceWorkerStageOutcome.TimedOut, default);
                }

                await ownershipTask.ConfigureAwait(false);
                if (Remaining(deadline, stageStartedAt) <= TimeSpan.Zero || JobRemaining <= TimeSpan.Zero)
                {
                    var timeout = new TimeoutException("Evidence stage deadline exceeded.");
                    await StopAndJoinAsync(EvidenceWorkerTerminalCode.DeadlineExceeded, timeout).ConfigureAwait(false);
                    return (EvidenceWorkerStageOutcome.TimedOut, default);
                }

                if (callerCancellationToken.IsCancellationRequested)
                {
                    await StopAndJoinAsync(EvidenceWorkerTerminalCode.CallerCancelled, new OperationCanceledException(callerCancellationToken)).ConfigureAwait(false);
                    return (EvidenceWorkerStageOutcome.Cancelled, default);
                }

                if (GetStagePublicationRejection(deadline, stageStartedAt, callerCancellationToken) is { } rejected)
                {
                    await StopAndJoinAsync(null, null).ConfigureAwait(false);
                    return (rejected, default);
                }

                return (EvidenceWorkerStageOutcome.Passed, value);
            }
            catch (OperationCanceledException ex) when (callerCancellationToken.IsCancellationRequested)
            {
                await StopAndJoinAsync(EvidenceWorkerTerminalCode.CallerCancelled, ex).ConfigureAwait(false);
                return (EvidenceWorkerStageOutcome.Cancelled, default);
            }
            catch (Exception ex) when (IsRecoverableException(ex))
            {
                await StopAndJoinAsync(EvidenceWorkerTerminalCode.StageFailed, ex).ConfigureAwait(false);
                return (EvidenceWorkerStageOutcome.Failed, default);
            }
            finally
            {
                ReleaseStage(stageCancellation!);
            }
        }

        var cause = callerCancellationToken.IsCancellationRequested
            ? EvidenceWorkerTerminalCode.CallerCancelled
            : EvidenceWorkerTerminalCode.DeadlineExceeded;
        Exception cancellation = cause == EvidenceWorkerTerminalCode.CallerCancelled
            ? new OperationCanceledException(callerCancellationToken)
            : new TimeoutException("Evidence stage deadline exceeded.");
        ObserveLateFault(callbackTask);
        try { await StopAndJoinAsync(cause, cancellation).ConfigureAwait(false); }
        finally { ReleaseStage(stageCancellation!); }
        return (cause == EvidenceWorkerTerminalCode.CallerCancelled ? EvidenceWorkerStageOutcome.Cancelled : EvidenceWorkerStageOutcome.TimedOut, default);
    }

    /// <summary>Returns null only when the joined stage may publish its result.</summary>
    /// <remarks>The lease check can take time. Recheck the deadline and cancellation under the same lock,
    /// preserving the first terminal cause and giving an expired deadline precedence over cancellation.</remarks>
    private EvidenceWorkerStageOutcome? GetStagePublicationRejection(TimeSpan deadline, long stageStartedAt,
        CancellationToken callerCancellationToken)
    {
        lock (_gate)
        {
            var staleLease = !HasCurrentArmedLease();
            if (Remaining(deadline, stageStartedAt) <= TimeSpan.Zero || JobRemaining <= TimeSpan.Zero)
            {
                LatchLocked(EvidenceWorkerTerminalCode.DeadlineExceeded, new TimeoutException("Evidence stage deadline exceeded."));
            }
            else if (callerCancellationToken.IsCancellationRequested)
            {
                LatchLocked(EvidenceWorkerTerminalCode.CallerCancelled, new OperationCanceledException(callerCancellationToken));
            }

            if (staleLease && _terminalCode == EvidenceWorkerTerminalCode.None)
                LatchLocked(EvidenceWorkerTerminalCode.AdmissionClosed, null);

            if (_terminalCode == EvidenceWorkerTerminalCode.None && !_admissionClosed) return null;
            return _terminalCode switch
            {
                EvidenceWorkerTerminalCode.CallerCancelled => EvidenceWorkerStageOutcome.Cancelled,
                EvidenceWorkerTerminalCode.AdmissionClosed => EvidenceWorkerStageOutcome.Rejected,
                EvidenceWorkerTerminalCode.DeadlineExceeded => EvidenceWorkerStageOutcome.TimedOut,
                _ => EvidenceWorkerStageOutcome.Failed,
            };
        }
    }

    /// <summary>
    /// Joins owned work and runs registered disposers once, serially in reverse order.
    /// Concurrent and subsequent callers share the original cleanup task and its result.
    /// </summary>
    internal ValueTask<bool> StopAndDisposeAsync()
    {
        Task<bool> cleanupTask;
        lock (_gate)
        {
            _cleanupTask ??= StopAndDisposeCoreAsync();
            cleanupTask = _cleanupTask;
        }

        return new ValueTask<bool>(cleanupTask);
    }

    private async Task<bool> StopAndDisposeCoreAsync()
    {
        await StopAndJoinAsync(null, null).ConfigureAwait(false);
        RequireOwnedWorkSettled();

        Func<CancellationToken, ValueTask>[] disposers;
        lock (_gate)
        {
            _cleanupStarted = true;
            disposers = _disposers.AsEnumerable().Reverse().ToArray();
        }

        foreach (var disposer in disposers)
        {
            var remaining = CleanupRemaining;
            if (remaining <= TimeSpan.Zero) throw _fatalTermination("Evidence cleanup budget exhausted.");
            using var disposeCancellation = new CancellationTokenSource(remaining, _timeProvider);
            var disposeTask = Task.Run(async () => await disposer(disposeCancellation.Token).ConfigureAwait(false), CancellationToken.None);
            lock (_gate) _ownedWork.Add(disposeTask);
            if (await Task.WhenAny(disposeTask, DelayForRemainingAsync(remaining)).ConfigureAwait(false) != disposeTask)
            {
                ObserveLateFault(disposeTask);
                throw _fatalTermination("Evidence cleanup did not settle within its budget.");
            }

            try { await disposeTask.ConfigureAwait(false); }
            catch (Exception ex) when (IsRecoverableException(ex))
            {
                lock (_gate) _cleanupSucceeded = false;
                Latch(EvidenceWorkerTerminalCode.CleanupFailed, ex);
            }

            if (CleanupRemaining <= TimeSpan.Zero)
            {
                throw _fatalTermination("Evidence cleanup completed after its budget expired.");
            }
        }

        lock (_gate) _cleanupFinished = true;
        return TerminalCode == EvidenceWorkerTerminalCode.None;
    }

    /// <summary>
    /// Runs bounded final collection after owned work has stopped and cleanup has completed.
    /// A pre-existing terminal failure may still produce a collected failure result. A Passed
    /// outcome means collection completed; it does not clear the terminal cause or restore eligibility.
    /// Collection cannot register new owned work or reopen stage admission.
    /// Caller cancellation is checked even when the linked collector task finishes first.
    /// </summary>
    internal async ValueTask<(EvidenceWorkerStageOutcome Outcome, T? Value)> CollectAsync<T>(
        TimeSpan deadline,
        Func<CancellationToken, ValueTask<T>> collector,
        CancellationToken callerCancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(collector);
        if (deadline <= TimeSpan.Zero || deadline > EvidenceRunBudgetLimits.Collection)
            throw new ArgumentOutOfRangeException(nameof(deadline), "Collection deadline is outside its protected bound.");
        if (callerCancellationToken.IsCancellationRequested)
        {
            Latch(EvidenceWorkerTerminalCode.CallerCancelled, new OperationCanceledException(callerCancellationToken));
            return (EvidenceWorkerStageOutcome.Cancelled, default);
        }

        EvidenceWorkerTerminalCode terminalCodeAtCollectionStart;
        long collectionStartedAt;
        TimeSpan collectionAllowance;
        lock (_gate)
        {
            if (!_ownedExitEstablished || !_cleanupFinished || _collectionStarted || !HasCurrentCollectionLease())
                return (EvidenceWorkerStageOutcome.Rejected, default);
            collectionStartedAt = _timeProvider.GetTimestamp();
            var jobRemaining = RemainingAt(_jobAllowance, _startedAt, collectionStartedAt);
            if (jobRemaining < deadline) return (EvidenceWorkerStageOutcome.Rejected, default);
            collectionAllowance = Min(deadline, jobRemaining - _stoppingAllowance);
            if (collectionAllowance <= TimeSpan.Zero) return (EvidenceWorkerStageOutcome.Rejected, default);
            _collectionStarted = true;
            terminalCodeAtCollectionStart = _terminalCode;
        }

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(callerCancellationToken);
        var task = Task.Run(async () => await collector(cancellation.Token).ConfigureAwait(false), CancellationToken.None);
        lock (_gate) _ownedWork.Add(task);
        var timeout = DelayForRemainingAsync(Remaining(collectionAllowance, collectionStartedAt));
        var caller = Task.Delay(Timeout.InfiniteTimeSpan, _timeProvider, callerCancellationToken);
        var completed = await Task.WhenAny(task, timeout, caller).ConfigureAwait(false);
        if (completed != task || callerCancellationToken.IsCancellationRequested
            || Remaining(collectionAllowance, collectionStartedAt) <= TimeSpan.Zero || JobRemaining <= TimeSpan.Zero)
        {
            var cause = callerCancellationToken.IsCancellationRequested
                ? EvidenceWorkerTerminalCode.CallerCancelled
                : EvidenceWorkerTerminalCode.DeadlineExceeded;
            Latch(cause, cause == EvidenceWorkerTerminalCode.CallerCancelled
                ? new OperationCanceledException(callerCancellationToken)
                : new TimeoutException("Evidence collection deadline exceeded."));
            var cancelTask = Task.Run(cancellation.Cancel, CancellationToken.None);
            var grace = Min(_stoppingAllowance, JobRemaining);
            var graceStartedAt = _timeProvider.GetTimestamp();
            var settlement = Task.WhenAll(task, cancelTask);
            if (!await WaitWithinStopDeadlineAsync(settlement, graceStartedAt, grace).ConfigureAwait(false))
                throw _fatalTermination("Evidence collection did not settle within its bounded grace.");
            // An interrupted collection has already failed. Preserve its original terminal cause.
            _ = await JoinSucceededAsync(settlement).ConfigureAwait(false);
            return (cause == EvidenceWorkerTerminalCode.CallerCancelled ? EvidenceWorkerStageOutcome.Cancelled : EvidenceWorkerStageOutcome.TimedOut, default);
        }

        try
        {
            var value = await task.ConfigureAwait(false);
            lock (_gate)
            {
                var stateAndLeaseAreCurrent = _terminalCode == terminalCodeAtCollectionStart && HasCurrentCollectionLease();
                if (Remaining(collectionAllowance, collectionStartedAt) <= TimeSpan.Zero || JobRemaining <= TimeSpan.Zero)
                {
                    LatchLocked(EvidenceWorkerTerminalCode.DeadlineExceeded, new TimeoutException("Evidence collection deadline exceeded."));
                    return (EvidenceWorkerStageOutcome.TimedOut, default);
                }
                if (callerCancellationToken.IsCancellationRequested)
                {
                    LatchLocked(EvidenceWorkerTerminalCode.CallerCancelled, new OperationCanceledException(callerCancellationToken));
                    return (EvidenceWorkerStageOutcome.Cancelled, default);
                }
                if (!stateAndLeaseAreCurrent)
                {
                    if (_terminalCode == EvidenceWorkerTerminalCode.None) LatchLocked(EvidenceWorkerTerminalCode.AdmissionClosed, null);
                    return (EvidenceWorkerStageOutcome.Failed, default);
                }
                _collectionCompleted = true;
            }
            return (EvidenceWorkerStageOutcome.Passed, value);
        }
        catch (OperationCanceledException) when (callerCancellationToken.IsCancellationRequested)
        {
            Latch(EvidenceWorkerTerminalCode.CallerCancelled, new OperationCanceledException(callerCancellationToken));
            return (EvidenceWorkerStageOutcome.Cancelled, default);
        }
        catch (Exception ex) when (IsRecoverableException(ex))
        {
            Latch(EvidenceWorkerTerminalCode.StageFailed, ex);
            return (EvidenceWorkerStageOutcome.Failed, default);
        }
    }

    private ValueTask StopAndJoinAsync(EvidenceWorkerTerminalCode? code, Exception? cause)
    {
        TaskCompletionSource completion;
        Task[] tasks;
        lock (_gate)
        {
            if (code is EvidenceWorkerTerminalCode terminalCode) LatchLocked(terminalCode, cause);
            _admissionClosed = true;
            if (_stopAndJoinTask is { } existing) return new ValueTask(existing);
            _cleanupStartedAt ??= _timeProvider.GetTimestamp();
            tasks = _ownedWork.ToArray();
            completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _stopAndJoinTask = completion.Task;
        }

        _ = CompleteStopAndJoinAsync(completion, tasks);
        return new ValueTask(completion.Task);
    }

    private async Task CompleteStopAndJoinAsync(TaskCompletionSource completion, Task[] tasks)
    {
        try
        {
            await StopAndJoinCoreAsync(tasks).ConfigureAwait(false);
            completion.TrySetResult();
        }
        catch (OperationCanceledException error) { completion.TrySetCanceled(error.CancellationToken); }
        catch (Exception error) { completion.TrySetException(error); }
    }

    private async Task StopAndJoinCoreAsync(Task[] tasks)
    {
        var grace = Min(_stoppingAllowance, Min(CleanupRemaining, JobRemaining));
        if (grace <= TimeSpan.Zero) throw _fatalTermination("Evidence stopping budget exhausted.");
        var stopStartedAt = _timeProvider.GetTimestamp();

        var closeTask = Task.Run(_supervisor.CloseAdmission, CancellationToken.None);
        StageCancellationLifetime[] activeStages;
        lock (_gate)
        {
            activeStages = _activeStages.ToArray();
            foreach (var stage in activeStages) stage.AcquireStopLease();
        }
        var cancelTask = Task.WhenAll(activeStages.Select(stage =>
            Task.Run(stage.CancelAndReleaseStopLease, CancellationToken.None)));
        using var stoppingCancellation = new CancellationTokenSource(grace, _timeProvider);
        var admissionClosure = Task.WhenAll(closeTask, cancelTask);
        if (!await WaitWithinStopDeadlineAsync(admissionClosure, stopStartedAt, grace).ConfigureAwait(false))
        {
            throw _fatalTermination("Evidence admission did not close within its bounded stopping grace.");
        }

        if (!await JoinSucceededAsync(admissionClosure).ConfigureAwait(false))
        {
            throw _fatalTermination("Evidence admission could not be closed safely.");
        }

        var requestTask = Task.Run(async () => await _supervisor.RequestStopAsync(stoppingCancellation.Token).ConfigureAwait(false), CancellationToken.None);
        if (!await WaitWithinStopDeadlineAsync(requestTask, stopStartedAt, grace).ConfigureAwait(false))
        {
            throw _fatalTermination("Evidence stop request did not settle within its bounded grace.");
        }

        try { await requestTask.ConfigureAwait(false); }
        catch (Exception ex) when (IsRecoverableException(ex))
        {
            Latch(EvidenceWorkerTerminalCode.CleanupFailed, ex);
            throw _fatalTermination("Evidence supervisor could not request owned-work stop.");
        }

        var exitTask = Task.Run(async () => await _supervisor.WaitForOwnedExitAsync(stoppingCancellation.Token).ConfigureAwait(false), CancellationToken.None);
        try
        {
            var callbackJoins = Task.WhenAll(tasks.Select(SettleIgnoringCallbackFailureAsync));
            if (!await WaitWithinStopDeadlineAsync(callbackJoins, stopStartedAt, grace).ConfigureAwait(false))
                throw _fatalTermination(CallbackGraceExpired);
            await callbackJoins.ConfigureAwait(false);
        }
        catch
        {
            // Exit runs concurrently. A failed callback join leaves no caller to await its result.
            ObserveLateFault(exitTask);
            throw;
        }

        if (!await WaitWithinStopDeadlineAsync(exitTask, stopStartedAt, grace).ConfigureAwait(false))
        {
            throw _fatalTermination("Evidence supervisor did not acknowledge owned-work exit within its bounded grace.");
        }

        try { await exitTask.ConfigureAwait(false); }
        catch (Exception ex) when (IsRecoverableException(ex))
        {
            throw _fatalTermination("Evidence supervisor failed to acknowledge owned-work exit.");
        }

        lock (_gate) _ownedExitEstablished = true;
    }

    private async Task<bool> WaitWithinStopDeadlineAsync(Task task, long startedAt, TimeSpan allowance)
    {
        var remaining = Remaining(allowance, startedAt);
        if (remaining > TimeSpan.Zero
            && await Task.WhenAny(task, DelayForRemainingAsync(remaining)).ConfigureAwait(false) == task
            && Remaining(allowance, startedAt) > TimeSpan.Zero)
            return true;
        ObserveLateFault(task);
        return false;
    }

    private void ObserveLateFault(Task task) =>
        _ = task.ContinueWith(static (completed, signal) =>
        {
            _ = completed.Exception;
            ((TaskCompletionSource?)signal)?.TrySetResult();
        }, LateFaultObservedForTests, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    private static async Task<bool> JoinSucceededAsync(Task join)
    {
        try
        {
            await join.ConfigureAwait(false);
            return true;
        }
        catch (Exception error) when (IsRecoverableException(error))
        {
            // Await exposes one failure. Cancel can aggregate several callbacks, and a
            // recoverable failure must never hide a fatal fault in another participant.
            if (join.Exception is { } failures)
            {
                foreach (var failure in failures.Flatten().InnerExceptions)
                    if (!IsRecoverableException(failure)) ExceptionDispatchInfo.Throw(failure);
            }
            return false;
        }
    }

    private Task DelayForRemainingAsync(TimeSpan remaining)
    {
        // Task.Delay truncates fractional milliseconds. Round its notification upward; the
        // monotonic completion checks still enforce the original, unrounded allowance.
        var fractionalTicks = remaining.Ticks % TimeSpan.TicksPerMillisecond;
        var timerDelay = fractionalTicks == 0 ? remaining
            : remaining + TimeSpan.FromTicks(TimeSpan.TicksPerMillisecond - fractionalTicks);
        return Task.Delay(timerDelay, _timeProvider, CancellationToken.None);
    }

    private async Task JoinAllOwnedWorkAsync()
    {
        while (true)
        {
            Task[] tasks;
            lock (_gate)
            {
                tasks = _ownedWork.ToArray();
                if (tasks.All(static task => task.IsCompleted))
                {
                    foreach (var task in tasks) task.GetAwaiter().GetResult();
                    return;
                }
            }

            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
    }

    private static async Task SettleIgnoringCallbackFailureAsync(Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch (Exception ex) when (IsRecoverableException(ex)) { /* A faulted callback is settled; its stage outcome already latched failure. */ }
    }

    private void RequireOwnedWorkSettled()
    {
        Task[] tasks;
        lock (_gate) tasks = _ownedWork.ToArray();
        if (tasks.Any(static task => !task.IsCompleted))
            throw _fatalTermination("Owned Evidence work remained active before cleanup.");
    }

    private void Latch(EvidenceWorkerTerminalCode code, Exception? exception)
    {
        lock (_gate) LatchLocked(code, exception);
    }

    private void LatchLocked(EvidenceWorkerTerminalCode code, Exception? exception)
    {
        if (_terminalCode == EvidenceWorkerTerminalCode.None)
        {
            _terminalCode = code;
            _terminalException = exception;
            _admissionClosed = true;
        }
    }

    private void ReleaseStage(StageCancellationLifetime stage)
    {
        lock (_gate) _activeStages.Remove(stage);
        stage.ReleaseStage();
    }

    // Called under _gate so both sides describe the same monotonic instant.
    private bool HasStageBudget(TimeSpan deadline)
    {
        var now = _timeProvider.GetTimestamp();
        return RemainingAt(_jobAllowance, _startedAt, now)
            >= deadline + CleanupRemainingAt(now) + _collectionReserve;
    }

    private TimeSpan JobRemaining => Remaining(_jobAllowance, _startedAt);
    private TimeSpan CleanupRemaining
    {
        get
        {
            lock (_gate)
            {
                return CleanupRemainingAt(_timeProvider.GetTimestamp());
            }
        }
    }

    private TimeSpan CleanupRemainingAt(long now)
    {
        var remainingForCleanup = RemainingAt(_jobAllowance, _startedAt, now) - _collectionReserve;
        if (remainingForCleanup <= TimeSpan.Zero) return TimeSpan.Zero;
        return _cleanupStartedAt is long started
            ? Min(RemainingAt(_cleanupAllowance, started, now), remainingForCleanup)
            : Min(_cleanupAllowance, remainingForCleanup);
    }

    private TimeSpan Remaining(TimeSpan allowance, long started)
        => RemainingAt(allowance, started, _timeProvider.GetTimestamp());

    private TimeSpan RemainingAt(TimeSpan allowance, long started, long now)
    {
        var elapsed = _timeProvider.GetElapsedTime(started, now);
        return elapsed >= allowance ? TimeSpan.Zero : allowance - elapsed;
    }

    private static bool StageDeadlineAllowed(EvidenceRunStage stage, TimeSpan deadline) => stage switch
    {
        EvidenceRunStage.Admission => deadline <= EvidenceRunBudgetLimits.Admission,
        EvidenceRunStage.Start => deadline <= EvidenceRunBudgetLimits.Start,
        EvidenceRunStage.Resource or EvidenceRunStage.Producer => true,
        _ => false,
    };

    private static bool IsRecoverableException(Exception exception) => SupervisionCleanup.Recoverable(exception)
        && exception is not EvidenceWorkerTestInterruptionException;
    private static TimeSpan Min(TimeSpan left, TimeSpan right) => left <= right ? left : right;
    private bool HasCurrentCollectionLease() =>
        _supervisor.HasCurrentCollectionLease && string.Equals(_supervisor.RunId, _runId, StringComparison.Ordinal);

    private bool HasCurrentArmedLease() => _supervisor.IsArmed && string.Equals(_supervisor.RunId, _runId, StringComparison.Ordinal);

    private static Exception FatalTermination(string message)
    {
        Environment.FailFast(message);
        return new InvalidOperationException("Environment.FailFast returned unexpectedly.");
    }
}
