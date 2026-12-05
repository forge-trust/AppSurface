using System.Globalization;
using ForgeTrust.AppSurface.Docs.Models;
using ForgeTrust.RazorWire.Bridge;
using ForgeTrust.RazorWire.Streams;
using Microsoft.Extensions.DependencyInjection;

namespace ForgeTrust.AppSurface.Docs.Services;

/// <summary>
/// Associates one configured harvester instance with its redacted display name.
/// </summary>
/// <param name="ProgressId">Unique, server-only callback identity for the configured harvester instance.</param>
/// <param name="HarvesterType">Redacted concrete type name shown to the operator.</param>
/// <param name="IsBuiltInProgressHarvester">
/// Whether the registration belongs to a package-owned parser that reports detailed progress.
/// </param>
internal sealed record AppSurfaceDocsHarvesterRegistration(
    string ProgressId,
    string HarvesterType,
    bool IsBuiltInProgressHarvester = false)
{
    /// <summary>
    /// Creates registrations with unique server-only identities for the supplied harvester type names.
    /// </summary>
    /// <param name="harvesterTypes">The redacted harvester type names to register.</param>
    /// <returns>Registrations that preserve input order and distinguish repeated type names.</returns>
    internal static IReadOnlyList<AppSurfaceDocsHarvesterRegistration> Create(
        IReadOnlyList<string> harvesterTypes)
    {
        ArgumentNullException.ThrowIfNull(harvesterTypes);

        var duplicateTypes = harvesterTypes
            .GroupBy(harvesterType => harvesterType, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToHashSet(StringComparer.Ordinal);
        return harvesterTypes
            .Select(
                (harvesterType, index) => new AppSurfaceDocsHarvesterRegistration(
                    duplicateTypes.Contains(harvesterType)
                        ? $"harvester-{index.ToString(CultureInfo.InvariantCulture)}"
                        : harvesterType,
                    harvesterType))
            .ToArray();
    }
}

/// <summary>
/// Captures redacted live harvest progress and publishes bounded RazorWire updates for late-subscribing docs pages.
/// </summary>
public sealed class AppSurfaceDocsHarvestProgressReporter
{
    internal const string ChannelName = AppSurfaceDocsStreamAuthorization.HarvestProgressChannel;
    private const int MaxActivityCount = 8;
    private const int CompletionDelayMilliseconds = 900;
    private const int RateSampleCapacity = 9;
    private static readonly TimeSpan OrdinaryPublishInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan PublicationRetryInterval = TimeSpan.FromSeconds(1);
    private const string QueuedRebuildStatus = "Harvesting (rebuild queued)";
    private const string QueuedRebuildActivity = "A rebuild is queued and will start after this run finishes.";
    // Resolve per subscriber so a shared harvest channel revisits each user's requested docs URL.
    private const string CurrentPageVisitUrl = "#";

    private readonly IServiceProvider _services;
    private readonly ILogger<AppSurfaceDocsHarvestProgressReporter> _logger;
    private readonly string _channelName;
    private readonly TimeProvider _timeProvider;
    private AppSurfaceDocsHarvestLifetime? _lifetime;
    private readonly object _gate = new();
    private readonly HashSet<string> _completionVisitSuppressedRunIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _progressInstrumentedHarvesterIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HarvesterTelemetry> _harvesterTelemetry = new(StringComparer.Ordinal);
    private readonly RateSample?[] _rateSamples = new RateSample?[RateSampleCapacity];
    private AppSurfaceDocsHarvestProgressSnapshot _snapshot = AppSurfaceDocsHarvestProgressSnapshot.Idle;
    private CancellationTokenSource? _ordinaryPublishCancellation;
    private CancellationTokenSource? _publicationRetryCancellation;
    private QueuedProgressPublication? _pendingPublicationRetry;
    private QueuedProgressPublication? _pendingBackgroundPublication;
    private PublicationHandoffProbe? _publicationHandoffProbe;
    private bool _backgroundPublicationInFlight;
    private bool _suppressNextCompletionVisit;
    private bool _recordQueuedRebuildForNextRun;
    private bool _hasProgressEvidence;
    private int _rateSampleNextIndex;
    private long _generation;
    private long _revision;
    private long _lastPublishedGeneration;
    private long _lastPublishedRevision;
    private string? _queuedRebuildRunId;

    private readonly record struct RateSample(long Timestamp, int DocumentCount);

    private sealed class HarvesterTelemetry
    {
        public int DocumentCount { get; set; }

        public long SourceUnitsProcessed { get; set; }
    }

    private readonly record struct ProgressPublication(
        AppSurfaceDocsHarvestProgressSnapshot Snapshot,
        long Generation,
        long Revision);

    private readonly record struct QueuedProgressPublication(
        ProgressPublication Publication,
        bool PublishCompletionVisit);

    /// <summary>Coordinates one outgoing publication worker with a successor in a lifecycle test.</summary>
    /// <param name="Released">Signaled after the old worker relinquishes the claim.</param>
    /// <param name="Resume">Releases the old worker to finish cleanup.</param>
    /// <param name="Exited">Signaled after the old worker runs its cleanup.</param>
    /// <remarks>Use asynchronously continued completion sources and release the resume gate in test cleanup.</remarks>
    internal sealed record PublicationHandoffProbe(TaskCompletionSource Released, Task Resume, TaskCompletionSource Exited);

    /// <summary>Lets a test hold the outgoing worker between releasing its claim and finishing its cleanup.</summary>
    /// <remarks>Arm the probe before that worker releases its claim. A normal release consumes it once.</remarks>
    internal void ObserveNextPublicationHandoff(PublicationHandoffProbe probe) =>
        Volatile.Write(ref _publicationHandoffProbe, probe);

    /// <summary>
    /// Initializes a new instance of the harvest progress reporter.
    /// </summary>
    /// <param name="services">The service provider used to resolve the optional RazorWire stream hub lazily.</param>
    /// <param name="logger">Logger used when live progress publication fails without failing the harvest.</param>
    /// <param name="timeProvider">Monotonic time source used for bounded publication and rolling-rate measurement.</param>
    public AppSurfaceDocsHarvestProgressReporter(
        IServiceProvider services,
        ILogger<AppSurfaceDocsHarvestProgressReporter> logger,
        TimeProvider? timeProvider = null)
        : this(services, logger, ChannelName, timeProvider)
    {
    }

    /// <summary>
    /// Initializes a reporter for an explicitly isolated Docs stream channel.
    /// </summary>
    /// <param name="services">The root host service provider used to resolve RazorWire infrastructure.</param>
    /// <param name="logger">Logger used for bounded publish failures.</param>
    /// <param name="channelName">The stable Docs harvest channel used only by this runtime.</param>
    /// <param name="timeProvider">Monotonic time source used for bounded publication and rolling-rate measurement.</param>
    internal AppSurfaceDocsHarvestProgressReporter(
        IServiceProvider services,
        ILogger<AppSurfaceDocsHarvestProgressReporter> logger,
        string channelName,
        TimeProvider? timeProvider = null)
    {
        _services = services ?? throw new ArgumentNullException(nameof(services));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _channelName = string.IsNullOrWhiteSpace(channelName)
            ? throw new ArgumentException("A harvest progress channel is required.", nameof(channelName))
            : channelName;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Binds publication work to its Docs runtime before that runtime is used.</summary>
    /// <param name="lifetime">The shutdown owner shared by the runtime's aggregator and coordinator.</param>
    /// <exception cref="InvalidOperationException">The reporter already belongs to another runtime.</exception>
    /// <remarks>The aggregator and coordinator may both bind the reporter to the same owner.</remarks>
    internal void BindLifetime(AppSurfaceDocsHarvestLifetime lifetime)
    {
        ArgumentNullException.ThrowIfNull(lifetime);
        var existing = Interlocked.CompareExchange(ref _lifetime, lifetime, null);
        if (existing is not null && !ReferenceEquals(existing, lifetime))
        {
            throw new InvalidOperationException("The Docs harvest progress reporter already belongs to another runtime.");
        }
    }

    private AppSurfaceDocsHarvestLifetime? Lifetime => Volatile.Read(ref _lifetime);

    private bool IsStopping => Lifetime?.IsStopping == true;

    /// <summary>
    /// Gets the latest redacted harvest progress snapshot.
    /// </summary>
    /// <remarks>
    /// Access is synchronized through the reporter gate so callers receive a consistent snapshot instance. The returned
    /// record is immutable by convention through init-only properties.
    /// </remarks>
    internal AppSurfaceDocsHarvestProgressSnapshot CurrentSnapshot
    {
        get
        {
            lock (_gate)
            {
                return MaterializeTelemetry_NoLock(_snapshot);
            }
        }
    }

    /// <summary>
    /// Gets the client-side completion navigation delay in milliseconds.
    /// </summary>
    internal int CompletionDelay => CompletionDelayMilliseconds;

    /// <summary>
    /// Gets the RazorWire stream channel owned by this Docs runtime.
    /// </summary>
    internal string StreamChannelName => _channelName;

    /// <summary>
    /// Gets the time source shared with run-scoped test pacing and rate measurement.
    /// </summary>
    internal TimeProvider TimeProvider => _timeProvider;

    /// <summary>
    /// Gets the number of run identifiers whose terminal completion visit is currently suppressed.
    /// </summary>
    /// <remarks>
    /// This test seam keeps suppression cleanup verifiable without exposing the mutable set or using reflection. Production
    /// callers should use <see cref="SuppressCompletionVisitForCurrentOrNextRun"/> instead of observing this count.
    /// </remarks>
    internal int SuppressedCompletionVisitCount
    {
        get
        {
            lock (_gate)
            {
                return _completionVisitSuppressedRunIds.Count;
            }
        }
    }

    /// <summary>
    /// Begins a new harvest run and publishes the initial waiting snapshot.
    /// </summary>
    /// <param name="harvesterTypes">The redacted harvester type names expected in the run.</param>
    /// <returns>The generated run identifier used to correlate later progress callbacks.</returns>
    /// <remarks>
    /// The snapshot update is protected by the reporter gate and live publication is scheduled after the lock is
    /// released. Parser execution never waits for a stream hub response. Because this overload only receives display
    /// names, its registrations remain status-only; <see cref="BeginRunAsync(IReadOnlyList{AppSurfaceDocsHarvesterRegistration})"/>
    /// carries the trusted package-owned parser marker. Passing <see langword="null"/> throws
    /// <see cref="ArgumentNullException"/>.
    /// </remarks>
    internal ValueTask<string> BeginRunAsync(IReadOnlyList<string> harvesterTypes)
    {
        return BeginRunAsync(AppSurfaceDocsHarvesterRegistration.Create(harvesterTypes));
    }

    /// <summary>
    /// Begins a new harvest run with stable, server-only identities for each configured harvester instance.
    /// </summary>
    /// <param name="harvesterRegistrations">Redacted display names paired with unique callback identities.</param>
    /// <returns>The generated run identifier used to correlate later progress callbacks.</returns>
    internal ValueTask<string> BeginRunAsync(IReadOnlyList<AppSurfaceDocsHarvesterRegistration> harvesterRegistrations)
    {
        ArgumentNullException.ThrowIfNull(harvesterRegistrations);
        if (harvesterRegistrations.Any(registration => string.IsNullOrWhiteSpace(registration.ProgressId)
                                                        || string.IsNullOrWhiteSpace(registration.HarvesterType)))
        {
            throw new ArgumentException("Harvester registrations require non-blank progress IDs and type names.", nameof(harvesterRegistrations));
        }

        if (harvesterRegistrations.Select(registration => registration.ProgressId).Distinct(StringComparer.Ordinal).Count()
            != harvesterRegistrations.Count)
        {
            throw new ArgumentException("Harvester progress IDs must be unique within a run.", nameof(harvesterRegistrations));
        }

        var runId = Guid.NewGuid().ToString("N");
        AppSurfaceDocsHarvestProgressSnapshot snapshot;
        ProgressPublication publication;
        lock (_gate)
        {
            CancelOrdinaryPublish_NoLock();
            CancelPublicationRetry_NoLock();
            _generation++;
            _revision = 0;
            _hasProgressEvidence = false;
            _rateSampleNextIndex = 0;
            Array.Clear(_rateSamples);
            _progressInstrumentedHarvesterIds.Clear();
            _harvesterTelemetry.Clear();
            var harvesters = harvesterRegistrations
                .Select(
                    registration => new AppSurfaceDocsHarvesterProgress(registration.HarvesterType, "Waiting", 0)
                    {
                        ProgressId = registration.ProgressId,
                        IsBuiltInProgressHarvester = registration.IsBuiltInProgressHarvester
                    })
                .ToArray();
            foreach (var harvester in harvesters)
            {
                _harvesterTelemetry.TryAdd(harvester.ProgressId, new HarvesterTelemetry());
            }
            if (_suppressNextCompletionVisit)
            {
                _completionVisitSuppressedRunIds.Add(runId);
                _suppressNextCompletionVisit = false;
            }

            var status = "Harvesting";
            IReadOnlyList<AppSurfaceDocsHarvestActivity> activity =
                [new AppSurfaceDocsHarvestActivity(DateTimeOffset.UtcNow, "Harvest started.")];
            if (_recordQueuedRebuildForNextRun)
            {
                status = QueuedRebuildStatus;
                activity = AddActivity(activity, QueuedRebuildActivity);
                _queuedRebuildRunId = runId;
                _recordQueuedRebuildForNextRun = false;
            }

            snapshot = new AppSurfaceDocsHarvestProgressSnapshot
            {
                RunId = runId,
                State = AppSurfaceDocsHarvestRunState.Running,
                StartedUtc = DateTimeOffset.UtcNow,
                TotalHarvesters = harvesters.Length,
                Status = status,
                Harvesters = harvesters,
                Activity = activity
            };
            AddRateSample_NoLock(documentCount: 0);
            _snapshot = snapshot;
            publication = CreatePublication_NoLock(snapshot);
        }

        PublishInBackground(publication);
        return ValueTask.FromResult(runId);
    }

    /// <summary>
    /// Suppresses the terminal browser visit for the active run, or for the next run if the coordinator has scheduled
    /// work before the run has published its identifier.
    /// </summary>
    /// <returns>
    /// The run identifier that was suppressed, or <see langword="null"/> when suppression was deferred to the next run.
    /// </returns>
    /// <remarks>
    /// A run can be terminal in the snapshot while its asynchronous completion publish is still in progress. Completed
    /// snapshots are therefore still eligible for suppression so a queued rebuild cannot race with a stale terminal visit.
    /// </remarks>
    internal string? SuppressCompletionVisitForCurrentOrNextRun()
    {
        lock (_gate)
        {
            if (!string.IsNullOrWhiteSpace(_snapshot.RunId))
            {
                if (_snapshot.State is AppSurfaceDocsHarvestRunState.Running or AppSurfaceDocsHarvestRunState.Completed)
                {
                    _completionVisitSuppressedRunIds.Add(_snapshot.RunId);
                }

                return _snapshot.RunId;
            }

            _suppressNextCompletionVisit = true;
            _recordQueuedRebuildForNextRun = true;
            return null;
        }
    }

    /// <summary>
    /// Records that a trusted rebuild is queued behind the active run.
    /// </summary>
    /// <param name="supersededRunId">
    /// The active run identifier returned by <see cref="SuppressCompletionVisitForCurrentOrNextRun"/>, or
    /// <see langword="null"/> when the suppression applies to the next unpublished run.
    /// </param>
    /// <returns>A completed task after the updated snapshot has been retained and publication has been scheduled.</returns>
    /// <remarks>
    /// When a run identifier is supplied, the queued-state update is ignored if a newer run has already replaced the
    /// superseded snapshot. This keeps delayed queued notifications from decorating a fresh rebuild run.
    /// </remarks>
    internal ValueTask RebuildQueuedAsync(string? supersededRunId)
    {
        AppSurfaceDocsHarvestProgressSnapshot snapshot;
        ProgressPublication publication;
        lock (_gate)
        {
            if (_snapshot.State != AppSurfaceDocsHarvestRunState.Running
                || !IsQueuedRebuildRun(supersededRunId))
            {
                return ValueTask.CompletedTask;
            }

            if (string.Equals(_snapshot.Status, QueuedRebuildStatus, StringComparison.Ordinal))
            {
                _queuedRebuildRunId = null;
                return ValueTask.CompletedTask;
            }

            snapshot = MaterializeTelemetry_NoLock(_snapshot) with
            {
                Status = QueuedRebuildStatus,
                Activity = AddActivity(_snapshot.Activity, QueuedRebuildActivity)
            };
            _snapshot = snapshot;
            _queuedRebuildRunId = null;
            publication = CreatePublication_NoLock(snapshot);
        }

        PublishInBackground(publication);
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Marks a harvester as running for the correlated harvest run.
    /// </summary>
    /// <param name="runId">The run identifier returned from the matching begin call.</param>
    /// <param name="progressId">The server-only identity of the harvester instance to update.</param>
    /// <returns>A completed task after the updated snapshot has been retained and publication has been scheduled.</returns>
    internal ValueTask HarvesterStartedAsync(string runId, string progressId)
    {
        return UpdateHarvesterAsync(runId, progressId, "Running", 0, "started.");
    }

    /// <summary>
    /// Marks a harvester as terminal and records its document count.
    /// </summary>
    /// <param name="runId">The run identifier returned from the matching begin call.</param>
    /// <param name="progressId">The server-only identity of the harvester instance to update.</param>
    /// <param name="status">The terminal health status reported by the harvester.</param>
    /// <param name="docCount">The non-negative document count reported by the harvester.</param>
    /// <returns>A completed task after the updated snapshot has been retained and publication has been scheduled.</returns>
    internal ValueTask HarvesterCompletedAsync(string runId, string progressId, DocHarvesterHealthStatus status, int docCount)
    {
        return UpdateHarvesterAsync(
            runId,
            progressId,
            status.ToString(),
            docCount,
            $"finished with {docCount.ToString(CultureInfo.InvariantCulture)} docs.");
    }

    /// <summary>
    /// Updates the in-progress document count for a harvester.
    /// </summary>
    /// <param name="runId">The run identifier returned from the matching begin call.</param>
    /// <param name="progressId">The server-only identity of the harvester instance to update.</param>
    /// <param name="docCount">The current non-negative document count.</param>
    /// <returns>A completed task after the updated snapshot has been retained and publication has been scheduled.</returns>
    internal ValueTask HarvesterDocumentCountUpdatedAsync(string runId, string progressId, int docCount)
    {
        return UpdateHarvesterAsync(
            runId,
            progressId,
            "Running",
            docCount,
            $"processed {docCount.ToString(CultureInfo.InvariantCulture)} docs.");
    }

    /// <summary>
    /// Creates a safe, run-scoped session for one package-owned harvester.
    /// </summary>
    /// <remarks>
    /// The session accepts only closed phase values and numeric deltas. It intentionally has no source-path or display
    /// text parameters, so built-in parser telemetry cannot widen the progress redaction boundary.
    /// </remarks>
    /// <param name="runId">The run identifier returned from the matching begin call.</param>
    /// <param name="progressId">The server-only identity of the package-owned harvester instance.</param>
    /// <param name="testingDelayPerDocumentMilliseconds">Optional test-only delay applied once per positive output document.</param>
    /// <param name="cancellationToken">Harvester cancellation token used to stop test pacing with the parser.</param>
    internal AppSurfaceDocsHarvestProgressSession CreateSession(
        string runId,
        string progressId,
        int testingDelayPerDocumentMilliseconds = 0,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentException.ThrowIfNullOrWhiteSpace(progressId);
        return new AppSurfaceDocsHarvestProgressSession(
            this,
            runId,
            progressId,
            testingDelayPerDocumentMilliseconds,
            cancellationToken);
    }

    /// <summary>
    /// Advances one package-owned harvester through its next safe lifecycle phase.
    /// </summary>
    /// <param name="runId">The active run identifier returned when a run begins.</param>
    /// <param name="progressId">The server-only identity assigned to the package-owned harvester.</param>
    /// <param name="phase">The requested next lifecycle phase.</param>
    /// <returns>A completed task after an accepted transition has been retained and publication has been scheduled.</returns>
    /// <remarks>
    /// Stale run identifiers and unknown progress identities are ignored. Only the next sequential phase is accepted;
    /// waiting and terminal phases are reporter-owned and cannot be set by a harvester session. This preserves the
    /// redaction boundary and prevents a delayed parser callback from mutating another harvester or a later run.
    /// </remarks>
    internal ValueTask TransitionAsync(
        string runId,
        string progressId,
        AppSurfaceDocsHarvestProgressPhase phase)
    {
        ProgressPublication publication;
        lock (_gate)
        {
            if (!IsCurrentRunningHarvester_NoLock(runId, progressId)
                || phase is AppSurfaceDocsHarvestProgressPhase.Waiting or AppSurfaceDocsHarvestProgressPhase.Terminal)
            {
                return ValueTask.CompletedTask;
            }

            var snapshotWithTelemetry = MaterializeTelemetry_NoLock(_snapshot);
            var current = snapshotWithTelemetry.Harvesters.First(item => string.Equals(item.ProgressId, progressId, StringComparison.Ordinal));
            if ((int)phase != (int)current.Phase + 1)
            {
                return ValueTask.CompletedTask;
            }

            var harvesters = snapshotWithTelemetry.Harvesters
                .Select(item => string.Equals(item.ProgressId, progressId, StringComparison.Ordinal)
                    ? item with { Status = "Running", Phase = phase }
                    : item)
                .ToArray();
            var snapshot = snapshotWithTelemetry with
            {
                Harvesters = harvesters,
                Activity = AddActivity(snapshotWithTelemetry.Activity, $"{FriendlyHarvesterName(current.HarvesterType)} {FormatPhase(phase)}.")
            };
            _snapshot = snapshot;
            publication = CreatePublication_NoLock(snapshot);
        }

        PublishInBackground(publication);
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Records one inspected source unit and the documents it produced for a package-owned harvester.
    /// </summary>
    /// <param name="runId">The active run identifier returned when a run begins.</param>
    /// <param name="progressId">The server-only identity assigned to the package-owned harvester.</param>
    /// <param name="documentsFoundDelta">The non-negative number of documents produced by the inspected source unit.</param>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="documentsFoundDelta"/> is negative.</exception>
    /// <remarks>
    /// A zero delta still records the inspected source unit. Stale run identifiers and unknown progress identities are
    /// ignored after input validation. Accepted reports are coalesced into ordinary live publication, so callers must
    /// not expect a stream update for every source unit.
    /// </remarks>
    internal void ReportSourceUnit(string runId, string progressId, int documentsFoundDelta)
    {
        ReportProgress(runId, progressId, documentsFoundDelta, sourceUnit: true);
    }

    /// <summary>
    /// Records output materialized without inspecting a new source unit for a package-owned harvester.
    /// </summary>
    /// <param name="runId">The active run identifier returned when a run begins.</param>
    /// <param name="progressId">The server-only identity assigned to the package-owned harvester.</param>
    /// <param name="documentsFoundDelta">The non-negative number of additional documents materialized by the harvester.</param>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="documentsFoundDelta"/> is negative.</exception>
    /// <remarks>
    /// This method deliberately does not increment source-unit telemetry. Stale run identifiers and unknown progress
    /// identities are ignored after input validation. Accepted reports are coalesced into ordinary live publication,
    /// so callers must not expect a stream update for every output delta.
    /// </remarks>
    internal void ReportOutputOnly(string runId, string progressId, int documentsFoundDelta)
    {
        ReportProgress(runId, progressId, documentsFoundDelta, sourceUnit: false);
    }

    private void ReportProgress(string runId, string progressId, int documentsFoundDelta, bool sourceUnit)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(documentsFoundDelta);

        lock (_gate)
        {
            if (!IsCurrentRunningHarvester_NoLock(runId, progressId))
            {
                return;
            }

            var telemetry = _harvesterTelemetry[progressId];
            telemetry.DocumentCount = checked(telemetry.DocumentCount + documentsFoundDelta);
            if (sourceUnit)
            {
                telemetry.SourceUnitsProcessed = checked(telemetry.SourceUnitsProcessed + 1);
            }

            _progressInstrumentedHarvesterIds.Add(progressId);
            _hasProgressEvidence = true;
            ScheduleOrdinaryPublish_NoLock();
        }
    }

    /// <summary>
    /// Adds a bounded activity message to the current run.
    /// </summary>
    /// <param name="runId">The run identifier returned from the matching begin call.</param>
    /// <param name="message">The redacted activity message to prepend.</param>
    /// <returns>A completed task after the updated snapshot has been retained and publication has been scheduled.</returns>
    /// <remarks>
    /// Messages are kept newest-first and capped to the renderer's activity budget. A stale <paramref name="runId"/> is
    /// ignored, and blank messages throw <see cref="ArgumentException"/>.
    /// </remarks>
    internal ValueTask ActivityAsync(string runId, string message)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(message);

        AppSurfaceDocsHarvestProgressSnapshot snapshot;
        ProgressPublication publication;
        lock (_gate)
        {
            if (!string.Equals(_snapshot.RunId, runId, StringComparison.Ordinal)
                || _snapshot.State != AppSurfaceDocsHarvestRunState.Running)
            {
                return ValueTask.CompletedTask;
            }

            snapshot = MaterializeTelemetry_NoLock(_snapshot) with
            {
                Activity = AddActivity(_snapshot.Activity, message)
            };
            _snapshot = snapshot;
            publication = CreatePublication_NoLock(snapshot);
        }

        PublishInBackground(publication);
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Completes the correlated run from the final harvest-health snapshot.
    /// </summary>
    /// <param name="runId">The run identifier returned from the matching begin call.</param>
    /// <param name="health">The final redacted health snapshot used to populate terminal state, counts, and diagnostics.</param>
    /// <returns>A completed task after the updated snapshot has been retained and publication has been scheduled.</returns>
    /// <remarks>
    /// A failed aggregate health status maps to <see cref="AppSurfaceDocsHarvestRunState.Failed"/>; all other terminal
    /// statuses map to <see cref="AppSurfaceDocsHarvestRunState.Completed"/>. A stale <paramref name="runId"/> is ignored.
    /// </remarks>
    internal ValueTask CompleteRunAsync(string runId, DocHarvestHealthSnapshot health)
    {
        ArgumentNullException.ThrowIfNull(health);

        AppSurfaceDocsHarvestProgressSnapshot snapshot;
        ProgressPublication publication;
        var publishCompletionVisit = false;
        lock (_gate)
        {
            if (IsStopping || !string.Equals(_snapshot.RunId, runId, StringComparison.Ordinal))
            {
                return ValueTask.CompletedTask;
            }

            if (_snapshot.State != AppSurfaceDocsHarvestRunState.Running)
            {
                return ValueTask.CompletedTask;
            }

            CancelOrdinaryPublish_NoLock();
            var previousState = _snapshot.State;
            var snapshotWithTelemetry = MaterializeTelemetry_NoLock(_snapshot);
            var availableByHarvesterType = snapshotWithTelemetry.Harvesters
                .GroupBy(item => item.HarvesterType, StringComparer.Ordinal)
                .ToDictionary(
                    group => group.Key,
                    group => new Queue<AppSurfaceDocsHarvesterProgress>(group),
                    StringComparer.Ordinal);
            // Final health can reconcile or deduplicate node counts. Sample it before terminal replacement so the
            // rolling built-in rate remains evidence from real parser reports rather than a synthetic health jump.
            var rateSnapshot = RecordRateSample_NoLock(snapshotWithTelemetry);
            var terminalHarvesters = health.Harvesters
                .Select(
                    item => availableByHarvesterType.TryGetValue(item.HarvesterType, out var matchingHarvesters)
                            && matchingHarvesters.TryDequeue(out var existing)
                        ? existing with
                        {
                            Status = item.Status.ToString(),
                            DocCount = item.DocCount,
                            Phase = AppSurfaceDocsHarvestProgressPhase.Terminal
                        }
                        : new AppSurfaceDocsHarvesterProgress(item.HarvesterType, item.Status.ToString(), item.DocCount)
                        {
                            ProgressId = item.HarvesterType,
                            Phase = AppSurfaceDocsHarvestProgressPhase.Terminal
                        })
                .ToArray();
            SynchronizeHarvesterTelemetry_NoLock(terminalHarvesters);
            snapshot = snapshotWithTelemetry with
            {
                State = health.Status == DocHarvestHealthStatus.Failed
                    ? AppSurfaceDocsHarvestRunState.Failed
                    : AppSurfaceDocsHarvestRunState.Completed,
                CompletedUtc = DateTimeOffset.UtcNow,
                Status = health.Status.ToString(),
                TotalDocs = health.TotalDocs,
                CompletedHarvesters = health.TotalHarvesters,
                Harvesters = terminalHarvesters,
                Diagnostics = health.Diagnostics
                    .Select(AppSurfaceDocsHarvestDiagnosticResponse.FromDiagnostic)
                    .ToArray(),
                BuiltInDocumentsPerSecond = rateSnapshot.BuiltInDocumentsPerSecond,
                Activity = AddActivity(_snapshot.Activity, $"Harvest completed with {health.TotalDocs.ToString(CultureInfo.InvariantCulture)} docs.")
            };
            _snapshot = snapshot;
            publication = CreatePublication_NoLock(snapshot);
            if (snapshot.State == AppSurfaceDocsHarvestRunState.Failed)
            {
                _completionVisitSuppressedRunIds.Remove(runId);
            }

            publishCompletionVisit = previousState != AppSurfaceDocsHarvestRunState.Completed
                                     && snapshot.State == AppSurfaceDocsHarvestRunState.Completed;
        }

        PublishInBackground(publication, publishCompletionVisit);
        return ValueTask.CompletedTask;
    }

    /// <summary>Identifies the stage that prevented a harvest run from publishing its snapshot.</summary>
    internal enum FailureStage
    {
        /// <summary>Assembly ended before it produced a cacheable snapshot.</summary>
        SnapshotAssembly,

        /// <summary>The cache write failed or the cache rejected the snapshot.</summary>
        CacheCommit,

        /// <summary>The cache retained the snapshot, but a newer generation or snapshot took precedence.</summary>
        PublicationSuperseded
    }

    /// <summary>Terminalizes a begun run that could not publish its snapshot.</summary>
    /// <param name="runId">The run that produced the snapshot.</param>
    /// <param name="stage">The reason the run could not publish.</param>
    /// <remarks>
    /// This publishes a redacted failure only for the current run while the runtime is open.
    /// The caller retains ownership of any exception.
    /// </remarks>
    internal ValueTask FailRunAsync(string runId, FailureStage stage = FailureStage.SnapshotAssembly)
    {
        ProgressPublication publication;
        lock (_gate)
        {
            if (IsStopping || !string.Equals(_snapshot.RunId, runId, StringComparison.Ordinal)
                || _snapshot.State != AppSurfaceDocsHarvestRunState.Running)
            {
                return ValueTask.CompletedTask;
            }

            CancelOrdinaryPublish_NoLock();
            var snapshotWithTelemetry = MaterializeTelemetry_NoLock(_snapshot);
            var rateSnapshot = RecordRateSample_NoLock(snapshotWithTelemetry);
            var harvesters = snapshotWithTelemetry.Harvesters
                .Select(
                    item => item with
                    {
                        Status = IsTerminalStatus(item.Status) ? item.Status : DocHarvesterHealthStatus.Failed.ToString(),
                        Phase = AppSurfaceDocsHarvestProgressPhase.Terminal
                    })
                .ToArray();
            SynchronizeHarvesterTelemetry_NoLock(harvesters);
            const string retryHarvest = "Inspect the host logs for exception details, then retry the harvest.";
            var (problem, cause, fix, activity) = stage switch
            {
                FailureStage.CacheCommit => (
                    "AppSurface Docs could not commit the harvest snapshot.",
                    "The cache write failed or the cache did not retain the replacement.",
                    retryHarvest,
                    "Harvest snapshot cache commit failed."),
                FailureStage.PublicationSuperseded => (
                    "AppSurface Docs could not publish the superseded harvest snapshot.",
                    "A rebuild invalidated the snapshot or a newer snapshot was published.",
                    "Load the docs again to use the current snapshot.",
                    "Harvest snapshot publication was superseded."),
                _ => (
                    "AppSurface Docs could not finish building the harvest snapshot.",
                    "Harvest post-processing failed after parser execution.",
                    retryHarvest,
                    "Harvest snapshot assembly failed.")
            };
            var snapshot = snapshotWithTelemetry with
            {
                State = AppSurfaceDocsHarvestRunState.Failed,
                CompletedUtc = DateTimeOffset.UtcNow,
                Status = DocHarvestHealthStatus.Failed.ToString(),
                CompletedHarvesters = _snapshot.TotalHarvesters,
                Harvesters = harvesters,
                BuiltInDocumentsPerSecond = rateSnapshot.BuiltInDocumentsPerSecond,
                Diagnostics =
                [
                    new AppSurfaceDocsHarvestDiagnosticResponse
                    {
                        Code = "appsurfacedocs.harvest.aggregate_failed",
                        Severity = "Error",
                        Problem = problem,
                        Cause = cause,
                        Fix = fix
                    }
                ],
                Activity = AddActivity(_snapshot.Activity, activity)
            };
            _snapshot = snapshot;
            _completionVisitSuppressedRunIds.Remove(runId);
            publication = CreatePublication_NoLock(snapshot);
        }

        PublishInBackground(publication);
        return ValueTask.CompletedTask;
    }

    private ValueTask UpdateHarvesterAsync(string runId, string progressId, string status, int docCount, string activity)
    {
        AppSurfaceDocsHarvestProgressSnapshot snapshot;
        ProgressPublication publication;
        lock (_gate)
        {
            if (!string.Equals(_snapshot.RunId, runId, StringComparison.Ordinal)
                || _snapshot.State != AppSurfaceDocsHarvestRunState.Running)
            {
                return ValueTask.CompletedTask;
            }

            var snapshotWithTelemetry = MaterializeTelemetry_NoLock(_snapshot);
            var completedDelta = IsTerminalStatus(status) && !snapshotWithTelemetry.Harvesters.Any(
                item => string.Equals(item.ProgressId, progressId, StringComparison.Ordinal)
                        && IsTerminalStatus(item.Status))
                ? 1
                : 0;
            var current = snapshotWithTelemetry.Harvesters.FirstOrDefault(
                item => string.Equals(item.ProgressId, progressId, StringComparison.Ordinal));
            if (current is null)
            {
                return ValueTask.CompletedTask;
            }

            var harvesters = snapshotWithTelemetry.Harvesters
                .Select(item => string.Equals(item.ProgressId, progressId, StringComparison.Ordinal)
                    ? item with
                    {
                        Status = status,
                        DocCount = docCount,
                        Phase = IsTerminalStatus(status)
                            ? AppSurfaceDocsHarvestProgressPhase.Terminal
                            : item.Phase
                    }
                    : item)
                .ToArray();

            SynchronizeHarvesterTelemetry_NoLock(harvesters);
            snapshot = snapshotWithTelemetry with
            {
                CompletedHarvesters = Math.Min(snapshotWithTelemetry.TotalHarvesters, snapshotWithTelemetry.CompletedHarvesters + completedDelta),
                TotalDocs = harvesters.Sum(item => item.DocCount),
                Harvesters = harvesters,
                Activity = AddActivity(snapshotWithTelemetry.Activity, $"{FriendlyHarvesterName(current.HarvesterType)} {activity}")
            };
            _snapshot = snapshot;
            publication = CreatePublication_NoLock(snapshot);
        }

        PublishInBackground(publication);
        return ValueTask.CompletedTask;
    }

    private async ValueTask PublishAsync(QueuedProgressPublication queuedPublication)
    {
        var publication = queuedPublication.Publication;
        var publishCompletionVisit = queuedPublication.PublishCompletionVisit;
        var runId = publication.Snapshot.RunId;
        lock (_gate)
        {
            if (IsStopping)
            {
                return;
            }

            var publicationIsSuperseded = publication.Generation != _generation
                                           || publication.Revision < _revision;
            if (publicationIsSuperseded)
            {
                if (_pendingPublicationRetry is { } pendingPublication
                    && pendingPublication.Publication.Equals(publication))
                {
                    _pendingPublicationRetry = null;
                }

                return;
            }

            var publicationWasAlreadyDelivered = publication.Generation < _lastPublishedGeneration
                                                || (publication.Generation == _lastPublishedGeneration
                                                    && publication.Revision <= _lastPublishedRevision);
            var completionVisitStillPending = publishCompletionVisit && CanPublishCompletionVisit_NoLock(runId);
            if (publicationWasAlreadyDelivered && !completionVisitStillPending)
            {
                return;
            }
        }

        try
        {
            var hub = _services.GetService<IRazorWireStreamHub>();
            if (hub is null)
            {
                return;
            }

            var message = AppSurfaceDocsHarvestProgressRenderer.RenderTurboStream(
                publication.Snapshot,
                CompletionDelayMilliseconds);
            await hub.PublishAsync(
                _channelName,
                message,
                new RazorWireStreamPublishOptions { Replay = true });

            // A queued rebuild or shutdown can change visit eligibility while the snapshot is being sent.
            if (publishCompletionVisit && CanPublishCompletionVisit(runId))
            {
                var visitMessage = new RazorWireStreamBuilder()
                    .Visit(CurrentPageVisitUrl, RazorWireVisitAction.Replace)
                    .Build();
                await hub.PublishAsync(
                    _channelName,
                    visitMessage,
                    new RazorWireStreamPublishOptions { Replay = false });
                MarkCompletionVisitPublished(runId);
            }

            lock (_gate)
            {
                _lastPublishedGeneration = publication.Generation;
                _lastPublishedRevision = publication.Revision;
                if (_pendingPublicationRetry is { } pendingPublication
                    && !IsPublicationNewer(pendingPublication.Publication, publication))
                {
                    CancelPublicationRetry_NoLock();
                }
            }
        }
        catch (Exception ex) when (!AppSurfaceDocsHarvestDiagnostics.IsProcessFatal(ex))
        {
            AppSurfaceDocsHarvestDiagnostics.QueueWarning(_logger, ex, static (logger, error) =>
                logger.LogWarning(error, "AppSurface Docs harvest progress publish failed."));
            lock (_gate)
            {
                SchedulePublicationRetry_NoLock(queuedPublication);
            }
        }
    }

    private void PublishInBackground(
        ProgressPublication publication,
        bool publishCompletionVisit = false)
    {
        PublishInBackground(new QueuedProgressPublication(publication, publishCompletionVisit));
    }

    private void PublishInBackground(QueuedProgressPublication queuedPublication)
    {
        lock (_gate)
        {
            if (IsStopping)
            {
                return;
            }

            if (_backgroundPublicationInFlight)
            {
                _pendingBackgroundPublication = CoalescePendingPublication(_pendingBackgroundPublication, queuedPublication);
                return;
            }

            _backgroundPublicationInFlight = true;
        }

        // A rejected admission means the runtime is stopping and will no longer consume this queue.
        _ = TrySchedulePublication(Lifetime, () => PublishBackgroundQueueAsync(queuedPublication));
    }

    private static bool TrySchedulePublication(AppSurfaceDocsHarvestLifetime? lifetime, Func<Task> publish)
    {
        if (lifetime is not null)
        {
            return lifetime.TryStart(publish);
        }

        _ = publish();
        return true;
    }

    private async Task PublishBackgroundQueueAsync(QueuedProgressPublication queuedPublication)
    {
        PublicationHandoffProbe? handoff = null;
        var ownsBackgroundPublicationClaim = true;
        try
        {
            while (true)
            {
                await PublishAsync(queuedPublication);

                lock (_gate)
                {
                    if (IsStopping || _pendingBackgroundPublication is not { } pendingPublication)
                    {
                        // A successor may claim after the gate opens, so relinquish cleanup ownership first.
                        ownsBackgroundPublicationClaim = false;
                        _backgroundPublicationInFlight = false;
                        handoff = Interlocked.Exchange(ref _publicationHandoffProbe, null);
                        break;
                    }

                    queuedPublication = pendingPublication;
                    _pendingBackgroundPublication = null;
                }
            }

            if (handoff is not null)
            {
                handoff.Released.TrySetResult();
                await handoff.Resume;
            }
        }
        catch (Exception ex) when (!AppSurfaceDocsHarvestDiagnostics.IsProcessFatal(ex))
        {
            AppSurfaceDocsHarvestDiagnostics.QueueWarning(_logger, ex, static (logger, error) =>
                logger.LogWarning(error, "AppSurface Docs harvest progress publication loop stopped."));
        }
        finally
        {
            if (ownsBackgroundPublicationClaim)
            {
                lock (_gate)
                {
                    _backgroundPublicationInFlight = false;
                }
            }

            handoff?.Exited.TrySetResult();
        }
    }

    private bool IsCurrentRunningHarvester_NoLock(string runId, string progressId)
    {
        return _snapshot.State == AppSurfaceDocsHarvestRunState.Running
               && string.Equals(_snapshot.RunId, runId, StringComparison.Ordinal)
               && _snapshot.Harvesters.Any(item => string.Equals(item.ProgressId, progressId, StringComparison.Ordinal)
                                                   && item.Phase != AppSurfaceDocsHarvestProgressPhase.Terminal);
    }

    private AppSurfaceDocsHarvestProgressSnapshot MaterializeTelemetry_NoLock(
        AppSurfaceDocsHarvestProgressSnapshot snapshot)
    {
        if (_harvesterTelemetry.Count == 0)
        {
            return snapshot;
        }

        AppSurfaceDocsHarvesterProgress[]? materializedHarvesters = null;
        for (var index = 0; index < snapshot.Harvesters.Count; index++)
        {
            var harvester = snapshot.Harvesters[index];
            if (!_harvesterTelemetry.TryGetValue(harvester.ProgressId, out var telemetry)
                || (harvester.DocCount == telemetry.DocumentCount
                    && harvester.SourceUnitsProcessed == telemetry.SourceUnitsProcessed))
            {
                continue;
            }

            materializedHarvesters ??= snapshot.Harvesters.ToArray();
            materializedHarvesters[index] = harvester with
            {
                DocCount = telemetry.DocumentCount,
                SourceUnitsProcessed = telemetry.SourceUnitsProcessed
            };
        }

        if (materializedHarvesters is null)
        {
            return snapshot;
        }

        return snapshot with
        {
            TotalDocs = snapshot.State == AppSurfaceDocsHarvestRunState.Running
                ? materializedHarvesters.Sum(harvester => harvester.DocCount)
                : snapshot.TotalDocs,
            Harvesters = materializedHarvesters
        };
    }

    private void SynchronizeHarvesterTelemetry_NoLock(
        IReadOnlyList<AppSurfaceDocsHarvesterProgress> harvesters)
    {
        foreach (var harvester in harvesters)
        {
            if (_harvesterTelemetry.TryGetValue(harvester.ProgressId, out var telemetry))
            {
                telemetry.DocumentCount = harvester.DocCount;
                telemetry.SourceUnitsProcessed = harvester.SourceUnitsProcessed;
            }
            else
            {
                _harvesterTelemetry[harvester.ProgressId] = new HarvesterTelemetry
                {
                    DocumentCount = harvester.DocCount,
                    SourceUnitsProcessed = harvester.SourceUnitsProcessed
                };
            }
        }
    }

    private ProgressPublication CreatePublication_NoLock(AppSurfaceDocsHarvestProgressSnapshot snapshot)
    {
        return new ProgressPublication(snapshot, _generation, ++_revision);
    }

    private static bool IsPublicationNewer(ProgressPublication candidate, ProgressPublication existing)
    {
        return candidate.Generation > existing.Generation
               || (candidate.Generation == existing.Generation && candidate.Revision > existing.Revision);
    }

    private static QueuedProgressPublication CoalescePendingPublication(
        QueuedProgressPublication? pendingPublication,
        QueuedProgressPublication incomingPublication)
    {
        if (pendingPublication is not { } pending
            || IsPublicationNewer(incomingPublication.Publication, pending.Publication))
        {
            return incomingPublication;
        }

        if (incomingPublication.Publication.Generation == pending.Publication.Generation
            && incomingPublication.Publication.Revision == pending.Publication.Revision)
        {
            return pending with
            {
                PublishCompletionVisit = pending.PublishCompletionVisit
                                         || incomingPublication.PublishCompletionVisit
            };
        }

        return pending;
    }

    private AppSurfaceDocsHarvestProgressSnapshot RecordRateSample_NoLock(AppSurfaceDocsHarvestProgressSnapshot snapshot)
    {
        if (!_hasProgressEvidence)
        {
            return snapshot;
        }

        var timestamp = _timeProvider.GetTimestamp();
        var builtInDocuments = _progressInstrumentedHarvesterIds
            .Sum(progressId => _harvesterTelemetry[progressId].DocumentCount);
        AddRateSample_NoLock(builtInDocuments, timestamp);

        RateSample? oldest = null;
        RateSample? newest = null;
        for (var index = 0; index < _rateSamples.Length; index++)
        {
            var sample = _rateSamples[index];
            if (sample is null)
            {
                continue;
            }

            if (newest is null || sample.Value.Timestamp > newest.Value.Timestamp)
            {
                newest = sample;
            }
        }

        if (newest is null)
        {
            return snapshot;
        }

        for (var index = 0; index < _rateSamples.Length; index++)
        {
            var sample = _rateSamples[index];
            if (sample is null
                || _timeProvider.GetElapsedTime(sample.Value.Timestamp, newest.Value.Timestamp) > TimeSpan.FromSeconds(2))
            {
                continue;
            }

            if (oldest is null || sample.Value.Timestamp < oldest.Value.Timestamp)
            {
                oldest = sample;
            }
        }

        if (oldest is null)
        {
            return snapshot;
        }

        var elapsed = _timeProvider.GetElapsedTime(oldest.Value.Timestamp, newest.Value.Timestamp);
        if (elapsed < OrdinaryPublishInterval)
        {
            return snapshot with { BuiltInDocumentsPerSecond = null };
        }

        var delta = newest.Value.DocumentCount - oldest.Value.DocumentCount;
        return snapshot with
        {
            BuiltInDocumentsPerSecond = Math.Max(0, delta) / elapsed.TotalSeconds
        };
    }

    private void AddRateSample_NoLock(int documentCount, long? timestamp = null)
    {
        _rateSamples[_rateSampleNextIndex] = new RateSample(timestamp ?? _timeProvider.GetTimestamp(), documentCount);
        _rateSampleNextIndex = (_rateSampleNextIndex + 1) % RateSampleCapacity;
    }

    private void ScheduleOrdinaryPublish_NoLock()
    {
        if (IsStopping || _ordinaryPublishCancellation is not null)
        {
            return;
        }

        var generation = _generation;
        ScheduleDelayedPublication_NoLock(
            ref _ordinaryPublishCancellation,
            cancellation => FlushOrdinaryPublishAsync(generation, cancellation));
    }

    private async Task FlushOrdinaryPublishAsync(long generation, CancellationTokenSource cancellation)
    {
        using var _ = cancellation;
        try
        {
            await Task.Delay(OrdinaryPublishInterval, _timeProvider, cancellation.Token);
            ProgressPublication? publication = null;
            lock (_gate)
            {
                TryClearScheduledPublication_NoLock(ref _ordinaryPublishCancellation, cancellation);

                if (!cancellation.IsCancellationRequested
                    && generation == _generation
                    && _snapshot.State == AppSurfaceDocsHarvestRunState.Running)
                {
                    var snapshot = RecordRateSample_NoLock(MaterializeTelemetry_NoLock(_snapshot));
                    _snapshot = snapshot;
                    publication = CreatePublication_NoLock(snapshot);
                }
            }

            if (publication is { } pendingPublication)
            {
                PublishInBackground(pendingPublication);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // The scheduled flush was superseded or the run ended before its bounded delay elapsed.
        }
        finally
        {
            lock (_gate)
            {
                TryClearScheduledPublication_NoLock(ref _ordinaryPublishCancellation, cancellation);
            }
        }
    }

    private void CancelOrdinaryPublish_NoLock()
    {
        var cancellation = _ordinaryPublishCancellation;
        _ordinaryPublishCancellation = null;
        cancellation?.Cancel();
    }

    private void SchedulePublicationRetry_NoLock(QueuedProgressPublication queuedPublication)
    {
        if (IsStopping)
        {
            return;
        }

        _pendingPublicationRetry = CoalescePendingPublication(_pendingPublicationRetry, queuedPublication);

        if (_publicationRetryCancellation is not null)
        {
            return;
        }

        ScheduleDelayedPublication_NoLock(ref _publicationRetryCancellation, RetryPendingPublicationAsync);
    }

    private void ScheduleDelayedPublication_NoLock(
        ref CancellationTokenSource? slot,
        Func<CancellationTokenSource, Task> publish)
    {
        var lifetime = Lifetime;
        var cancellation = lifetime is not null
            ? CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token)
            : new CancellationTokenSource();
        slot = cancellation;
        if (!TrySchedulePublication(lifetime, () => publish(cancellation)))
        {
            slot = null;
            cancellation.Dispose();
        }
    }

    private static bool TryClearScheduledPublication_NoLock(
        ref CancellationTokenSource? slot,
        CancellationTokenSource cancellation)
    {
        if (!ReferenceEquals(slot, cancellation))
        {
            return false;
        }

        slot = null;
        return true;
    }

    private async Task RetryPendingPublicationAsync(CancellationTokenSource cancellation)
    {
        using var _ = cancellation;
        try
        {
            await Task.Delay(PublicationRetryInterval, _timeProvider, cancellation.Token);
            QueuedProgressPublication? queuedPublication = null;
            lock (_gate)
            {
                TryClearScheduledPublication_NoLock(ref _publicationRetryCancellation, cancellation);

                if (!cancellation.IsCancellationRequested)
                {
                    queuedPublication = _pendingPublicationRetry;
                    _pendingPublicationRetry = null;
                }
            }

            if (queuedPublication is { } pendingPublication)
            {
                PublishInBackground(pendingPublication);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // A newer run or successful publication cleared the scheduled retry.
        }
        finally
        {
            lock (_gate)
            {
                if (TryClearScheduledPublication_NoLock(ref _publicationRetryCancellation, cancellation))
                {
                    _pendingPublicationRetry = null;
                }
            }
        }
    }

    private void CancelPublicationRetry_NoLock()
    {
        var cancellation = _publicationRetryCancellation;
        _publicationRetryCancellation = null;
        _pendingPublicationRetry = null;
        cancellation?.Cancel();
    }

    private static string FormatPhase(AppSurfaceDocsHarvestProgressPhase phase)
    {
        return phase switch
        {
            AppSurfaceDocsHarvestProgressPhase.Discovering => "is discovering sources",
            AppSurfaceDocsHarvestProgressPhase.Parsing => "is parsing sources",
            AppSurfaceDocsHarvestProgressPhase.Finalizing => "is finalizing output",
            _ => "updated progress"
        };
    }

    private bool CanPublishCompletionVisit(string? runId)
    {
        lock (_gate)
        {
            return CanPublishCompletionVisit_NoLock(runId);
        }
    }

    private bool CanPublishCompletionVisit_NoLock(string? runId) =>
        !IsStopping
        && !string.IsNullOrWhiteSpace(runId)
        && string.Equals(_snapshot.RunId, runId, StringComparison.Ordinal)
        && _snapshot.State == AppSurfaceDocsHarvestRunState.Completed
        && !_completionVisitSuppressedRunIds.Contains(runId);

    private void MarkCompletionVisitPublished(string? runId)
    {
        if (string.IsNullOrWhiteSpace(runId))
        {
            return;
        }

        lock (_gate)
        {
            _completionVisitSuppressedRunIds.Remove(runId);
        }
    }

    /// <summary>
    /// Determines whether a queued-rebuild status update still belongs to the currently retained running snapshot.
    /// </summary>
    /// <param name="supersededRunId">
    /// The run identifier captured when the rebuild was queued, or <see langword="null"/> when the queue marker was
    /// deferred until the next run published its identifier.
    /// </param>
    /// <returns><see langword="true"/> when the current snapshot is the run that should carry queued state.</returns>
    /// <remarks>
    /// This guard prevents delayed queued-state publishes from decorating a fresh rebuild after the original run has
    /// already completed. Callers must hold <c>_gate</c> while invoking this helper so the snapshot and deferred marker are
    /// compared atomically.
    /// </remarks>
    private bool IsQueuedRebuildRun(string? supersededRunId)
    {
        if (!string.IsNullOrWhiteSpace(supersededRunId))
        {
            return string.Equals(_snapshot.RunId, supersededRunId, StringComparison.Ordinal);
        }

        return !string.IsNullOrWhiteSpace(_queuedRebuildRunId)
               && string.Equals(_snapshot.RunId, _queuedRebuildRunId, StringComparison.Ordinal);
    }

    private static IReadOnlyList<AppSurfaceDocsHarvestActivity> AddActivity(
        IReadOnlyList<AppSurfaceDocsHarvestActivity> existing,
        string message)
    {
        return existing
            .Prepend(new AppSurfaceDocsHarvestActivity(DateTimeOffset.UtcNow, message))
            .Take(MaxActivityCount)
            .ToArray();
    }

    private static bool IsTerminalStatus(string status)
    {
        return string.Equals(status, DocHarvesterHealthStatus.Succeeded.ToString(), StringComparison.Ordinal)
               || string.Equals(status, DocHarvesterHealthStatus.ReturnedEmpty.ToString(), StringComparison.Ordinal)
               || string.Equals(status, DocHarvesterHealthStatus.Failed.ToString(), StringComparison.Ordinal)
               || string.Equals(status, DocHarvesterHealthStatus.TimedOut.ToString(), StringComparison.Ordinal)
               || string.Equals(status, DocHarvesterHealthStatus.Canceled.ToString(), StringComparison.Ordinal);
    }

    private static string FriendlyHarvesterName(string harvesterType)
    {
        return harvesterType switch
        {
            nameof(MarkdownHarvester) => "Markdown",
            nameof(CSharpDocHarvester) => "C# API",
            nameof(JavaScriptDocHarvester) => "JavaScript public API",
            _ => harvesterType
        };
    }
}
