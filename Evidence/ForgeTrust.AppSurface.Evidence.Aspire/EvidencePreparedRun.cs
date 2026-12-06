using System.Collections.ObjectModel;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Coverage;
using ForgeTrust.AppSurface.Evidence.Planner;

namespace ForgeTrust.AppSurface.Evidence.Aspire;

public sealed partial class EvidenceHostBootstrap
{
    /// <summary>Prepares local receipt decisions before the consumer composes or starts any required resources.</summary>
    /// <param name="plan">Digest-bound plan selected by changed paths or exact policy profile ID.</param>
    /// <param name="configure">Side-effect-free producer, resource identity and envelope registrations.</param>
    /// <param name="options">Optional reuse, output and cleanup constraints.</param>
    /// <param name="timeProvider">Clock for callback deadlines and current invocation measurements.</param>
    /// <param name="cancellationToken">Preparation cancellation; actual owned work remains retained until settlement.</param>
    /// <returns>An owned single-use prepared run exposing the exact fresh resource closure.</returns>
    /// <exception cref="EvidenceHostException">
    /// The plan combines a legacy contract version with a named selector (<c>reuse.plan_invalid</c>), or the
    /// named plan is supplied with captured patch bytes (<c>reuse.patch_named_profile</c>).
    /// </exception>
    /// <remarks>
    /// Register immutable execution and fixture identities without building an Aspire application. Compose only the
    /// identifiers passed to the RunAsync factory. Dispose the prepared run even when execution is not requested.
    /// Preparation replays the selection from the plan's policy snapshot. A named plan requires
    /// <see cref="EvidenceHostOptions.CapturedPatch"/> to be absent, and its producers receive no patch digest.
    /// Integrated local reuse is informational and cannot provide a protected CI or release claim.
    /// </remarks>
    public static Task<EvidencePreparedRun> PrepareAsync(EvidencePlan plan,
        Action<EvidenceHostPreparationRegistration> configure, EvidenceHostOptions? options = null,
        TimeProvider? timeProvider = null, CancellationToken cancellationToken = default)
        => EvidencePreparedRun.CreateAsync(plan, configure, options ?? new(), timeProvider ?? TimeProvider.System, cancellationToken);
}

/// <summary>Owns a frozen preparation and its single execution through actual resource, producer and child cleanup.</summary>
/// <remarks>
/// A returned incomplete manifest does not terminate in-process code. If callbacks, factory work or disposal exceed
/// a bounded wait, this run retains their actual tasks and native key leases. DisposeAsync joins that same cleanup.
/// Unknown abandoned execution authority is preserved; never use PID, age or lock release to erase it.
/// </remarks>
public sealed class EvidencePreparedRun : IAsyncDisposable
{
    private readonly EvidencePlan _plan;
    private readonly EvidenceHostOptions _executionOptions;
    private readonly TimeProvider _clock;
    private readonly IReadOnlyDictionary<string, PreparedProducerRegistration> _producers;
    private readonly EvidenceResourceGraph _resourceGraph;
    private readonly EvidenceProducerReuseSession _session;
    private readonly EvidenceEnvelopeStatus _envelopeStatus;
    private readonly object _cleanupSync = new();
    private readonly SemaphoreSlim _execution = new(1, 1);
    private readonly CancellationTokenSource _factoryCancellation = new();
    private Task<EvidenceHostResourceScope>? _factoryTask;
    private EvidenceHostResourceScope? _scope;
    private EvidenceHostBootstrap? _host;
    private Task<bool>? _cleanup;
    private Exception? _factoryCancellationFailure;
    private bool _used;
    private bool _disposed;

    private EvidencePreparedRun(EvidencePlan plan, EvidenceHostOptions executionOptions, TimeProvider clock,
        IReadOnlyDictionary<string, PreparedProducerRegistration> producers,
        EvidenceProducerReuseSession session, EvidenceEnvelopeStatus envelopeStatus, EvidenceResourceGraph resourceGraph,
        IReadOnlyDictionary<string, string> artifactDirectories)
    {
        (_plan, _executionOptions, _clock, _producers, _session, _envelopeStatus, _resourceGraph) =
            (plan, executionOptions, clock, producers, session, envelopeStatus, resourceGraph);
        ArtifactDirectories = artifactDirectories;
        RequiredResourceIds = resourceGraph.GetRequiredResourceIds(plan,
            plan.Profile.Producers.Where(producer => !session.ReusedResults.ContainsKey(producer.Id)));
    }

    /// <summary>Gets the immutable sorted resource IDs that this prepared run must start.</summary>
    /// <remarks>
    /// Contract 1.0 includes every declared profile resource, including unused resources, to preserve legacy resource
    /// reporting. Contracts 1.1 and 1.2 include the transitive closure required by fresh producers; verified restored
    /// producers contribute no startup requirement. The factory is not invoked when the resulting list is empty.
    /// </remarks>
    public IReadOnlyList<string> RequiredResourceIds { get; }

    /// <summary>Gets the frozen original plan used for current obligations and digest binding.</summary>
    /// <remarks>The selected profile and policy snapshot expose read-only declaration collections, including nested test and coverage lists.</remarks>
    public EvidencePlan Plan => _plan;

    /// <summary>Gets the resolved current invocation output root.</summary>
    public string ArtifactDirectory => _executionOptions.ArtifactDirectory!;

    /// <summary>Gets each producer's controlled artifact root, indexed by its unchanged declaration identifier.</summary>
    /// <remarks>Producer identifiers are opaque; consumers must use this map rather than treating an identifier as a filesystem path.</remarks>
    public IReadOnlyDictionary<string, string> ArtifactDirectories { get; }

    /// <summary>Gets bounded current producer decisions with stable reasons and safe recovery guidance.</summary>
    public IReadOnlyList<EvidenceReuseDecision> Decisions => Array.AsReadOnly(_session.Decisions.Select(static decision =>
        new EvidenceReuseDecision(decision.ProducerId, decision.Status switch
        {
            EvidenceProducerReuseStatus.Hit => EvidenceReuseStatus.Hit,
            EvidenceProducerReuseStatus.Miss => EvidenceReuseStatus.Miss,
            EvidenceProducerReuseStatus.Ineligible => EvidenceReuseStatus.Ineligible,
            _ => EvidenceReuseStatus.Unavailable,
        }, decision.Reason, decision.Diagnostic, decision.ProducerKey, decision.OriginCompletedAt, decision.OriginElapsedMilliseconds)).ToArray());

    internal static async Task<EvidencePreparedRun> CreateAsync(EvidencePlan plan,
        Action<EvidenceHostPreparationRegistration> configure, EvidenceHostOptions options,
        TimeProvider clock, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(configure);
        cancellationToken.ThrowIfCancellationRequested();
        if (options.VerifyReuse && !options.Reuse)
            throw new EvidenceHostException("reuse.verify_requires_reuse", "A reuse audit requires opt-in reuse.", "Enable Reuse or remove VerifyReuse.");
        if (plan.ContractVersion == EvidenceContractVersions.V12
            && plan.RequestedProfileId is not null && options.CapturedPatch is not null)
            throw new EvidenceHostException("reuse.patch_named_profile", "A named profile cannot consume captured patch bytes.", "Remove CapturedPatch or prepare a path-based plan with its matching patch.");
        EvidenceProducerReuseOptions.ValidateCapturedPatch(options.CapturedPatch, nameof(options));
        if (!EvidenceExecutionTimeouts.IsValidProducerCleanup(options.ProducerCleanupTimeout)
            || !EvidenceExecutionTimeouts.IsValidReceiptWait(options.ReceiptWaitTimeout))
            throw new ArgumentOutOfRangeException(nameof(options), "Cleanup must be positive and at most one minute; receipt waiting must be finite and positive.");
        if (options.Reuse && (options.RequireTrustedEnvelope
            || EvidenceReuseContext.IsProtected(plan.Profile.Scope, options.EnvironmentReader)))
            throw new EvidenceHostException("reuse.local_only", "Reuse cannot supply protected CI or release evidence.", "Run the eager or prepared host fresh without reuse.");

        var frozen = FreezePlan(plan);
        var registration = new EvidenceHostPreparationRegistration();
        EvidenceProducerReuseSession? session = null;
        EvidencePreparedRun? prepared = null;
        try
        {
            configure(registration);
            var producers = registration.Freeze();
            var resourceGraph = ValidateRegistrations(frozen, registration, producers);
            var envelopeStatus = EvidenceEnvelopeStatus.NotRequired;
            if (options.RequireTrustedEnvelope || frozen.Profile.Scope == EvidenceProfileScope.Release)
            {
                if (registration.EnvelopeVerifier is null)
                    throw new EvidenceHostException("ASEVD302", "Trusted preparation has no execution-envelope verifier.", "Register the protected CI verifier before preparation.");
                var envelope = await registration.EnvelopeVerifier.VerifyAsync(frozen, cancellationToken).ConfigureAwait(false);
                if (!envelope.Accepted)
                    throw new EvidenceHostException("reuse.envelope_invalid", "The explicit execution envelope was not accepted.", "Fix the envelope before starting resources.");
                envelopeStatus = EvidenceEnvelopeStatus.ValidatedNotAttested;
            }
            var output = options.Reuse ? EvidenceReuseOutput.CreateFreshRoot(options.ArtifactDirectory, Path.Join("TestResults", "evidence"))
                : Path.GetFullPath(options.ArtifactDirectory ?? Path.Join("TestResults", "evidence", "artifacts"));
            var executionOptions = new EvidenceHostOptions(options.RequireTrustedEnvelope, output)
            {
                ProducerCleanupTimeout = options.ProducerCleanupTimeout,
            };
            var bindings = producers.ToDictionary(static pair => pair.Key, static pair =>
                new EvidenceReuseProducerRegistration(pair.Value.Producer, pair.Value.ImplementationIdentity, pair.Value.ToolIdentity), StringComparer.Ordinal);
            var artifactDirectories = new ReadOnlyDictionary<string, string>(frozen.Profile.Producers.ToDictionary(static producer => producer.Id,
                producer => Path.Combine([output, .. EvidenceReuseOutput.GetCustodyComponents(producer.Id)]), StringComparer.Ordinal));
            session = await EvidenceProducerReuseSession.PrepareAsync(frozen, bindings, registration.ResourceIdentities,
                new(options.Reuse, Path.GetFullPath(options.RepositoryRoot ?? GitRepositoryRootResolver.FindRepositoryRoot(Directory.GetCurrentDirectory())), options.ReceiptStore,
                    options.ReceiptWaitTimeout, options.ProducerCleanupTimeout, options.VerifyReuse, false, options.CapturedPatch, clock)
                {
                    ForbiddenRoots = [output],
                    GetEnvironmentVariable = options.EnvironmentReader,
                    WaitProgress = options.ReceiptWaitProgress is { } progress
                        ? (prefix, elapsed, remaining) => progress.Report(new(prefix, elapsed, remaining)) : null,
                }, producer => artifactDirectories[producer.Id], cancellationToken).ConfigureAwait(false);
            prepared = new EvidencePreparedRun(frozen, executionOptions, clock, producers, session, envelopeStatus, resourceGraph, artifactDirectories);
            if (session.IsCancelled)
            {
                prepared.ObserveCleanup();
                throw new OperationCanceledException(cancellationToken);
            }
            return prepared;
        }
        catch
        {
            if (prepared is null) await DisposeUntransferredAsync(registration, session).ConfigureAwait(false);
            throw;
        }
    }

    private static async Task DisposeUntransferredAsync(EvidenceHostPreparationRegistration registration, EvidenceProducerReuseSession? session)
    {
        Exception? fatal = null;
        if (session is not null)
        {
            try { await session.JoinKeyMaterialAsync().ConfigureAwait(false); }
            catch (Exception exception) when (EvidenceHostBootstrap.IsNonFatalException(exception)) { }
            catch (Exception exception) { fatal = exception; }
        }
        var disposal = await EvidenceOwnerDisposal.DisposeAsync(
            registration.Freeze().Values.Select(static value => value.Producer),
            new HashSet<object>(ReferenceEqualityComparer.Instance)).ConfigureAwait(false);
        fatal ??= disposal.FirstFatalFailure;
        if (session is not null)
        {
            try { await session.DisposeAsync().ConfigureAwait(false); }
            catch (Exception exception) when (EvidenceHostBootstrap.IsNonFatalException(exception)) { }
            catch (Exception exception) { fatal ??= exception; }
        }
        if (fatal is not null) ExceptionDispatchInfo.Capture(fatal).Throw();
    }

    /// <summary>Runs once, creating only the exact resource set that fresh producers require.</summary>
    /// <param name="createResources">Factory transferring the requested readiness instances and application owner; partial construction remains factory-owned.</param>
    /// <param name="observationOnly">Whether an otherwise fresh completion is informational.</param>
    /// <param name="cancellationToken">Invocation cancellation, forwarded to actual factory and producer work.</param>
    /// <returns>The current digest-bound manifest after bounded execution and cleanup waits.</returns>
    /// <remarks>
    /// Cancellation or a disposal request that wins the handoff retains any returned scope for cleanup without
    /// starting readiness or producers, even if disposal has yet to signal factory cancellation.
    /// Disposal after admission joins the owned run.
    /// <para>
    /// Returning does not mean cleanup finished. When no host was created, for example because the factory threw, was
    /// cancelled or returned after disposal won, producer and resource disposal happens only in background cleanup that
    /// this method starts but does not await. Await <see cref="DisposeAsync()"/> before relying on producer or resource
    /// disposal having finished. Disposal rethrows a fatal cleanup failure and a failure of the factory cancellation
    /// callback, but not a nonfatal producer or resource disposal failure: that failure leaves reuse authority
    /// unsettled, and the manifest this method already returned does not reflect it.
    /// </para>
    /// </remarks>
    public async Task<EvidenceManifest> RunAsync(
        Func<IReadOnlyList<string>, CancellationToken, ValueTask<EvidenceHostResourceScope>> createResources,
        bool observationOnly = false, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(createResources);
        await _execution.WaitAsync(cancellationToken).ConfigureAwait(false);
        var executionStarted = false;
        try
        {
            lock (_cleanupSync)
                ObjectDisposedException.ThrowIf(_disposed, this);
            if (_used) throw new InvalidOperationException("Prepared Evidence runs execute exactly once.");
            _used = true;
            EvidenceHostRegistration.ValidatePreparedProducerIds(_producers);
            if (!await _session.BeginExecutionAsync(cancellationToken).ConfigureAwait(false))
                return FailureManifest(_session.IsCancelled ? EvidenceProducerOutcome.Cancelled : EvidenceProducerOutcome.Unavailable,
                    "reuse.preparation_unavailable: Preparation could not safely authorize execution; inspect Decisions before retrying.", observationOnly);
            executionStarted = true;
            using var cancellation = cancellationToken.Register(RequestFactoryCancellation);
            if (RequiredResourceIds.Count != 0)
            {
                // Own synchronous factory work before its ValueTask is returned as well as asynchronous startup.
                _factoryTask = Task.Run(async () => await createResources(RequiredResourceIds, _factoryCancellation.Token).ConfigureAwait(false));
                _scope = await _factoryTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            var executionRegistration = EvidenceHostRegistration.CreateForPreparedExecution(
                _producers, _scope?.Resources, RequiredResourceIds);
            lock (_cleanupSync)
            {
                // The disposal claim wins even before cancellation callbacks run outside this lock.
                if (_disposed) return CancelledWithOwnedWork(observationOnly);
                _factoryCancellation.Token.ThrowIfCancellationRequested();
                _host = EvidenceHostBootstrap.CreatePreparedExecution(_plan, executionRegistration, _executionOptions, _clock,
                    new EvidencePreparedExecution(
                        _session.ReusedResults,
                        RequiredResourceIds.ToHashSet(StringComparer.Ordinal),
                        _scope,
                        _resourceGraph,
                        _session.GetWriter,
                        _session.BeforeCleanupAsync,
                        _envelopeStatus,
                        _session.ExecutionId,
                        id => _session.GetChildLifetime(id)?.Environment));
            }
            var manifest = await _host.RunAsync(observationOnly, cancellationToken).ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested)
                return FailureManifest(EvidenceProducerOutcome.Cancelled,
                    "reuse.cancelled: The invocation was cancelled; no receipt is published.", observationOnly,
                    manifest.ResourceResults, manifest.Metrics);
            return await _session.CompleteAsync(manifest, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || _factoryCancellation.IsCancellationRequested)
        {
            RequestFactoryCancellation();
            return CancelledWithOwnedWork(observationOnly);
        }
        catch (Exception exception) when (executionStarted && EvidenceHostBootstrap.IsNonFatalException(exception) && exception is not EvidenceHostException)
        {
            return FailureManifest(EvidenceProducerOutcome.Unavailable,
                $"reuse.execution_unavailable: Prepared resource startup or execution failed ({exception.GetType().Name}). Fix that local failure and retry; owned work remains retained until cleanup settles.", observationOnly);
        }
        finally
        {
            ObserveCleanup();
            _execution.Release();
        }
    }

    private EvidenceManifest CancelledWithOwnedWork(bool observationOnly)
        => FailureManifest(EvidenceProducerOutcome.Cancelled,
            "reuse.cancelled: The invocation was cancelled; actual factory and cleanup ownership remains retained.", observationOnly);

    private EvidenceManifest FailureManifest(EvidenceProducerOutcome outcome, string diagnostic, bool observationOnly,
        IReadOnlyList<EvidenceResourceResult>? actualResources = null, EvidenceExecutionMetrics? actualMetrics = null)
    {
        var results = EvidenceHostBootstrap.BuildProducerFailureResults(
            _plan.Profile, _session.ReusedResults, outcome, diagnostic);
        var resources = _plan.Profile.Resources.Select(resource => new EvidenceResourceResult(resource.Id,
            RequiredResourceIds.Contains(resource.Id, StringComparer.Ordinal) ? EvidenceResourceOutcome.Unavailable : EvidenceResourceOutcome.NotRequiredForExecution,
            0, RequiredResourceIds.Contains(resource.Id, StringComparer.Ordinal) ? diagnostic : null)).ToArray();
        return EvidenceManifestBuilder.Build(_plan, results, observationOnly, _envelopeStatus, actualResources ?? resources,
            actualMetrics ?? new EvidenceExecutionMetrics(CleanupCompleted: false, CleanupDiagnostic: "Actual owned work is retained until settlement; inspect Decisions."));
    }

    private void ObserveCleanup()
    {
        Task<bool> cleanup;
        lock (_cleanupSync) cleanup = _cleanup ??= Task.Run(CleanupAsync);
        _ = cleanup.ContinueWith(static task => _ = task.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private async Task<bool> CleanupAsync()
    {
        Exception? fatal = null;
        var settled = true;
        try { await _session.JoinKeyMaterialAsync().ConfigureAwait(false); }
        catch (Exception exception) { RecordFailure(exception); }
        if (_factoryTask is not null)
        {
            try { _scope ??= await _factoryTask.ConfigureAwait(false); }
            catch (Exception exception) when (EvidenceHostBootstrap.IsNonFatalException(exception)) { /* Factory owns its partial construction on failure. */ }
            catch (Exception exception) { RecordFailure(exception); }
        }
        // A bounded producer return may leave an enrolled child using the application's resources.
        // Join its actual handler before disposing any producer registration or resource scope.
        try { settled &= await _session.JoinActualTasksAsync().ConfigureAwait(false); }
        catch (Exception exception) { RecordFailure(exception); }
        try
        {
            if (_host is not null) settled &= await _host.JoinPreparedOwnershipAsync(() => _session.AreChildrenSettled).ConfigureAwait(false);
            else if (_session.AreChildrenSettled)
            {
                var disposal = await EvidenceOwnerDisposal.DisposePreparedAsync(
                    _producers.Values.Select(static producer => producer.Producer), _scope).ConfigureAwait(false);
                settled &= disposal is { FirstNonFatalFailure: null, FirstFatalFailure: null };
                fatal ??= disposal.FirstFatalFailure;
            }
        }
        catch (Exception exception) { RecordFailure(exception); }
        try { _session.CompleteUnsuccessfulSettlement(settled); }
        finally { await _session.DisposeAsync().ConfigureAwait(false); }
        if (fatal is not null) ExceptionDispatchInfo.Capture(fatal).Throw();
        return settled;

        void RecordFailure(Exception exception)
        {
            settled = false;
            if (!EvidenceHostBootstrap.IsNonFatalException(exception)) fatal ??= exception;
        }
    }

    /// <summary>Requests factory cancellation and joins actual cleanup before releasing execution ownership.</summary>
    /// <returns>The actual cleanup operation; this does not interpret a grace timeout as termination.</returns>
    /// <remarks>Cancellation is requested before joining an active run. A throwing cancellation callback is retained
    /// while actual factory and owner cleanup are joined, then rethrown; cleanup failures remain primary.</remarks>
    public ValueTask DisposeAsync() => DisposeAsync(beforeFactoryCancellationForTests: null);

    /// <summary>Lets tests pause the first disposal after claiming ownership and before signaling the factory.</summary>
    /// <param name="beforeFactoryCancellationForTests">Optional async gate run outside the handoff lock.</param>
    internal async ValueTask DisposeAsync(Func<Task>? beforeFactoryCancellationForTests)
    {
        var requestCancellation = false;
        lock (_cleanupSync)
        {
            if (!_disposed)
            {
                _disposed = true;
                requestCancellation = true;
            }
        }
        if (requestCancellation)
        {
            if (beforeFactoryCancellationForTests is not null)
                await beforeFactoryCancellationForTests().ConfigureAwait(false);
            RequestFactoryCancellation();
        }
        await _execution.WaitAsync().ConfigureAwait(false);
        try { ObserveCleanup(); }
        finally { _execution.Release(); }
        try { await _cleanup!.ConfigureAwait(false); }
        finally { lock (_cleanupSync) _factoryCancellation.Dispose(); }
        if (_factoryCancellationFailure is not null)
            ExceptionDispatchInfo.Capture(_factoryCancellationFailure).Throw();
    }

    private void RequestFactoryCancellation()
    {
        try { _factoryCancellation.Cancel(); }
        catch (Exception exception)
        {
            lock (_cleanupSync) _factoryCancellationFailure ??= exception;
        }
    }

    private static EvidenceResourceGraph ValidateRegistrations(EvidencePlan plan, EvidenceHostPreparationRegistration registration,
        IReadOnlyDictionary<string, PreparedProducerRegistration> producers)
    {
        if (EvidenceProfileLimits.ExceedsLimits(plan.Profile))
            throw new EvidenceHostException("ASEVD301", "The plan exceeds Evidence profile limits.", "Split it into bounded profiles.");
        if (!plan.Profile.Producers.Select(static producer => producer.Id).Order(StringComparer.Ordinal).SequenceEqual(producers.Keys.Order(StringComparer.Ordinal), StringComparer.Ordinal)
            || producers.Any(pair => pair.Value.Producer.Id != pair.Key))
            throw new EvidenceHostException("ASEVD303", "Every selected producer needs one explicit immutable registration.", "Register exactly the selected producers before preparation.");
        if (!plan.Profile.Resources.Select(static resource => resource.Id).Order(StringComparer.Ordinal).SequenceEqual(registration.ResourceIdentities.Keys.Order(StringComparer.Ordinal), StringComparer.Ordinal))
            throw new EvidenceHostException("ASEVD302", "Every selected resource needs one explicit fixture identity, including unused resources.", "Register exact resource identities before preparation; do not start readiness instances here.");
        var resourceGraph = new EvidenceResourceGraph(plan.Profile.Resources);
        resourceGraph.ValidatePreparation(plan.Profile.Producers);
        return resourceGraph;
    }

    private static EvidencePlan FreezePlan(EvidencePlan plan)
    {
        EvidencePlan frozen;
        try
        {
            frozen = EvidenceCanonicalJson.Deserialize<EvidencePlan>(EvidenceCanonicalJson.Serialize(plan));
        }
        catch (JsonException) when (plan.ContractVersion == EvidenceContractVersions.V12 || plan.RequestedProfileId is not null)
        {
            throw new EvidenceHostException("reuse.plan_invalid", "The supplied named plan or recorded selection is invalid.",
                "Resolve the named profile from a complete policy before preparation.");
        }

        if (!EvidenceManifestBuilder.VerifyPlanIntegrity(frozen))
            throw new EvidenceHostException("reuse.plan_invalid", "The supplied plan or policy digest is invalid.", "Resolve a current policy into a digest-bound plan before preparation.");
        var resolved = new EvidencePlanner().ResolveRecordedPlan(frozen);
        if (!string.Equals(resolved.PlanDigest, frozen.PlanDigest, StringComparison.Ordinal))
            throw new EvidenceHostException("reuse.plan_invalid", "The plan is inconsistent with its current policy resolution.", "Resolve the complete policy before preparation; do not manufacture selected profile or claim fields.");
        static IReadOnlyList<T> Copy<T>(IEnumerable<T> values) => new ReadOnlyCollection<T>(values.ToArray());
        static EvidenceProducerDeclaration Producer(EvidenceProducerDeclaration producer) => producer with
        {
            RequiredResources = Copy(producer.RequiredResources),
            AssertionIds = Copy(producer.AssertionIds),
            ArtifactSlots = Copy(producer.ArtifactSlots),
            Inputs = producer.Inputs is { } inputs ? new(Copy(inputs.Include), Copy(inputs.Exclude)) : null,
            Test = producer.Test is { } test ? test with { Projects = Copy(test.Projects) } : null,
            CoverageScope = producer.CoverageScope is { } scope
                ? scope with { Projects = Copy(scope.Projects), Sources = Copy(scope.Sources) }
                : null,
        };
        static EvidenceProfile Profile(EvidenceProfile profile) => profile with
        {
            Producers = Copy(profile.Producers.Select(Producer)),
            Resources = Copy(profile.Resources.Select(resource => resource with { Requires = Copy(resource.Requires) })),
            Obligations = Copy(profile.Obligations.Select(obligation => obligation with { RequiredProducerIds = Copy(obligation.RequiredProducerIds) })),
        };
        return frozen with
        {
            Profile = Profile(frozen.Profile),
            ChangedPaths = Copy(frozen.ChangedPaths),
            MatchedRuleIds = Copy(frozen.MatchedRuleIds),
            PolicySnapshot = frozen.PolicySnapshot! with { Profiles = Copy(frozen.PolicySnapshot!.Profiles.Select(Profile)), Rules = Copy(frozen.PolicySnapshot.Rules) },
        };
    }
}
