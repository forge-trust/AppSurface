using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using ForgeTrust.AppSurface.Auth.Keycloak;
using ForgeTrust.AppSurface.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using static ForgeTrust.AppSurface.Auth.Aspire.Keycloak.AppSurfaceKeycloakDiagnosticCodes;
using static ForgeTrust.AppSurface.Auth.Aspire.Keycloak.AppSurfaceKeycloakException;
using static ForgeTrust.AppSurface.Auth.Aspire.Keycloak.AppSurfaceKeycloakSupervisedOptions;
using static ForgeTrust.AppSurface.Auth.Aspire.Keycloak.SupervisedKeycloakOwnership;
using static ForgeTrust.AppSurface.Auth.Aspire.Keycloak.SupervisedKeycloakRunLayout;

namespace ForgeTrust.AppSurface.Auth.Aspire.Keycloak;

/// <summary>Coordinates actual container execution behind normal Aspire registration and observable completion handles.</summary>
/// <remarks>
/// Candidate supervised backend. The graph handles are explicitly started diagnostic/completion resources; the package
/// owns the container namespace. Call RunAsync rather than app.RunAsync so teardown has an explicit nonzero result.
/// Host ProjectResource seeds are rejected. This profile currently qualifies macOS ARM64 with Linux ARM64 Docker.
/// </remarks>
public sealed class AppSurfaceKeycloakSupervisedRun
{
    private readonly IDistributedApplicationBuilder _builder;
    private readonly AppSurfaceKeycloakOptions _options;
    private readonly SupervisedKeycloakRunStager _stager;
    private readonly AppSurfaceKeycloakSupervisedOptions _execution;
    private readonly AppSurfaceKeycloakCredentialSnapshot _bindings;
    private readonly AppSurfaceKeycloakThemeRegistrationState? _theme;
    private readonly string _keycloakImage;
    private readonly string _transportOrigin;
    private readonly List<RegisteredWorkload> _workloads = [];
    private readonly TaskCompletionSource<RunFailure> _failure = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _work = new();
    private readonly SupervisedDocker _docker;
    private readonly Func<HttpClient>? _httpClient;
    private IReadOnlyList<string> _privateValues = [];
    private SupervisedVolumeLease? _lease;
    private SupervisedKeycloakOwnership? _ownership;
    private ResourceNotificationService? _notifications;
    private Task? _workflow;
    private AppSurfaceKeycloakOwnerConnection? _ownerConnection;
    private bool _useHistoricalServerUser;
    private volatile bool _ready;
    private volatile string? _terminalCode;
    private IResourceBuilder<KeycloakResource> _keycloak = null!;
    private bool _sealed;
    private readonly string _workerSource;
    private ImmutableDictionary<string, string> _publicInputs = ImmutableDictionary<string, string>.Empty;

    private AppSurfaceKeycloakSupervisedRun(IDistributedApplicationBuilder builder, AppSurfaceKeycloakRegistrationSnapshot registration,
        AppSurfaceKeycloakCredentialSnapshot bindings, SupervisedDocker? docker, Func<HttpClient>? httpClient)
    {
        _builder = builder;
        _options = registration.Options;
        _execution = _options.SupervisedExecution!;
        _bindings = bindings;
        _docker = docker ?? new(_execution.DockerEndpoint);
        _theme = registration.Theme;
        _keycloakImage = _theme?.BaseImage.Value
            ?? (_execution.KeycloakImage == QualifiedKeycloakImage ? TaggedQualifiedKeycloakImage : _execution.KeycloakImage);
        _transportOrigin = registration.TransportOrigin.OriginalString;
        _httpClient = httpClient;
        OwnerId = Guid.NewGuid().ToString("N");
        _stager = new(_execution.RunRoot, OwnerId, registration);
        _workerSource = AppSurfaceKeycloakRealmReadyWorker.ResolveSupervisedDirectory();
    }

    /// <summary>Gets this run's opaque owner id; supplying it never authorizes recovery without verification.</summary>
    public string OwnerId { get; }
    /// <summary>Gets the private run directory that will be created only under ownership.</summary>
    public string RunDirectory => _stager.RunDirectory;
    /// <summary>Gets the normal Aspire completion handle for the actual finite generic worker.</summary>
    public AppSurfaceKeycloakRealmReady RealmReady { get; private set; } = null!;
    /// <summary>Gets the terminal diagnostic, the first latched failure, or the current readiness status.</summary>
    public string DiagnosticCode => _terminalCode ?? Failure?.Code ?? (_ready ? "Ready" : UnexpectedFailure);

    private RunFailure? Failure => _failure.Task.IsCompletedSuccessfully ? _failure.Task.Result : null;

    internal static bool HasQualifiedKeycloakImageIdentity(string image)
    {
        try
        {
            return string.Equals(AppSurfaceKeycloakImageReference.ParseRepositoryDigest(image),
                QualifiedKeycloakImage, StringComparison.Ordinal);
        }
        catch (AppSurfaceKeycloakException)
        {
            return false;
        }
    }

    internal Func<CancellationToken, Task>? BeforeCleanObservation { get; set; }
    internal bool InjectUnverifiedStop { get; set; }
    /// <summary>Exposes staging and workload lifecycle observations only to coordinated tests.</summary>
    internal Func<string, CancellationToken, Task>? LifecycleObservation { get; set; }

    /// <summary>Verifies an expected stopped owner and clears only its active marker, before constructing an Aspire graph.</summary>
    /// <param name="execution">The same local Docker socket, lease root, run root, and pinned observer runtime image.</param>
    /// <param name="volumeName">The same explicit physical volume name recorded by the failed run.</param>
    /// <param name="expectedOwnerId">Exact owner id from the retained private marker.</param>
    /// <param name="cancellationToken">Cancels verification without granting a stop or clear.</param>
    /// <returns>A recovery-only result. The host must exit rather than continuing ordinary startup.</returns>
    /// <remarks>No administrator/client/seed value is resolved. No workload is started, stopped or killed. Metadata-only observation helpers are separately bounded.</remarks>
    /// <exception cref="ArgumentException">The expected owner ID is malformed.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="execution"/> is null.</exception>
    /// <exception cref="AppSurfaceKeycloakException">The settings are invalid, or recovery could not verify and clear the marker. Recovery refusals use ASKEYC033 and a safe reason.</exception>
    /// <exception cref="OperationCanceledException">The caller cancelled recovery or the recovery deadline cancelled verification.</exception>
    /// <exception cref="TimeoutException">The recovery deadline elapsed before cancellation was observed.</exception>
    public static Task<AppSurfaceKeycloakSupervisedRecoveryResult> VerifyStoppedAndClearAsync(
        AppSurfaceKeycloakSupervisedOptions execution, string volumeName, string expectedOwnerId, CancellationToken cancellationToken = default)
        => VerifyStoppedAndClearAsync(execution, volumeName, expectedOwnerId, null, cancellationToken);

    /// <summary>Performs the same recovery with optional observation at the final compare-and-clear window.</summary>
    /// <remarks>Coordinated proof can hold the window under the native lease. Tests may supply deterministic Docker inventory.</remarks>
    internal static async Task<AppSurfaceKeycloakSupervisedRecoveryResult> VerifyStoppedAndClearAsync(
        AppSurfaceKeycloakSupervisedOptions execution, string volumeName, string expectedOwnerId,
        Func<CancellationToken, Task>? beforeClear, CancellationToken cancellationToken = default, SupervisedDocker? docker = null)
    {
        ArgumentNullException.ThrowIfNull(execution);
        if (!KeycloakWorkerProtocol.IsOwnerId(expectedOwnerId)) throw new ArgumentException("Invalid expected owner.", nameof(expectedOwnerId));
        var settings = execution.SnapshotOwnership();
        docker ??= new SupervisedDocker(settings.DockerEndpoint);
        using var deadline = new SupervisedKeycloakStopDeadline(cancellationToken);
        try
        {
            var daemon = await docker.DaemonAsync(deadline.Token);
            using var lease = SupervisedVolumeLease.Acquire(settings.LeaseRoot, daemon, volumeName);
            if (!lease.HasActive) throw RecoveryUnverified("NoActiveMarker");
            var bytes = lease.ReadActive();
            var active = ActiveRecord.ReadForRecovery(bytes);
            if (active is null || !active.IsEligibleForRecovery()) throw RecoveryUnverified("IneligibleMarker");
            if (active.OwnerId != expectedOwnerId || active.DaemonId != daemon || active.VolumeName != volumeName
                || active.RunRoot != PathUtils.PathUnder(settings.RunRoot, expectedOwnerId))
                throw RecoveryUnverified("OwnerMismatch");
            if (!QualifiedProcessIdentity.Stopped(active.OwnerProcess)) throw RecoveryUnverified("OwnerStillRunning");
            QualifiedLeaseDirectory.ValidatePrivateDirectory(active.RunRoot);
            var verifier = new SupervisedKeycloakOwnership(docker, settings.RuntimeImage, lease, active);
            await verifier.VerifyStoppedForRecoveryAsync(bytes, deadline.Token);
            if (beforeClear is not null) await beforeClear(deadline.Token);
            lease.ClearActive(deadline, bytes);
        }
        catch (QualifiedOwnershipFailure error)
        {
            throw RecoveryUnverified(error.Kind);
        }
        catch (JsonException)
        {
            throw RecoveryUnverified("MalformedMetadata");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            throw RecoveryUnverified("InventoryUnavailable");
        }
        System.Console.Error.WriteLine("AppSurface Keycloak recovery-only completed; workloads_started=false; remove request then rerun.");
        return new("RecoveryOnlyCompleted", false, true);
    }

    // Reasons come from fixed verification labels and QualifiedOwnershipFailure.Kind, never exception messages.
    private static AppSurfaceKeycloakException RecoveryUnverified(string reason) =>
        new(RecoveryRejected, $"Guarded Keycloak recovery refused to clear the active marker. Reason: {reason}. Workloads started: false.");

    /// <summary>Registers the supervised graph from the single validated registration snapshot.</summary>
    /// <remarks>Defers ownership and private input resolution until start. Tests can supply deterministic inventory and HTTP responses.</remarks>
    internal static AppSurfaceKeycloakResource Register(IDistributedApplicationBuilder builder, string name,
        AppSurfaceKeycloakRegistrationSnapshot registration, AppSurfaceKeycloakCredentialSnapshot bindings, SupervisedDocker? docker = null,
        Func<HttpClient>? httpClient = null)
    {
        var options = registration.Options;
        if (string.IsNullOrWhiteSpace(name) || name.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'))
            throw InvalidRegistration("The Keycloak resource name is invalid.", "Use a nonempty name containing only ASCII letters, digits, or hyphens.");
        if (options.SeededUsers.Count != 0)
            throw InvalidRegistration("Supervised registration requires an empty SeededUsers collection.",
                "Clear SeededUsers and register the required consumer workloads with WithSeed.");
        if (!options.RequireIdentitySeed)
            throw InvalidRegistration("Supervised registration requires RequireIdentitySeed.",
                "Set RequireIdentitySeed to true and register the required consumer workloads with WithSeed.");
        if (!IsSupportedIssuer(options))
            throw InvalidRegistration("Authority is invalid for supervised Keycloak.",
                "Omit Authority to use the default, or use an HTTPS issuer for the configured realm on the Keycloak loopback port or an approved HTTPS origin.");
        var theme = registration.Theme;
        if (theme is not null && theme.SourceDirectory.Any(character => character == ',' || char.IsControl(character)))
            throw InvalidRegistration("LoginTheme.SourceDirectory is invalid for a supervised mount.",
                "Use a resolved theme directory path without commas or control characters.");
        var run = new AppSurfaceKeycloakSupervisedRun(builder, registration, bindings, docker, httpClient);
        var keycloak = builder.AddKeycloak(name, adminUsername: bindings.AdminUsername, adminPassword: bindings.AdminPassword)
            .WithExplicitStart();
        // The namespace backend supplies private bootstrap, TLS and fixed loopback ports. Never project official
        // bootstrap parameters into ordinary resource environment callbacks or reserve DCP proxy endpoints.
        foreach (var annotation in keycloak.Resource.Annotations.Where(a => a is EnvironmentCallbackAnnotation or CommandLineArgsCallbackAnnotation
                     or EndpointAnnotation or HealthCheckAnnotation).ToArray()) keycloak.Resource.Annotations.Remove(annotation);
        run._keycloak = keycloak;
        if (options.PersistentVolumeName is not null) keycloak.WithDataVolume(options.PersistentVolumeName);
        else if (options.UsePersistentDataVolume) keycloak.WithDataVolume();
        run.RealmReady = new(run.AddLifecycleHandle(name + "-realm-ready").WaitFor(keycloak));
        var wrapper = new AppSurfaceKeycloakResource(keycloak, registration.Projection, run, theme?.Registration);
        builder.OnBeforeStart(async (BeforeStartEvent e, CancellationToken ct) =>
        {
            run._sealed = true;
            foreach (var endpoint in keycloak.Resource.Annotations.OfType<EndpointAnnotation>()) endpoint.TargetPort ??= 9000;
            run._notifications = e.Services.GetRequiredService<ResourceNotificationService>();
            try { await run.PrepareAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (AppSurfaceKeycloakException error) when (error.Code is OwnershipUnavailable or OwnershipConflict)
            {
                run._failure.TrySetResult(new(error.Code, FailurePhase.Preparation));
                throw;
            }
            catch
            {
                run._failure.TrySetResult(new(OwnershipUnavailable, FailurePhase.Preparation));
                throw ForSupervisedExecution(OwnershipUnavailable);
            }
        });
        builder.Eventing.Subscribe<AfterResourcesCreatedEvent>((e, ct) =>
        {
            run._workflow = run.WorkflowAsync();
            return Task.CompletedTask;
        });
        return wrapper;
    }

    /// <summary>Sets additional nonsecret consumer configuration before graph start.</summary>
    /// <param name="values">Fields that may not override package identity, paths or transport policy.</param>
    /// <returns>This run for fluent configuration.</returns>
    /// <remarks>Startup rejects reserved field names before contacting Docker or reserving ownership.</remarks>
    /// <exception cref="AppSurfaceKeycloakException">The fields are invalid or registration has already closed.</exception>
    public AppSurfaceKeycloakSupervisedRun WithPublicInputs(IReadOnlyDictionary<string, string> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (_sealed || values.Count > 32)
            throw InvalidRegistration("WithPublicInputs cannot accept this declaration.",
                "Set at most 32 public fields before starting the AppHost.");
        var inputs = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in values)
        {
            if (string.IsNullOrWhiteSpace(key) || key.Length > 128 || value is null || value.Length > 4096
                || !inputs.TryAdd(key, value))
                throw InvalidRegistration("WithPublicInputs contains an invalid or duplicate field.",
                    "Use unique case-insensitive keys up to 128 characters and non-null values up to 4,096 characters.");
        }
        _publicInputs = inputs.ToImmutable();
        return this;
    }

    /// <summary>Registers one required finite container seed in the normal Aspire completion chain.</summary>
    /// <param name="workload">Copied portable payload and separate typed private-input bindings.</param>
    /// <returns>The normal Aspire resource on which subsequent local work can WaitForCompletion.</returns>
    /// <exception cref="AppSurfaceKeycloakException">The workload is invalid or its name is already in use or reserved for the package.</exception>
    public IResourceBuilder<ExecutableResource> WithSeed(AppSurfaceKeycloakSupervisedWorkload workload) => AddWorkload(workload, web: false);

    /// <summary>Registers the one web container, starting only after every required seed completed successfully.</summary>
    /// <param name="workload">Copied portable web payload. It receives no administrator or seed input mount.</param>
    /// <returns>The normal Aspire resource representing this owned web container.</returns>
    /// <exception cref="AppSurfaceKeycloakException">The workload is invalid or its name is already in use or reserved for the package.</exception>
    public IResourceBuilder<ExecutableResource> WithWeb(AppSurfaceKeycloakSupervisedWorkload workload) => AddWorkload(workload, web: true);

    private IResourceBuilder<ExecutableResource> AddWorkload(AppSurfaceKeycloakSupervisedWorkload workload, bool web)
    {
        ArgumentNullException.ThrowIfNull(workload);
        ValidateWorkloadRegistration(web);
        ValidateWorkloadDefinition(workload);
        ValidateWorkloadInputs(workload, web);
        var snapshot = workload with
        {
            PayloadDirectory = Path.GetFullPath(workload.PayloadDirectory),
            Arguments = workload.Arguments.ToImmutableArray(),
            Environment = workload.Environment.ToImmutableDictionary(),
            PrivateInputs = workload.PrivateInputs.ToImmutableDictionary()
        };
        var plan = new WorkloadPlan(snapshot, web);
        var handle = AddLifecycleHandle(plan.Declaration.Name);
        handle.WaitForCompletion(_workloads.LastOrDefault()?.Handle ?? RealmReady.Resource);
        _workloads.Add(new(plan, handle));
        return handle;
    }

    /// <summary>Registers an Aspire lifecycle handle for a workload that the supervisor launches.</summary>
    /// <remarks>Explicit start keeps Aspire from running the placeholder executable automatically.</remarks>
    private IResourceBuilder<ExecutableResource> AddLifecycleHandle(string name) =>
        _builder.AddExecutable(name, "/usr/bin/false", AppContext.BaseDirectory).WithExplicitStart();

    private void ValidateWorkloadRegistration(bool web)
    {
        if (_sealed || _workloads.Count >= 8 || _workloads.Any(w => w.Plan.IsWeb) || web && !_workloads.Any())
            throw InvalidRegistration("The supervised workload sequence is invalid or closed.",
                "Register required seeds followed by one web workload before starting the AppHost, with at most eight workloads in total.");
    }

    private void ValidateWorkloadDefinition(AppSurfaceKeycloakSupervisedWorkload workload)
    {
        if (string.IsNullOrEmpty(workload.Name) || workload.Name.Length is < 3 or > 63
            || workload.Name.Any(c => c is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '-'))
            || IsReservedWorkloadName(workload.Name) || _workloads.Any(w => w.Plan.Declaration.Name == workload.Name))
            throw InvalidRegistration("The supervised workload Name is invalid or already in use.",
                "Use a unique, nonreserved name of 3 to 63 lowercase ASCII letters, digits, or hyphens.");

        if (!Path.IsPathFullyQualified(workload.PayloadDirectory) || workload.PayloadDirectory.Any(c => char.IsControl(c) || c == ',')
            || string.IsNullOrEmpty(workload.AssemblyName) || Path.GetFileName(workload.AssemblyName) != workload.AssemblyName
            || !workload.AssemblyName.EndsWith(".dll", StringComparison.Ordinal))
            throw InvalidRegistration("The supervised workload PayloadDirectory or AssemblyName is invalid.",
                "Use an absolute payload directory without commas or control characters and a bare .dll filename.");

        if (workload.Arguments.IsDefault || workload.Arguments.Length > 32
            || workload.Arguments.Any(a => a is null || a.Length > 4096 || a.Any(char.IsControl)))
            throw InvalidRegistration("The supervised workload Arguments are invalid.",
                "Use an initialized list of at most 32 non-null arguments up to 4,096 characters each and omit control characters.");
    }

    private void ValidateWorkloadInputs(AppSurfaceKeycloakSupervisedWorkload workload, bool web)
    {
        if (workload.Environment is null || workload.Environment.Count > 32 || workload.Environment.Any(p => string.IsNullOrEmpty(p.Key) || p.Key.Length > 128
                || p.Key.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_') || SupervisedKeycloakContainerProfile.IsReservedWorkloadEnvironmentKey(p.Key)
                || p.Value is null || p.Value.Length > 4096 || p.Value.Any(char.IsControl))
            || workload.PrivateInputs is null || web && workload.PrivateInputs.Count != 0 || workload.PrivateInputs.Count > 32
            || workload.PrivateInputs.Any(p => string.IsNullOrWhiteSpace(p.Key) || p.Key.Length > 128 || p.Value is null
                || !p.Value.Resource.Secret && !(p.Key == "AdminUsername" && ReferenceEquals(p.Value.Resource, _bindings.AdminUsername.Resource))
                || !ReferenceEquals(p.Value.ApplicationBuilder, _builder)))
            throw InvalidRegistration("The supervised workload Environment or PrivateInputs are invalid.",
                "Use nonreserved environment keys and same-AppHost typed private bindings on seeds only, within the documented limits.");
    }

    /// <summary>Starts the normal Aspire app and returns only after owned shutdown has passed or failed its fixed 30-second bound.</summary>
    /// <param name="app">The app built from this registration's builder.</param>
    /// <param name="cancellationToken">Requests normal owned shutdown; required failures also latch a nonzero result.</param>
    /// <returns>A process-exit result. The AppHost entry point must return its ExitCode.</returns>
    public Task<AppSurfaceKeycloakSupervisedResult> RunAsync(DistributedApplication app, CancellationToken cancellationToken = default)
        => RunAsync(app, cancellationToken, TimeProvider.System, System.Console.Error);

    /// <summary>Runs the AppHost with a controllable shutdown clock and diagnostic writer for coordinated tests.</summary>
    /// <param name="app">The app built from this registration's builder.</param>
    /// <param name="cancellationToken">Requests normal owned shutdown.</param>
    /// <param name="stopTimeProvider">Supplies monotonic timestamps and the timer for the fixed stop bound.</param>
    /// <param name="standardError">Receives the terminal diagnostic with the first recorded failure phase.</param>
    internal async Task<AppSurfaceKeycloakSupervisedResult> RunAsync(
        DistributedApplication app, CancellationToken cancellationToken, TimeProvider stopTimeProvider, TextWriter standardError)
    {
        ArgumentNullException.ThrowIfNull(app);
        RunFailure? fallbackFailure = null;
        try
        {
            await app.StartAsync(cancellationToken);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken,
                app.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping);
            var cancelled = Task.Delay(Timeout.InfiniteTimeSpan, linked.Token);
            if (await Task.WhenAny(_failure.Task, cancelled) == cancelled && !_ready)
                fallbackFailure = new(OperationTimedOut, FailurePhase.AppHost);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { fallbackFailure = new(OperationTimedOut, FailurePhase.AppHost); }
        catch { fallbackFailure = new(UnexpectedFailure, FailurePhase.AppHost); }
        var operationalFailure = Failure ?? fallbackFailure;
        using var deadline = new SupervisedKeycloakStopDeadline(timeProvider: stopTimeProvider);
        var (stopVerified, activeRetained) = await ShutdownAsync(app, deadline);
        var failureCode = stopVerified ? operationalFailure?.Code : OwnedShutdownUnverified;
        var code = failureCode ?? "Completed";
        _terminalCode = code;
        if (failureCode is not null)
        {
            var firstFailurePhase = operationalFailure?.Phase ?? FailurePhase.Shutdown;
            standardError.WriteLine($"AppSurface Keycloak failed. Code: {code}. Owner: {OwnerId}. Active retained: {activeRetained}. First failure phase: {firstFailurePhase}. Docs: docs/supervised-keycloak-execution.md.");
        }
        return new(failureCode is null ? 0 : 1, code, OwnerId, activeRetained, deadline.Elapsed.TotalSeconds);
    }

    private sealed record RunFailure(string Code, FailurePhase Phase);

    /// <summary>Pairs the staged workload plan with its Aspire completion handle.</summary>
    private sealed record RegisteredWorkload(WorkloadPlan Plan, IResourceBuilder<ExecutableResource> Handle);

    private sealed record OwnerFenceLaunch(OwnedContainer Anchor, string AnchorId);

    private enum FailurePhase
    {
        AppHost,
        Preparation,
        OwnerFence,
        TransportReadiness,
        RealmReconciliation,
        RequiredSeed,
        WebStartup,
        Monitoring,
        Shutdown
    }

    private enum WorkloadStop
    {
        Verified,
        Unverified,
        WorkflowOwnsLease
    }

    /// <summary>Settles the workloads and host under one deadline, authorizing cleanup only after both verify.</summary>
    private async Task<(bool StopVerified, bool ActiveRetained)> ShutdownAsync(
        DistributedApplication app, SupervisedKeycloakStopDeadline deadline)
    {
        var settlement = SettleWorkflowAsync(_work.CancelAsync());
        var workloadStop = WorkloadStop.Unverified;
        var stopVerified = false;
        var activeRetained = false;
        var ownership = _ownership;
        var lease = _lease;
        try
        {
            workloadStop = await StopOwnedWorkloadsAsync(ownership, lease, settlement, deadline.Token);
            var hostStopped = await StopAspireHostAsync(app, deadline.Token);
            if (workloadStop == WorkloadStop.Verified && hostStopped)
            {
                deadline.ThrowIfExpired();
                if (ownership is null)
                    stopVerified = true;
                else if (lease is not null)
                {
                    await CleanVerifiedRunAsync(ownership, lease, deadline);
                    stopVerified = true;
                }
            }
        }
        catch
        {
            // Failure to verify or clean keeps the run out of the successful shutdown path.
        }
        finally
        {
            if (ownership is not null)
            {
                try { activeRetained = lease is null || lease.HasRetainedActiveMarker(); }
                catch { activeRetained = true; }
            }
            if (workloadStop != WorkloadStop.WorkflowOwnsLease) lease?.Dispose();
        }
        return (stopVerified, activeRetained);
    }

    /// <summary>Drains cancellation callbacks, the workflow, and its heartbeat connection.</summary>
    /// <remarks>The caller bounds this task and keeps the lease while the workflow can still update the marker.</remarks>
    private async Task SettleWorkflowAsync(Task cancellation)
    {
        try { await Task.WhenAll(cancellation, _workflow ?? Task.CompletedTask); }
        finally
        {
            // The connection's synchronous close must also run inside the caller's bounded wait.
            if (_ownerConnection is { } connection)
                await Task.Run(() => connection.ObserveStoppedAsync(CancellationToken.None));
        }
    }

    /// <summary>Fences the owner and settles the workflow before accepting stopped-state evidence.</summary>
    private async Task<WorkloadStop> StopOwnedWorkloadsAsync(
        SupervisedKeycloakOwnership? ownership, SupervisedVolumeLease? lease, Task settlement, CancellationToken stop)
    {
        var fenced = true;
        try
        {
            if (ownership is not null) await ownership.FenceAsync(stop);
        }
        catch
        {
            // A lost stop acknowledgement bars cleanup even if the workflow and host settle.
            fenced = false;
        }

        try { await settlement.WaitAsync(stop); }
        catch
        {
            if (settlement.IsCompleted)
            {
                _ = settlement.Exception;
                return WorkloadStop.Unverified;
            }
            // Late workflow work can still write the marker. Keep the lock until it settles.
            _ = settlement.ContinueWith(task =>
            {
                _ = task.Exception;
                lease?.Dispose();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return lease is null ? WorkloadStop.Unverified : WorkloadStop.WorkflowOwnsLease;
        }

        if (!fenced || ownership?.Active.LaunchUncertain == true) return WorkloadStop.Unverified;
        try
        {
            if (ownership is not null) await ownership.VerifyStoppedAsync(stop);
            return WorkloadStop.Verified;
        }
        catch { return WorkloadStop.Unverified; }
    }

    /// <summary>Waits for Aspire stop and disposal, in that order, under the shared deadline.</summary>
    private static async Task<bool> StopAspireHostAsync(DistributedApplication app, CancellationToken stop)
    {
        // Both calls can execute host callbacks synchronously before returning an awaitable.
        var shutdown = Task.Run(async () =>
        {
            var stopped = true;
            try { await app.StopAsync(stop); }
            catch { stopped = false; }
            try { await app.DisposeAsync(); }
            catch { return false; }
            return stopped;
        });
        try { return await shutdown.WaitAsync(stop); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return false; }
    }

    /// <summary>Rechecks stopped ownership around the observation barrier and clears the marker last.</summary>
    private async Task CleanVerifiedRunAsync(
        SupervisedKeycloakOwnership ownership, SupervisedVolumeLease lease, SupervisedKeycloakStopDeadline deadline)
    {
        var stop = deadline.Token;
        await ownership.VerifyStoppedAsync(stop);
        if (InjectUnverifiedStop) throw new IOException();
        if (BeforeCleanObservation is not null) await BeforeCleanObservation(stop);
        await ownership.VerifyStoppedAsync(stop);
        await ownership.RemoveStoppedAsync(stop);
        deadline.ThrowIfExpired();
        if (_stager.HasVerifiedRunDirectoryForCleanup())
        {
            foreach (var directory in GetPrivateCleanupDirectories(RunDirectory))
            {
                deadline.ThrowIfExpired();
                Directory.Delete(directory, recursive: true);
            }
        }
        lease.ClearActive(deadline);
    }

    private async Task PrepareAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
        ValidatePublicWebOrigin(_options, _publicInputs);
        var allowed = new HashSet<IResource>(ReferenceEqualityComparer.Instance) { _keycloak.Resource, RealmReady.Resource.Resource };
        foreach (var item in _workloads) allowed.Add(item.Handle.Resource);
        if (_builder.Resources.Any(r => (r is ContainerResource or ExecutableResource or ProjectResource) && !allowed.Contains(r)))
            throw ForSupervisedExecution(OwnershipUnavailable);
        if (_workloads.Count == 0 || _workloads.All(w => w.Plan.IsWeb) || _workloads.Count(w => w.Plan.IsWeb) != 1)
            throw ForSupervisedExecution(OwnershipUnavailable);
        var publicConfiguration = _stager.PreflightPublicConfiguration(_publicInputs);
        var daemon = await _docker.DaemonAsync(ct);
        // Validate both exact image references before creating a durable owner reservation. Keep
        // LaunchAsync's per-container image identity observation to detect changes after preflight.
        _ = await _docker.ImageIdAsync(_execution.RuntimeImage, ct);
        _ = await _docker.ImageIdAsync(_keycloakImage, ct);
        var mounts = _keycloak.Resource.Annotations.OfType<ContainerMountAnnotation>()
            .Where(m => m.Target == ServerDataDirectory).ToArray();
        if (mounts.Length > 1) throw ForSupervisedExecution(OwnershipUnavailable);
        var volume = mounts.SingleOrDefault()?.Source;
        var persistent = volume is not null;
        // The legacy boolean can only reuse the exact volume resolved by Aspire. Reject a missing name
        // before writing an owner record, staging a run, or resolving a typed parameter.
        var legacyNamedVolume = _options.UsePersistentDataVolume && _options.PersistentVolumeName is null;
        if (legacyNamedVolume && (volume is null || await _docker.VolumeAsync(volume, ct) is null))
            throw LegacyVolumeUnavailable();
        _lease = SupervisedVolumeLease.Acquire(_execution.LeaseRoot, daemon, volume ?? "disposable-" + OwnerId);
        if (_lease.HasActive) throw ForSupervisedExecution(OwnershipConflict);
        var existing = persistent ? await _docker.VolumeAsync(volume!, ct) : null;
        if (legacyNamedVolume && existing is null) throw LegacyVolumeUnavailable();
        using var self = Process.GetCurrentProcess();
        var active = ActiveRecord.CreateReservation(
            OwnerId, daemon, volume, RunDirectory, self.Id, self.StartTime.ToUniversalTime().Ticks);
        var ownership = new SupervisedKeycloakOwnership(_docker, _execution.RuntimeImage, _lease, active, ObserveLifecycleAsync);
        _ownership = ownership;
        ownership.Reserve(); // durable reservation precedes directory staging, volume creation and value resolution
        await ObserveLifecycleAsync("reserved", ct);
        _stager.StageWorker(_workerSource);
        if (persistent)
        {
            var created = false;
            if (existing is null)
            {
                await _docker.RunAsync(ct, "volume", "create", volume!);
                existing = await _docker.VolumeAsync(volume!, ct) ?? throw ForSupervisedExecution(OwnershipUnavailable);
                created = true;
            }
            if ((await _docker.AttachmentsAsync(volume!, ct)).Length != 0) throw ForSupervisedExecution(OwnershipUnavailable);
            VolumeIdentity identity;
            KeycloakWorkerVolumeOwnership? volumeOwnership = null;
            if (!created && HasQualifiedKeycloakImageIdentity(_keycloakImage))
                (identity, volumeOwnership) = await ownership.ObserveVolumeOwnershipAsync(existing, ct);
            else
                identity = await ownership.ObserveVolumeIdentityAsync(existing, ct);
            ownership.RecordVolumeIdentity(identity);
            _useHistoricalServerUser = SupervisedKeycloakContainerProfile.CanUseHistoricalServerUser(volumeOwnership);
            if (created) await ownership.InitializeNewVolumeAsync(volume!, ct);
        }
        _privateValues = await _stager.StageInputsAsync(
            _bindings, _workloads.Select(item => item.Plan), publicConfiguration, _useHistoricalServerUser,
            LifecycleObservation is { } observe ? token => observe("public-input-rejected", token) : null, ct);
        ownership.MarkStagingComplete();
        await ObserveLifecycleAsync("staged", ct);
    }

    private async Task WorkflowAsync()
    {
        var ct = _work.Token;
        if (_ownership is not { } ownership)
        {
            _failure.TrySetResult(new(ReconciliationFailed, FailurePhase.OwnerFence));
            return;
        }

        var fence = await RunPhaseAsync(FailurePhase.OwnerFence,
            () => StartOwnerFenceAsync(ownership, ct));
        if (fence is null) return;

        var server = await RunPhaseAsync(FailurePhase.TransportReadiness,
            () => StartServerAndWaitForTransportAsync(ownership, fence.AnchorId, ct));
        if (server is null) return;

        if (!await RunPhaseAsync(FailurePhase.RealmReconciliation,
            () => CompleteRealmWorkerAsync(ownership, fence.AnchorId, ct))) return;

        var runningContainers = new List<OwnedContainer> { fence.Anchor, server };
        foreach (var workload in _workloads)
        {
            var phase = workload.Plan.IsWeb ? FailurePhase.WebStartup : FailurePhase.RequiredSeed;
            if (!await RunPhaseAsync(phase, () => StartWorkloadAsync(ownership, fence.AnchorId, workload, runningContainers, ct)))
                return;
        }

        await RunPhaseAsync(FailurePhase.Monitoring, () => MonitorWorkloadsAsync(runningContainers, ct));
    }

    /// <summary>Runs one lifecycle phase and records failures against its fixed phase identity.</summary>
    /// <remarks>Caller cancellation remains a normal workflow stop; the failure source preserves the first latched failure.</remarks>
    private async Task<T?> RunPhaseAsync<T>(FailurePhase phase, Func<Task<T>> operation)
    {
        try
        {
            return await operation();
        }
        catch (OperationCanceledException) when (_work.IsCancellationRequested)
        {
            return default;
        }
        catch
        {
            _failure.TrySetResult(new(ReconciliationFailed, phase));
            return default;
        }
    }

    private Task<bool> RunPhaseAsync(FailurePhase phase, Func<Task> operation) =>
        RunPhaseAsync<bool>(phase, async () =>
        {
            await operation();
            return true;
        });

    private async Task<OwnerFenceLaunch> StartOwnerFenceAsync(
        SupervisedKeycloakOwnership ownership, CancellationToken ct)
    {
        int ownerPort;
        using (var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0))
        {
            do
            {
                listener.Start();
                ownerPort = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
                listener.Stop();
            }
            while (ownerPort == _options.KeycloakPort || ownerPort == _options.WebProofPort);
        }

        var confidential = _options.ClientMode == KeycloakClientMode.Confidential;
        var fence = confidential ? ClientReference : OwnerFence;
        var anchorCommand = new KeycloakOwnerFenceCommand(fence.ContainerPath, ownerPort, OwnerId,
            confidential ? AnchorInput.ContainerPath : null);
        var anchorMounts = new List<OwnedMount>
            { Mount(Worker), Mount(State, writable: true), Mount(EmptyNuGet) };
        if (confidential) anchorMounts.Add(Mount(AnchorPrivate));
        var anchor = await ownership.StartAnchorAsync(anchorMounts,
            [_options.KeycloakPort, _options.WebProofPort, ownerPort],
            [WorkerAssembly.ContainerPath, .. anchorCommand.ToArguments()], _privateValues, ct);
        var anchorId = anchor.Id ?? throw ForSupervisedExecution(ReconciliationFailed);
        var listeningFile = PathUtils.PathUnder(RunDirectory, fence.Mount.HostDirectory, KeycloakWorkerProtocol.ListeningMarkerPath(fence.Name));
        using (var listening = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            listening.CancelAfter(TimeSpan.FromSeconds(8));
            while (!File.Exists(listeningFile)) await Task.Delay(20, listening.Token);
        }
        _ownerConnection = await AppSurfaceKeycloakOwnerConnection.ConnectAsync(ownerPort, OwnerId,
            () => _failure.TrySetResult(new(OwnedShutdownUnverified, FailurePhase.OwnerFence)), ct);
        ownership.MarkOwnerFenceEstablished();
        await ObserveLifecycleAsync("fence-ready", ct);
        if (confidential && !File.Exists(ClientReference.HostPath(RunDirectory)))
            throw ForSupervisedExecution(ReconciliationFailed);

        return new(anchor, anchorId);
    }

    private async Task<OwnedContainer> StartServerAndWaitForTransportAsync(
        SupervisedKeycloakOwnership ownership, string anchorId, CancellationToken ct)
    {
        var serverMounts = new List<OwnedMount> { Mount(ServerPrivate), Mount(Public) };
        if (ownership.Active.VolumeName is { } volume)
            serverMounts.Add(new(volume, ServerDataDirectory, Writable: true, Volume: true));
        var transport = _transportOrigin;
        var frontend = _options.Authority?.GetLeftPart(UriPartial.Authority) ?? transport;
        var serverCertificate = _useHistoricalServerUser ? HistoricalCertificate : PublicCertificate;
        var serverArgs = new List<string>
        {
            "--config-file=" + Bootstrap.ContainerPath, "start-dev", "--http-enabled=false",
            "--https-port="+_options.KeycloakPort, "--hostname="+frontend, "--hostname-strict=true",
            "--https-certificate-file=" + serverCertificate.ContainerPath,
            "--https-certificate-key-file=" + ServerKey.ContainerPath
        };
        if (frontend != transport) serverArgs.Add("--hostname-admin=" + transport);
        if (_theme is not null)
        {
            serverMounts.Add(new(_theme.SourceDirectory, _theme.ContainerDirectory, Writable: false, Volume: false));
            serverArgs.AddRange(["--spi-theme--static-max-age=-1", "--spi-theme--cache-themes=false", "--spi-theme--cache-templates=false"]);
        }
        var server = await ownership.StartServerAsync(anchorId, _keycloakImage, serverMounts, serverArgs,
            _useHistoricalServerUser, _privateValues, ct);
        using (var ready = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            ready.CancelAfter(_execution.TransportReadyTimeout);
            using var http = Http();
            while (true)
            {
                try
                {
                    using var reply = await http.GetAsync(
                        transport + "/realms/master/.well-known/openid-configuration", ready.Token);
                    if (reply.IsSuccessStatusCode) break;
                }
                catch (HttpRequestException) { }
                catch (OperationCanceledException) when (!ready.IsCancellationRequested && !ct.IsCancellationRequested) { }
                await Task.Delay(200, ready.Token);
            }
        }
        await Publish(_keycloak.Resource, true, null);
        return server;
    }

    private async Task CompleteRealmWorkerAsync(
        SupervisedKeycloakOwnership ownership, string anchorId, CancellationToken ct)
    {
        var reconcileCommand = new KeycloakReconcileCommand(
            DesiredPath: Desired.ContainerPath,
            BindingsPath: WorkerBindings.ContainerPath,
            ResultPath: WorkerReceipt.ContainerPath);
        var worker = await ownership.StartMemberAsync(anchorId, WorkerRole,
            [Mount(Worker), Mount(Public), Mount(WorkerPrivate), Mount(State, writable: true), Mount(EmptyNuGet)],
            [WorkerAssembly.ContainerPath, .. reconcileCommand.ToArguments()], _privateValues, ct);
        await CompleteAsync(worker, RealmReady.Resource.Resource,
            KeycloakWorkerProtocol.ReconciliationTimeout + KeycloakWorkerProtocol.ReconciliationReceiptAllowance, ct);
        await ObserveLifecycleAsync("worker-completed", ct);
    }

    private async Task StartWorkloadAsync(
        SupervisedKeycloakOwnership ownership,
        string anchorId,
        RegisteredWorkload item,
        List<OwnedContainer> runningContainers,
        CancellationToken ct)
    {
        var plan = item.Plan;
        var workload = plan.Declaration;
        if (plan.IsWeb) await ObserveLifecycleAsync("seeds-completed", ct);
        var mounts = new List<OwnedMount>
            { Mount(plan.Payload), Mount(Public), Mount(State, writable: plan.StateWritable), Mount(EmptyNuGet) };
        if (plan.PrivateInput is { } privateInput) mounts.Add(Mount(privateInput.Mount));
        var container = await ownership.StartMemberAsync(anchorId, workload.Name, mounts,
            [plan.Payload.ContainerFile(workload.AssemblyName), .. workload.Arguments],
            _privateValues, ct, workload.Environment);
        if (plan.IsWeb)
        {
            runningContainers.Add(container);
            await Publish(item.Handle.Resource, true, null);
        }
        else await CompleteAsync(container, item.Handle.Resource, _execution.LocalSeedTimeout, ct);
    }

    private async Task MonitorWorkloadsAsync(IReadOnlyList<OwnedContainer> runningContainers, CancellationToken ct)
    {
        _ready = true;
        await ObserveLifecycleAsync("ready", ct);
        // Unexpected exit of any long-lived container latches a host failure.
        while (!ct.IsCancellationRequested)
        {
            foreach (var container in runningContainers)
            {
                var observed = await _docker.ContainerStateAsync(container.Name, container.Id, OwnerId, ct);
                if (observed is null || !observed.Running) throw new IOException();
            }
            await Task.Delay(200, ct);
        }
    }

    private async Task CompleteAsync(OwnedContainer container, IResource handle, TimeSpan timeout, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(timeout);
        while (true)
        {
            var observed = await _docker.ContainerStateAsync(container.Name, container.Id, OwnerId, deadline.Token)
                ?? throw ForSupervisedExecution(ReconciliationFailed);
            if (!observed.Running)
            {
                var exit = observed.GetStoppedExitCode() ?? throw ForSupervisedExecution(ReconciliationFailed);
                await Publish(handle, false, exit);
                if (exit != 0) throw ForSupervisedExecution(ReconciliationFailed);
                return;
            }
            await Task.Delay(80, deadline.Token);
        }
    }

    private Task Publish(IResource resource, bool running, int? exit) => _notifications!.PublishUpdateAsync(resource, s => s with
    { State = new ResourceStateSnapshot(running ? KnownResourceStates.Running : KnownResourceStates.Exited, null), ExitCode = exit });

    private OwnedMount Mount(MountDirectory directory, bool writable = false) =>
        new(directory.HostPath(RunDirectory), directory.ContainerDirectory, Writable: writable, Volume: false);
    private Task ObserveLifecycleAsync(string phase, CancellationToken ct) => LifecycleObservation?.Invoke(phase, ct) ?? Task.CompletedTask;

    private HttpClient Http() => _httpClient is not null
        ? _httpClient()
        : KeycloakPinnedCertificate.CreateHttpClient(PublicCertificate.HostPath(RunDirectory), TimeSpan.FromSeconds(3), useCookies: true);

    private static bool IsSupportedIssuer(AppSurfaceKeycloakOptions options) =>
        options.Authority is null || IsLocalIssuer(options, options.Authority) || IsSupportedPublicIssuer(options);

    private static bool IsLocalIssuer(AppSurfaceKeycloakOptions options, Uri issuer) =>
        RealmReconciler.HasHttpsRealmIssuerShape(issuer, options.Realm)
        && KeycloakWorkerProtocol.IsSupportedLoopbackHost(issuer.Host)
        && issuer.Port == options.KeycloakPort;

    private static bool IsSupportedPublicIssuer(AppSurfaceKeycloakOptions options) =>
        options.Authority is { } issuer && RealmReconciler.HasHttpsRealmIssuerShape(issuer, options.Realm)
        && !issuer.IsLoopback && options.IsApprovedHttpsAuthority(issuer.GetLeftPart(UriPartial.Authority));

    /// <summary>Validates the optional web origin against both callback declarations before ownership acquisition.</summary>
    internal static void ValidatePublicWebOrigin(AppSurfaceKeycloakOptions options, IReadOnlyDictionary<string, string> inputs)
    {
        var hasPublicIssuer = IsSupportedPublicIssuer(options);
        if (!inputs.TryGetValue("PublicWebOrigin", out var webOrigin))
        {
            if (hasPublicIssuer) throw AppSurfaceKeycloakCredentialBindings.Invalid();
            return;
        }

        if (!hasPublicIssuer || !options.IsApprovedHttpsAuthority(webOrigin)
            || !options.RedirectUris.Any(uri => uri.AbsoluteUri == webOrigin + options.CallbackPath)
            || !options.PostLogoutRedirectUris.Any(uri => uri.AbsoluteUri == webOrigin + options.SignedOutCallbackPath))
            throw AppSurfaceKeycloakCredentialBindings.Invalid();
    }

    private static AppSurfaceKeycloakException LegacyVolumeUnavailable() => new(OwnershipUnavailable,
        "The exact Aspire-generated Keycloak volume is unavailable. Set PersistentVolumeName to the existing volume, or explicitly name a new volume when creation is intended. Docs: docs/supervised-keycloak-execution.md#legacy-volume-migration.");
}
