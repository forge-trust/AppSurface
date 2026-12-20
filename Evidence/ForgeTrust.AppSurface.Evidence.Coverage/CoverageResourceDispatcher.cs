using System.Collections.ObjectModel;
using System.Runtime.ExceptionServices;

namespace ForgeTrust.AppSurface.Evidence.Coverage;

/// <summary>One planned test-host command admitted by a <see cref="CoverageResourceDispatcher"/>.</summary>
/// <param name="ProjectRank">The already-planned project position, including priority or duration scheduling.</param>
/// <param name="HostRank">The host position within its project, with the default host ordered first.</param>
/// <param name="HostLimit">The maximum number of admitted commands for this project.</param>
/// <param name="Shared">Whether the command consumes one run-wide process slot.</param>
/// <param name="Resources">Resource IDs required by this command. Repeated IDs consume one slot.</param>
internal sealed record CoverageResourceJob(
    int ProjectRank,
    int HostRank,
    int HostLimit,
    bool Shared,
    IReadOnlyList<string> Resources);

/// <summary>A point-in-time view of a command's launch, settlement, and resource-wait events.</summary>
/// <param name="LaunchOrdinal">One-based order of guarded start attempts, or <see langword="null"/> if not started.</param>
/// <param name="StartMs">Monotonic milliseconds from run start when guarded start was entered.</param>
/// <param name="FinishMs">Monotonic milliseconds from run start when its grant was disposed after settlement.</param>
/// <param name="ResourceWaitMs">Milliseconds spent ready while at least one required configured resource was full.</param>
/// <param name="BlockingResources">The ordinally sorted union of configured IDs that blocked this command.</param>
internal sealed record CoverageResourceTiming(
    long? LaunchOrdinal,
    long? StartMs,
    long? FinishMs,
    long? ResourceWaitMs,
    IReadOnlyList<string> BlockingResources);

/// <summary>
/// Atomically admits project-host commands against run-wide, per-project, and configured resource limits.
/// </summary>
/// <remarks>
/// Jobs are considered by their supplied project rank, then host rank, then enqueue order. A job reserves every
/// applicable slot together. A blocked job keeps its position and reserves nothing, so later jobs that fit can pass
/// it. The caller supplies the planned project order, including priority and longest-first decisions.
/// </remarks>
internal sealed class CoverageResourceDispatcher : IDisposable
{
    private readonly object _sync;
    private readonly int _parallelism;
    private readonly TimeProvider _clock;
    private readonly long _started;
    private readonly CancellationToken _cancellationToken;
    private readonly CancellationTokenRegistration _cancellationRegistration;
    private readonly Dictionary<string, ResourceBucket> _capacities = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, int> _projectUsage = [];
    private readonly Dictionary<CoverageResourceJob, JobState> _jobs = new(ReferenceEqualityComparer.Instance);
    private readonly List<JobState> _pending = [];
    private readonly List<GrantState> _grants = [];
    private int _sharedUsage;
    private long _enqueueSequence;
    private long _launchOrdinal;
    private bool _closed;

    /// <summary>Creates a dispatcher for one coverage invocation.</summary>
    /// <param name="parallelism">The run-wide limit for jobs whose <see cref="CoverageResourceJob.Shared"/> value is true.</param>
    /// <param name="capacities">Configured resource capacities. IDs compare with ordinal case-insensitive equality.</param>
    /// <param name="clock">The monotonic clock used for wait and event timings.</param>
    /// <param name="started">The clock timestamp captured at the beginning of the coverage run.</param>
    /// <param name="cancellationToken">Cancellation closes admission and cancels queued work.</param>
    /// <param name="sync">An optional lock shared with process-start and watchdog coordination.</param>
    /// <exception cref="ArgumentOutOfRangeException">The parallelism or a resource capacity is less than one.</exception>
    /// <exception cref="ArgumentException">A capacity ID is empty or duplicated ignoring case.</exception>
    internal CoverageResourceDispatcher(
        int parallelism,
        IReadOnlyDictionary<string, int> capacities,
        TimeProvider clock,
        long started,
        CancellationToken cancellationToken,
        object? sync = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(parallelism, 1);
        ArgumentNullException.ThrowIfNull(capacities);
        ArgumentNullException.ThrowIfNull(clock);

        _parallelism = parallelism;
        _clock = clock;
        _started = started;
        _cancellationToken = cancellationToken;
        _sync = sync ?? new object();

        foreach (var pair in capacities)
        {
            if (string.IsNullOrWhiteSpace(pair.Key))
            {
                throw new ArgumentException("Resource capacity IDs must not be empty.", nameof(capacities));
            }

            ArgumentOutOfRangeException.ThrowIfLessThan(pair.Value, 1, nameof(capacities));
            if (!_capacities.TryAdd(pair.Key, new ResourceBucket(pair.Key, pair.Value)))
            {
                throw new ArgumentException($"Resource capacity ID '{pair.Key}' is duplicated ignoring case.", nameof(capacities));
            }
        }

        if (cancellationToken.CanBeCanceled)
        {
            _cancellationRegistration = cancellationToken.Register(
                static state => ((CoverageResourceDispatcher)state!).Close(), this);
        }
    }

    /// <summary>Returns the largest observed reservation count for each configured resource ID.</summary>
    internal IReadOnlyDictionary<string, int> Peaks
    {
        get
        {
            lock (_sync)
            {
                var snapshot = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var bucket in _capacities.Values)
                {
                    snapshot.Add(bucket.Id, bucket.Peak);
                }

                return new ReadOnlyDictionary<string, int>(snapshot);
            }
        }
    }

    /// <summary>
    /// Adds a complete ready batch before attempting admission and returns one task per job without waiting for a slot.
    /// </summary>
    /// <param name="jobs">All ready host commands in one project phase.</param>
    /// <returns>Tasks that complete when each command receives a grant, or are canceled when admission closes first.</returns>
    /// <exception cref="ArgumentException">A job is invalid or the same object was already enqueued.</exception>
    internal IReadOnlyList<Task<CoverageResourceGrant>> Enqueue(IReadOnlyList<CoverageResourceJob> jobs)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        var validated = new ValidatedJob[jobs.Count];
        for (var index = 0; index < jobs.Count; index++)
        {
            var job = jobs[index] ?? throw new ArgumentException("A batch cannot contain a null job.", nameof(jobs));
            validated[index] = Validate(job);
        }

        if (validated.Length == 0)
        {
            return Array.Empty<Task<CoverageResourceGrant>>();
        }

        var states = validated.Select(item => new JobState(item.Job, item.ResourceIds)).ToArray();
        var granted = new List<GrantState>();
        var canceled = new List<TaskCompletionSource<CoverageResourceGrant>>();
        var tasks = new Task<CoverageResourceGrant>[states.Length];

        lock (_sync)
        {
            var batchJobs = new HashSet<CoverageResourceJob>(ReferenceEqualityComparer.Instance);
            foreach (var state in states)
            {
                if (!batchJobs.Add(state.Job) || _jobs.ContainsKey(state.Job))
                {
                    throw new ArgumentException("Each phase must use a distinct job object for every command.", nameof(jobs));
                }
            }

            var now = _clock.GetTimestamp();
            if (_cancellationToken.IsCancellationRequested)
            {
                CloseUnsafe(now, canceled);
            }

            AccountWaitersUnsafe(now);
            if (_closed)
            {
                for (var index = 0; index < states.Length; index++)
                {
                    canceled.Add(states[index].Completion);
                    tasks[index] = states[index].Completion.Task;
                }
            }
            else
            {
                foreach (var state in states)
                {
                    state.LastAccountedTimestamp = now;
                    state.EnqueueSequence = checked(++_enqueueSequence);
                    _jobs.Add(state.Job, state);
                    _pending.Add(state);
                }

                ScheduleUnsafe(granted);
                for (var index = 0; index < states.Length; index++)
                {
                    tasks[index] = states[index].Completion.Task;
                }
            }
        }

        CompleteCanceled(canceled);
        CompleteGranted(granted);
        return Array.AsReadOnly(tasks);
    }

    /// <summary>
    /// Creates an immediately available, uncounted grant for a command already governed by another scheduler.
    /// </summary>
    /// <remarks>
    /// The grant still uses the dispatcher's guarded start and close behavior. It records launch and finish events while
    /// adding no project, process, or resource reservation and no queue wait.
    /// </remarks>
    /// <param name="job">The command to observe.</param>
    /// <returns>An immediate grant with zero resource wait.</returns>
    internal CoverageResourceGrant Observe(CoverageResourceJob job)
    {
        ArgumentNullException.ThrowIfNull(job);
        var validated = Validate(job);
        List<TaskCompletionSource<CoverageResourceGrant>> canceled = [];
        GrantState state;
        lock (_sync)
        {
            var now = _clock.GetTimestamp();
            if (_cancellationToken.IsCancellationRequested)
            {
                CloseUnsafe(now, canceled);
            }

            if (_closed)
            {
                state = new GrantState(new JobState(job, validated.ResourceIds), reserved: false, completion: null)
                {
                    Revoked = true,
                };
            }
            else
            {
                if (_jobs.ContainsKey(job))
                {
                    throw new ArgumentException("Each phase must use a distinct job object for every command.", nameof(job));
                }

                var jobState = new JobState(job, validated.ResourceIds)
                {
                    WaitFinalized = true,
                    ResourceWaitMilliseconds = 0,
                    LastAccountedTimestamp = now,
                };
                _jobs.Add(job, jobState);
                state = new GrantState(jobState, reserved: false, completion: null);
                _grants.Add(state);
            }
        }

        CompleteCanceled(canceled);
        return new CoverageResourceGrant(this, state);
    }

    /// <summary>Closes admission, cancels queued work, and revokes every grant that has not started.</summary>
    /// <remarks>Already-started grants remain reserved until their owners dispose them after confirmed cleanup.</remarks>
    internal void Close()
    {
        List<TaskCompletionSource<CoverageResourceGrant>> canceled = [];
        lock (_sync)
        {
            CloseUnsafe(_clock.GetTimestamp(), canceled);
        }

        CompleteCanceled(canceled);
    }

    /// <summary>Returns the current timing snapshot for this exact job object, or null if it was never ready.</summary>
    /// <param name="job">The original job object supplied to <see cref="Enqueue"/> or <see cref="Observe"/>.</param>
    /// <returns>A snapshot keyed by object identity, or null when the job was never accepted.</returns>
    internal CoverageResourceTiming? Snapshot(CoverageResourceJob job)
    {
        ArgumentNullException.ThrowIfNull(job);
        lock (_sync)
        {
            if (!_jobs.TryGetValue(job, out var state))
            {
                return null;
            }

            var waitTicks = state.ResourceWaitTicks;
            var blocking = new HashSet<string>(state.BlockingResources, StringComparer.Ordinal);
            if (!state.WaitFinalized && _pending.Contains(state))
            {
                var now = _clock.GetTimestamp();
                var saturated = FindBlockingResourcesUnsafe(state);
                if (saturated.Count > 0)
                {
                    waitTicks = checked(waitTicks + ElapsedTicks(state.LastAccountedTimestamp, now));
                    blocking.UnionWith(saturated);
                }
            }

            var orderedBlocking = blocking.Order(StringComparer.Ordinal).ToArray();
            return new CoverageResourceTiming(
                state.LaunchOrdinal,
                state.StartMilliseconds,
                state.FinishMilliseconds,
                state.WaitFinalized ? state.ResourceWaitMilliseconds : ToMilliseconds(waitTicks),
                Array.AsReadOnly(orderedBlocking));
        }
    }

    /// <summary>Closes admission and unregisters the cancellation callback.</summary>
    public void Dispose()
    {
        Close();
        _cancellationRegistration.Dispose();
    }

    private ValidatedJob Validate(CoverageResourceJob job)
    {
        if (job.ProjectRank < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(job), "Project rank must be nonnegative.");
        }

        if (job.HostRank < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(job), "Host rank must be nonnegative.");
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(job.HostLimit, 1, nameof(job));
        ArgumentNullException.ThrowIfNull(job.Resources);

        var resourceIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var resource in job.Resources)
        {
            if (string.IsNullOrWhiteSpace(resource))
            {
                throw new ArgumentException("Resource IDs must not be empty.", nameof(job));
            }

            if (_capacities.TryGetValue(resource, out var bucket))
            {
                resourceIds.Add(bucket.Id);
            }
        }

        return new ValidatedJob(job, resourceIds.Order(StringComparer.Ordinal).ToArray());
    }

    private void ScheduleUnsafe(List<GrantState> granted)
    {
        if (_closed || _pending.Count == 0)
        {
            return;
        }

        _pending.Sort(static (left, right) =>
        {
            var project = left.Job.ProjectRank.CompareTo(right.Job.ProjectRank);
            if (project != 0)
            {
                return project;
            }

            var host = left.Job.HostRank.CompareTo(right.Job.HostRank);
            return host != 0 ? host : left.EnqueueSequence.CompareTo(right.EnqueueSequence);
        });

        var index = 0;
        while (index < _pending.Count)
        {
            var candidate = _pending[index];
            if (!CanGrantUnsafe(candidate))
            {
                index++;
                continue;
            }

            _pending.RemoveAt(index);
            FinalizeWaitUnsafe(candidate);
            var grant = new GrantState(candidate, reserved: true, candidate.Completion);
            ReserveUnsafe(candidate);
            _grants.Add(grant);
            granted.Add(grant);
        }
    }

    private bool CanGrantUnsafe(JobState state)
    {
        if (state.Job.Shared && _sharedUsage >= _parallelism)
        {
            return false;
        }

        if (_projectUsage.GetValueOrDefault(state.Job.ProjectRank) >= state.Job.HostLimit)
        {
            return false;
        }

        foreach (var id in state.ResourceIds)
        {
            if (_capacities[id].IsFull)
            {
                return false;
            }
        }

        return true;
    }

    private void ReserveUnsafe(JobState state)
    {
        if (state.Job.Shared)
        {
            _sharedUsage = checked(_sharedUsage + 1);
        }

        _projectUsage[state.Job.ProjectRank] = checked(_projectUsage.GetValueOrDefault(state.Job.ProjectRank) + 1);
        foreach (var id in state.ResourceIds)
        {
            _capacities[id].Reserve();
        }
    }

    private void ReleaseUnsafe(GrantState grant)
    {
        if (!grant.Reserved)
        {
            return;
        }

        var state = grant.JobState;
        if (state.Job.Shared)
        {
            _sharedUsage--;
        }

        var projectUsage = _projectUsage[state.Job.ProjectRank] - 1;
        if (projectUsage == 0)
        {
            _projectUsage.Remove(state.Job.ProjectRank);
        }
        else
        {
            _projectUsage[state.Job.ProjectRank] = projectUsage;
        }

        foreach (var id in state.ResourceIds)
        {
            _capacities[id].Release();
        }

        grant.Reserved = false;
    }

    private void AccountWaitersUnsafe(long now)
    {
        foreach (var state in _pending)
        {
            var elapsed = ElapsedTicks(state.LastAccountedTimestamp, now);
            var blocking = FindBlockingResourcesUnsafe(state);
            if (blocking.Count > 0)
            {
                state.ResourceWaitTicks = checked(state.ResourceWaitTicks + elapsed);
                state.BlockingResources.UnionWith(blocking);
            }

            state.LastAccountedTimestamp = now;
        }
    }

    private HashSet<string> FindBlockingResourcesUnsafe(JobState state)
    {
        var blocking = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in state.ResourceIds)
        {
            if (_capacities[id].IsFull)
            {
                blocking.Add(id);
            }
        }

        return blocking;
    }

    private void FinalizeWaitUnsafe(JobState state)
    {
        state.WaitFinalized = true;
        state.ResourceWaitMilliseconds = ToMilliseconds(state.ResourceWaitTicks);
    }

    private void CloseUnsafe(long now, List<TaskCompletionSource<CoverageResourceGrant>> canceled)
    {
        if (_closed)
        {
            return;
        }

        AccountWaitersUnsafe(now);
        _closed = true;
        foreach (var state in _pending)
        {
            FinalizeWaitUnsafe(state);
            canceled.Add(state.Completion);
        }

        _pending.Clear();
        foreach (var grant in _grants.ToArray())
        {
            if (grant.StartAttempted || grant.Disposed || grant.Revoked)
            {
                continue;
            }

            ReleaseUnsafe(grant);
            grant.Revoked = true;
            if (grant.Completion is not null)
            {
                canceled.Add(grant.Completion);
            }

            _grants.Remove(grant);
        }
    }

    internal T Start<T>(GrantState grant, Func<T> start)
    {
        ArgumentNullException.ThrowIfNull(start);
        List<TaskCompletionSource<CoverageResourceGrant>> canceled = [];
        T? result = default;
        ExceptionDispatchInfo? error = null;

        lock (_sync)
        {
            var now = _clock.GetTimestamp();
            if (_cancellationToken.IsCancellationRequested && !_closed)
            {
                CloseUnsafe(now, canceled);
            }

            if (grant.Revoked || _closed)
            {
                error = ExceptionDispatchInfo.Capture(
                    new OperationCanceledException("Coverage resource admission is closed.", _cancellationToken));
            }
            else if (grant.Disposed)
            {
                error = ExceptionDispatchInfo.Capture(
                    new InvalidOperationException("A disposed coverage grant cannot be started."));
            }
            else if (grant.StartAttempted)
            {
                error = ExceptionDispatchInfo.Capture(
                    new InvalidOperationException("A coverage grant can be started only once."));
            }
            else
            {
                grant.StartAttempted = true;
                var startTimestamp = _clock.GetTimestamp();
                try
                {
                    result = start();
                    grant.Started = true;
                    grant.JobState.LaunchOrdinal = checked(_launchOrdinal + 1);
                    _launchOrdinal = grant.JobState.LaunchOrdinal.Value;
                    grant.JobState.StartMilliseconds = OffsetMilliseconds(startTimestamp);
                }
                catch (Exception exception)
                {
                    error = ExceptionDispatchInfo.Capture(exception);
                    // Passive observations never control the legacy scheduler. Closing here
                    // could mask this failure with a sibling's synthetic cancellation.
                    if (grant.Reserved) CloseUnsafe(_clock.GetTimestamp(), canceled);
                }
            }
        }

        CompleteCanceled(canceled);
        error?.Throw();
        return result!;
    }

    internal void DisposeGrant(GrantState grant)
    {
        List<GrantState> granted = [];
        List<TaskCompletionSource<CoverageResourceGrant>> canceled = [];
        lock (_sync)
        {
            var now = _clock.GetTimestamp();
            if (_cancellationToken.IsCancellationRequested && !_closed)
            {
                CloseUnsafe(now, canceled);
            }

            if (!grant.Disposed && !grant.Revoked)
            {
                AccountWaitersUnsafe(now);
                grant.Disposed = true;
                if (grant.Started)
                {
                    grant.JobState.FinishMilliseconds = OffsetMilliseconds(now);
                }

                ReleaseUnsafe(grant);
                _grants.Remove(grant);
                ScheduleUnsafe(granted);
            }
        }

        CompleteCanceled(canceled);
        CompleteGranted(granted);
    }

    private void CompleteGranted(IEnumerable<GrantState> grants)
    {
        foreach (var grant in grants)
        {
            grant.Completion?.TrySetResult(new CoverageResourceGrant(this, grant));
        }
    }

    private void CompleteCanceled(IEnumerable<TaskCompletionSource<CoverageResourceGrant>> completions)
    {
        foreach (var completion in completions)
        {
            completion.TrySetCanceled(_cancellationToken);
        }
    }

    private long ElapsedTicks(long from, long to)
    {
        var ticks = _clock.GetElapsedTime(from, to).Ticks;
        return Math.Max(0, ticks);
    }

    private long OffsetMilliseconds(long timestamp) =>
        ToMilliseconds(ElapsedTicks(_started, timestamp));

    private static long ToMilliseconds(long ticks) => ticks / TimeSpan.TicksPerMillisecond;

    private sealed record ValidatedJob(CoverageResourceJob Job, string[] ResourceIds);

    /// <summary>Tracks occupancy and high-water usage for one configured resource under the admission lock.</summary>
    private sealed class ResourceBucket(string id, int capacity)
    {
        private int _usage;

        internal string Id { get; } = id;

        /// <summary>Whether this resource currently blocks a new reservation.</summary>
        internal bool IsFull => _usage >= capacity;

        /// <summary>Largest number of concurrent reservations during this run.</summary>
        internal int Peak { get; private set; }

        /// <summary>Records one slot after the dispatcher confirms every requested resource fits.</summary>
        internal void Reserve()
        {
            _usage = checked(_usage + 1);
            Peak = Math.Max(Peak, _usage);
        }

        /// <summary>Returns one slot when a reserved grant is revoked or settled.</summary>
        internal void Release() => _usage--;
    }

    internal sealed class JobState(CoverageResourceJob job, string[] resourceIds)
    {
        internal CoverageResourceJob Job { get; } = job;
        internal string[] ResourceIds { get; } = resourceIds;
        internal TaskCompletionSource<CoverageResourceGrant> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal HashSet<string> BlockingResources { get; } = new(StringComparer.Ordinal);
        internal long EnqueueSequence { get; set; }
        internal long LastAccountedTimestamp { get; set; }
        internal long ResourceWaitTicks { get; set; }
        internal long? ResourceWaitMilliseconds { get; set; }
        internal long? LaunchOrdinal { get; set; }
        internal long? StartMilliseconds { get; set; }
        internal long? FinishMilliseconds { get; set; }
        internal bool WaitFinalized { get; set; }
    }

    internal sealed class GrantState(JobState jobState, bool reserved, TaskCompletionSource<CoverageResourceGrant>? completion)
    {
        internal JobState JobState { get; } = jobState;
        internal TaskCompletionSource<CoverageResourceGrant>? Completion { get; } = completion;
        internal bool Reserved { get; set; } = reserved;
        internal bool StartAttempted { get; set; }
        internal bool Started { get; set; }
        internal bool Disposed { get; set; }
        internal bool Revoked { get; set; }
    }
}

/// <summary>A single resource admission that guards synchronous process start and releases once after cleanup.</summary>
internal sealed class CoverageResourceGrant : IDisposable
{
    private readonly CoverageResourceDispatcher _dispatcher;
    private readonly CoverageResourceDispatcher.GrantState _state;

    /// <summary>Creates a grant wrapper owned by its dispatcher.</summary>
    /// <param name="dispatcher">The dispatcher that controls start and release.</param>
    /// <param name="state">The dispatcher's typed grant state.</param>
    internal CoverageResourceGrant(CoverageResourceDispatcher dispatcher, CoverageResourceDispatcher.GrantState state)
    {
        _dispatcher = dispatcher;
        _state = state;
    }

    /// <summary>Invokes the synchronous process-start operation while admission closure is excluded.</summary>
    /// <typeparam name="T">The returned handle, commonly an awaitable process-completion task.</typeparam>
    /// <param name="start">The synchronous operation that initiates the process.</param>
    /// <returns>The returned handle, which the caller may await after leaving the guard.</returns>
    /// <exception cref="OperationCanceledException">The grant was revoked before start.</exception>
    /// <exception cref="InvalidOperationException">The grant was already started or disposed.</exception>
    /// <remarks>
    /// A synchronous launch exception on a reserved grant closes admission before it is rethrown.
    /// A passive observation propagates the exception and leaves sibling admission open.
    /// </remarks>
    internal T Start<T>(Func<T> start) => _dispatcher.Start(_state, start);

    /// <summary>Settles this grant once and makes its reservation available after the caller confirms cleanup.</summary>
    public void Dispose() => _dispatcher.DisposeGrant(_state);
}
