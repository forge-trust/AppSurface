using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using ForgeTrust.AppSurface.Auth.Keycloak;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace ForgeTrust.AppSurface.Auth.Aspire.Keycloak.Tests;

/// <summary>Runs the supervised graph through Aspire startup and shutdown using a loopback owner fixture and synthetic Docker.</summary>
public sealed partial class AppSurfaceKeycloakSupervisedWorkflowTests
{
    private const string DaemonId = "synthetic-workflow-daemon";
    private const string ImageId = "sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string VolumeName = "simulated-keycloak-data";
    private const string SyntheticAdminPassword = "SyntheticAdminSecret888";

    // testcard protects: branded launch and the existing ownership decision through verified teardown.
    // fails_when: the wrapper is bypassed, public links escape to other roles or fresh data selects historical UID.
    // no_claim: synthetic Docker does not establish H2 permissions, real OIDC tokens or native image qualification.
    [MacOSArm64Theory]
    [InlineData("new", false)]
    [InlineData("uid1000", false)]
    [InlineData("mixed", false)]
    [InlineData(null, false)]
    [InlineData("new", true)]
    [InlineData("uid1000", true)]
    [InlineData("mixed", true)]
    [InlineData(null, true)]
    public Task BrandedServerUsesInspectedManifestAndObservedOwnership(string? storage, bool harbor) =>
        RunScenarioAsync(new WorkflowScenario(WorkloadFailure.None, Confidential: true, UnverifiedStop: false,
            Storage: storage, PublicThemeAndSeeds: storage is null, Brand: harbor ? BrandedFixture.Harbor : BrandedFixture.Orchard));

    [MacOSArm64Theory]
    [InlineData(false, false, false, null)]
    [InlineData(true, false, false, null)]
    [InlineData(true, false, true, null)]
    [InlineData(false, true, false, null)]
    [InlineData(false, false, true, null)]
    [InlineData(false, false, false, "new")]
    [InlineData(false, false, false, "uid1000")]
    [InlineData(false, false, false, "uid1000-empty")]
    [InlineData(false, false, false, "mixed")]
    public Task RunAsyncRequiresConfirmedStopBeforeCleanup(bool failSeed, bool confidential, bool unverifiedStop, string? storage)
        => RunScenarioAsync(new WorkflowScenario(
            Failure: failSeed ? WorkloadFailure.SeedNonzero : WorkloadFailure.None,
            Confidential: confidential,
            UnverifiedStop: unverifiedStop,
            Storage: storage));

    [MacOSArm64Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LostCreationReceiptAfterObservationPreventsWritableInitialization(bool replaced)
    {
        using var directory = new TempDirectory();
        var root = PhysicalTempRoot(directory.Path);
        using var lifetime = new CancellationTokenSource();
        var fixture = new SyntheticDockerFixture(new(WorkloadFailure.None, true, false, "new"), lifetime, 0, null);
        var docker = new SupervisedDocker(DockerEndpoint(), async (ct, args) =>
        {
            var output = await fixture.Docker.RunAsync(ct, args);
            if (!fixture.Containers.Values.Any(container => container.Removed)) return output;
            if (!replaced && args is ["volume", "ls", ..]) return "";
            return args is ["volume", "inspect", VolumeName]
                ? SyntheticDockerVolumeInspection.Serialize(VolumeName, SyntheticDockerFixture.VolumeRoot)
                : output;
        });
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        using var lease = SupervisedVolumeLease.Acquire(TestPathUtils.PathUnder(root, "leases"), DaemonId, VolumeName);
        var active = SupervisedKeycloakOwnership.ActiveRecord.CreateReservation(
            Guid.NewGuid().ToString("N"), DaemonId, VolumeName, root, process.Id, process.StartTime.ToUniversalTime().Ticks);
        var ownership = new SupervisedKeycloakOwnership(docker, new AppSurfaceKeycloakSupervisedOptions().RuntimeImage, lease, active);
        ownership.Reserve();

        Task Prepare() => ownership.PreparePersistentVolumeAsync(null, inspectHistoricalOwnership: false, lifetime.Token);
        if (replaced) await Assert.ThrowsAsync<IOException>(Prepare);
        else await Assert.ThrowsAsync<QualifiedOwnershipFailure>(Prepare);
        var observer = Assert.Single(fixture.Containers.Values);
        Assert.True(observer.Removed);
        Assert.Equal(KeycloakWorkerProtocol.VolumeIncarnation, observer.CreateArguments[^1]);
        Assert.Null(ownership.Active.Volume);
    }

    [MacOSArm64Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PersistentVolumeRejectsIncompleteRootOwnershipBeforeSelectingHistoricalOwnership(bool nullIncarnation)
    {
        using var directory = new TempDirectory();
        var physicalRoot = PhysicalTempRoot(directory.Path);
        using var lifetime = new CancellationTokenSource();
        var scenario = new WorkflowScenario(WorkloadFailure.None, Confidential: false, UnverifiedStop: false, Storage: "uid1000");
        var fixture = new SyntheticDockerFixture(scenario, lifetime, keycloakPort: 0, tlsListener: null);
        var docker = new SupervisedDocker(DockerEndpoint(), async (ct, args) =>
        {
            var output = await fixture.Docker.RunAsync(ct, args);
            if (args[0] != "logs") return output;

            var metadata = JsonNode.Parse(output)!.AsObject();
            if (nullIncarnation)
                metadata[nameof(KeycloakWorkerVolumeOwnership.Incarnation)] = null;
            else
                Assert.True(metadata.Remove(nameof(KeycloakWorkerVolumeOwnership.Gid)));
            return metadata.ToJsonString();
        });
        var volume = Assert.IsType<SupervisedVolume>(await docker.VolumeAsync(VolumeName, lifetime.Token));
        var owner = Guid.NewGuid().ToString("N");
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        using var lease = SupervisedVolumeLease.Acquire(TestPathUtils.PathUnder(physicalRoot, "leases"), DaemonId, VolumeName);
        var active = SupervisedKeycloakOwnership.ActiveRecord.CreateReservation(
            owner, DaemonId, VolumeName, physicalRoot, process.Id, process.StartTime.ToUniversalTime().Ticks);
        var ownership = new SupervisedKeycloakOwnership(docker, new AppSurfaceKeycloakSupervisedOptions().RuntimeImage, lease, active);
        ownership.Reserve();

        if (nullIncarnation)
        {
            var failure = await Assert.ThrowsAsync<QualifiedOwnershipFailure>(() =>
                ownership.PreparePersistentVolumeAsync(volume, inspectHistoricalOwnership: true, lifetime.Token));
            Assert.Equal("StoppedInventoryUnverified", failure.Kind);
        }
        else
        {
            await Assert.ThrowsAsync<JsonException>(() =>
                ownership.PreparePersistentVolumeAsync(volume, inspectHistoricalOwnership: true, lifetime.Token));
        }

        var observer = Assert.Single(fixture.Containers.Values);
        Assert.Equal(KeycloakWorkerProtocol.VolumeOwnership, observer.CreateArguments[^1]);
        Assert.DoesNotContain(fixture.Commands, command => command[0] == "rm");
        using var marker = JsonDocument.Parse(lease.ReadActive());
        Assert.Equal(JsonValueKind.Null, marker.RootElement.GetProperty("Volume").ValueKind);
        var recordedObserver = Assert.Single(marker.RootElement.GetProperty("Containers").EnumerateArray());
        Assert.Equal(observer.Id, recordedObserver.GetProperty("Id").GetString());
    }

    [MacOSArm64Theory]
    [InlineData("image")]
    [InlineData("image-id")]
    [InlineData("user")]
    [InlineData("privileged")]
    [InlineData("restart")]
    [InlineData("init")]
    [InlineData("writable-root")]
    [InlineData("pid-namespace")]
    [InlineData("network-namespace")]
    [InlineData("capabilities")]
    [InlineData("retained-capabilities")]
    [InlineData("security-options")]
    [InlineData("process-limit")]
    [InlineData("memory-limit")]
    [InlineData("devices")]
    [InlineData("undeclared-mount")]
    [InlineData("missing-mount")]
    [InlineData("mount-type")]
    [InlineData("writable-mount")]
    [InlineData("changed-mount-source")]
    [InlineData("unexpected-port")]
    [InlineData("nonloopback-port")]
    [InlineData("missing-anchor-port")]
    [InlineData("extra-anchor-port")]
    [InlineData("multiple-anchor-bindings")]
    [InlineData("invalid-anchor-port-mapping")]
    [InlineData("alternate-host-port")]
    [InlineData("anchor-network")]
    [InlineData("anchor-pid-namespace")]
    [InlineData("changed-daemon")]
    public Task RunAsyncRetainsOwnershipWhenStoppedInventoryChanges(string inventoryDrift)
        => RunScenarioAsync(new WorkflowScenario(
            Failure: WorkloadFailure.None,
            Confidential: false,
            UnverifiedStop: false,
            Storage: null,
            InventoryDrift: inventoryDrift));

    [MacOSArm64Fact]
    public Task RequiredSeedTimeoutStopsTheStillRunningSeedBeforeCleanup()
        => RunScenarioAsync(new WorkflowScenario(
            Failure: WorkloadFailure.SeedTimeout, Confidential: false, UnverifiedStop: false, Storage: null));

    [MacOSArm64Fact]
    public Task RejectsOversizedRequiredSeedArgumentsBeforeCreatingTheSeed()
        => RunScenarioAsync(new WorkflowScenario(
            Failure: WorkloadFailure.SeedArgumentsOverCommandBudget, Confidential: false, UnverifiedStop: false, Storage: null));

    [MacOSArm64Fact]
    public Task CallerCancellationDuringRequiredSeedStopsItBeforeCleanupAndWithholdsWeb()
        => RunScenarioAsync(new WorkflowScenario(
            Failure: WorkloadFailure.SeedCancelled, Confidential: false, UnverifiedStop: false, Storage: null));

    [MacOSArm64Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task CreatedWorkerOrSeedWithZeroExitCodeWithholdsTheNextWorkload(bool worker)
        => RunScenarioAsync(new WorkflowScenario(
            Failure: worker ? WorkloadFailure.WorkerStillCreated : WorkloadFailure.SeedStillCreated,
            Confidential: false, UnverifiedStop: false, Storage: null));

    [MacOSArm64Fact]
    public Task RunPublishesReadinessAndShutsDownWithoutLifecycleObservationHooks()
        => RunScenarioAsync(new WorkflowScenario(
            Failure: WorkloadFailure.None, Confidential: false, UnverifiedStop: false, Storage: null, AttachLifecycleObservation: false));

    [MacOSArm64Fact]
    public Task WaitsForAnOwnedWebContainerThatIsStillStoppingBeforeCleanup()
        => RunScenarioAsync(new WorkflowScenario(
            Failure: WorkloadFailure.None, Confidential: false, UnverifiedStop: false, Storage: null, DelayedWebStop: true));

    [MacOSArm64Theory]
    [InlineData("argument")]
    [InlineData("environment name")]
    [InlineData("environment value")]
    public Task RefusesToPassAResolvedSecretToDockerBeforeCreatingTheSeed(string field)
        => RunScenarioAsync(new WorkflowScenario(
            Failure: field switch
            {
                "argument" => WorkloadFailure.SeedSecretInArguments,
                "environment name" => WorkloadFailure.SeedSecretInEnvironmentName,
                "environment value" => WorkloadFailure.SeedSecretInEnvironmentValue,
                _ => throw new ArgumentOutOfRangeException(nameof(field))
            },
            Confidential: false, UnverifiedStop: false, Storage: null));

    [MacOSArm64Fact]
    public Task RunsTheWorkerAfterKeycloakRespondsWithTheStagedCertificate()
        => RunScenarioAsync(new WorkflowScenario(
            Failure: WorkloadFailure.None, Confidential: false, UnverifiedStop: false, Storage: null,
            UsePinnedTransport: true));

    [MacOSArm64Fact]
    public Task UnexpectedWebExitFencesTheOwnedGraphBeforeCleanup()
        => RunScenarioAsync(new WorkflowScenario(
            Failure: WorkloadFailure.WebExit, Confidential: false, UnverifiedStop: false, Storage: null));

    [MacOSArm64Fact]
    public Task UnexpectedKeycloakExitAfterReadinessFencesTheOwnedGraphBeforeCleanup()
        => RunScenarioAsync(new WorkflowScenario(
            Failure: WorkloadFailure.ServerExit, Confidential: false, UnverifiedStop: false, Storage: null));

    [MacOSArm64Fact]
    public Task OwnerConnectionFailureRemainsLatchedWhenWorkflowFailsDuringShutdown()
        => RunScenarioAsync(new WorkflowScenario(
            Failure: WorkloadFailure.OwnerLossDuringWorkflow, Confidential: false, UnverifiedStop: false, Storage: null));

    [MacOSArm64Fact]
    public Task FenceFailureRetainsMarkerAndSkipsCleanupAfterDockerAppliesStop()
        => RunScenarioAsync(new WorkflowScenario(
            Failure: WorkloadFailure.FenceFailureAfterStop, Confidential: false, UnverifiedStop: false, Storage: null));

    [MacOSArm64Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public Task WorkerReadinessFailureWithholdsRequiredSeedsAndWeb(bool confidential, bool referenceMissing)
        => RunScenarioAsync(new WorkflowScenario(
            Failure: referenceMissing ? WorkloadFailure.MissingReference : WorkloadFailure.WorkerNonzero,
            Confidential: confidential, UnverifiedStop: false, Storage: null));

    [MacOSArm64Fact]
    public Task PublicThemeAndOrderedSeedsKeepResolvedCredentialsInPrivateMounts()
        => RunScenarioAsync(new WorkflowScenario(
            Failure: WorkloadFailure.None, Confidential: false, UnverifiedStop: false, Storage: null,
            PublicThemeAndSeeds: true));

    [MacOSArm64Fact]
    public Task UnacknowledgedAnchorStartFencesButRetainsTheOwnerMarker()
        => RunScenarioAsync(new WorkflowScenario(
            Failure: WorkloadFailure.AnchorStartAcknowledgement, Confidential: false, UnverifiedStop: false, Storage: null));

    [MacOSArm64Fact]
    public Task RejectsAnUnownedHostProjectBeforeQueryingDockerOrStaging()
        => RunScenarioAsync(new WorkflowScenario(
            Failure: WorkloadFailure.UnownedProject, Confidential: false, UnverifiedStop: false, Storage: null));

    [MacOSArm64Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ReportsAnActiveMarkerOnHostStopFailureOnlyAfterReservation(bool reservesOwnership)
        => RunScenarioAsync(new WorkflowScenario(
            Failure: reservesOwnership ? WorkloadFailure.None : WorkloadFailure.UnownedProject,
            Confidential: false, UnverifiedStop: false, Storage: null, HostStopFailure: true));

    [MacOSArm64Fact]
    public Task AspireDisposeFailureRetainsMarkerAndSkipsCleanupAfterDockerStops()
        => RunScenarioAsync(new WorkflowScenario(
            Failure: WorkloadFailure.None, Confidential: false, UnverifiedStop: false, Storage: null,
            HostDisposeFailure: true));

    [MacOSArm64Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task HostStopPastDeadlineRetainsTheMarkerAndDefersDisposal(bool synchronous)
        => RunScenarioAsync(new WorkflowScenario(
            Failure: WorkloadFailure.None, Confidential: false, UnverifiedStop: false, Storage: null,
            HoldHostStopSynchronously: synchronous));

    [MacOSArm64Theory]
    [InlineData("--pids-limit")]
    [InlineData("--cap-drop")]
    public Task MissingCreateFlagRejectsServerBeforeStart(string flag)
        => RunScenarioAsync(new WorkflowScenario(
            Failure: WorkloadFailure.ServerProfileMismatch, Confidential: false, UnverifiedStop: false, Storage: null,
            OmittedServerCreateFlag: flag));

    [MacOSArm64Fact]
    public Task CancellationBeforeDockerCreateAllowsVerifiedCleanup()
        => RunScenarioAsync(new WorkflowScenario(
            Failure: WorkloadFailure.CancelBeforeCreate, Confidential: false, UnverifiedStop: false, Storage: null));

    [MacOSArm64Fact]
    public Task TransportDeadlineWithholdsWorkerSeedsAndWebAndStopsTheServer()
        => RunScenarioAsync(new WorkflowScenario(
            Failure: WorkloadFailure.TransportUnavailable, Confidential: false, UnverifiedStop: false, Storage: null));

    [MacOSArm64Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task WorkflowPastStopDeadlineRetainsTheLeaseUntilTheLateWorkflowSettles(bool holdCancellationCallback)
        => RunScenarioAsync(new WorkflowScenario(
            Failure: WorkloadFailure.WorkflowPastStopDeadline, Confidential: false, UnverifiedStop: false, Storage: null,
            HoldCancellationCallback: holdCancellationCallback));

    private enum WorkloadFailure
    {
        None, SeedNonzero, SeedTimeout, SeedCancelled, SeedSecretInArguments, SeedSecretInEnvironmentName, SeedSecretInEnvironmentValue,
        SeedArgumentsOverCommandBudget,
        WebExit, ServerExit, WorkerNonzero, MissingReference, AnchorStartAcknowledgement, TransportUnavailable, OwnerLossDuringWorkflow,
        FenceFailureAfterStop, ServerProfileMismatch,
        UnownedProject, CancelBeforeCreate, WorkerStillCreated, SeedStillCreated, WorkflowPastStopDeadline
    }

    private enum LastCreatedWorkload { None, Anchor, Server, Worker, Seed, Web }

    private enum ShutdownTrigger { WorkflowExit, CancelAfterReady, FailAfterReady, CancelDuringSeed, HoldWorkflowAtReady }

    private readonly record struct WorkflowOutcome(
        string Code, string? FailurePhase, LastCreatedWorkload LastCreated,
        ShutdownTrigger Shutdown = ShutdownTrigger.WorkflowExit, bool RetainMarker = false);

    private sealed record WorkflowScenario(
        WorkloadFailure Failure,
        bool Confidential,
        bool UnverifiedStop,
        string? Storage,
        string? InventoryDrift = null,
        bool UsePinnedTransport = false,
        bool PublicThemeAndSeeds = false,
        bool DelayedWebStop = false,
        bool AttachLifecycleObservation = true,
        bool HostStopFailure = false,
        bool HostDisposeFailure = false,
        bool HoldCancellationCallback = false,
        bool? HoldHostStopSynchronously = null,
        string? OmittedServerCreateFlag = null,
        BrandedFixture? Brand = null)
    {
        // Declare each fault's outcome and shutdown trigger independently of the fixture code that injects it.
        private WorkflowOutcome FaultOutcome => Failure switch
        {
            WorkloadFailure.None => new("Completed", null, LastCreatedWorkload.Web, ShutdownTrigger.CancelAfterReady),
            WorkloadFailure.SeedNonzero or WorkloadFailure.SeedTimeout or WorkloadFailure.SeedStillCreated
                => new("ASKEYC031", "RequiredSeed", LastCreatedWorkload.Seed),
            WorkloadFailure.SeedSecretInArguments or WorkloadFailure.SeedSecretInEnvironmentName or WorkloadFailure.SeedSecretInEnvironmentValue
                or WorkloadFailure.SeedArgumentsOverCommandBudget
                => new("ASKEYC031", "RequiredSeed", LastCreatedWorkload.Worker),
            WorkloadFailure.SeedCancelled
                => new("ASKEYC032", "AppHost", LastCreatedWorkload.Seed, ShutdownTrigger.CancelDuringSeed),
            WorkloadFailure.WorkerNonzero or WorkloadFailure.WorkerStillCreated
                => new("ASKEYC031", "RealmReconciliation", LastCreatedWorkload.Worker),
            WorkloadFailure.TransportUnavailable
                => new("ASKEYC031", "TransportReadiness", LastCreatedWorkload.Server),
            WorkloadFailure.ServerProfileMismatch
                => new("ASKEYC034", "TransportReadiness", LastCreatedWorkload.Server, RetainMarker: true),
            WorkloadFailure.WebExit or WorkloadFailure.ServerExit
                => new("ASKEYC031", "Monitoring", LastCreatedWorkload.Web, ShutdownTrigger.FailAfterReady),
            WorkloadFailure.UnownedProject => new("ASKEYC028", "Preparation", LastCreatedWorkload.None),
            WorkloadFailure.MissingReference => new("ASKEYC031", "OwnerFence", LastCreatedWorkload.Anchor),
            WorkloadFailure.AnchorStartAcknowledgement
                => new("ASKEYC034", "OwnerFence", LastCreatedWorkload.Anchor, RetainMarker: true),
            WorkloadFailure.OwnerLossDuringWorkflow => new("ASKEYC034", "OwnerFence", LastCreatedWorkload.Anchor),
            WorkloadFailure.CancelBeforeCreate => new("ASKEYC032", "AppHost", LastCreatedWorkload.None),
            WorkloadFailure.FenceFailureAfterStop
                => new("ASKEYC034", "Shutdown", LastCreatedWorkload.Web, ShutdownTrigger.CancelAfterReady, RetainMarker: true),
            WorkloadFailure.WorkflowPastStopDeadline
                => new("ASKEYC034", "Shutdown", LastCreatedWorkload.Web, ShutdownTrigger.HoldWorkflowAtReady, RetainMarker: true),
            _ => throw new ArgumentOutOfRangeException(nameof(Failure))
        };

        internal WorkflowOutcome Expected
        {
            get
            {
                var outcome = FaultOutcome;
                var retainMarker = outcome.RetainMarker || UnverifiedStop || InventoryDrift is not null
                    || HoldHostStopSynchronously.HasValue || HostStopFailure && Failure != WorkloadFailure.UnownedProject
                    || HostDisposeFailure;
                return retainMarker || HostStopFailure
                    ? outcome with { Code = "ASKEYC034", FailurePhase = outcome.FailurePhase ?? "Shutdown", RetainMarker = retainMarker }
                    : outcome;
            }
        }

        internal bool KeepsSeedRunning => Failure is WorkloadFailure.SeedTimeout or WorkloadFailure.SeedCancelled;
        internal bool HasServer => FaultOutcome.LastCreated is LastCreatedWorkload.Server
            or LastCreatedWorkload.Worker or LastCreatedWorkload.Seed or LastCreatedWorkload.Web;
        internal bool HasWorker => FaultOutcome.LastCreated is LastCreatedWorkload.Worker
            or LastCreatedWorkload.Seed or LastCreatedWorkload.Web;
        internal bool RejectsSecretBeforeSeed => Failure is WorkloadFailure.SeedSecretInArguments
            or WorkloadFailure.SeedSecretInEnvironmentName or WorkloadFailure.SeedSecretInEnvironmentValue;
        internal bool ExpectsObservation => Storage is not null;
        internal bool ExpectsInitializer => Storage == "new";
        internal bool ExpectsCleanup => !Expected.RetainMarker && Failure != WorkloadFailure.UnownedProject;
        internal string[] ExpectedRoles
        {
            get
            {
                var lastCreated = FaultOutcome.LastCreated;
                var roles = new List<string>();
                if (lastCreated is LastCreatedWorkload.Anchor or LastCreatedWorkload.Server or LastCreatedWorkload.Worker
                    or LastCreatedWorkload.Seed or LastCreatedWorkload.Web) roles.Add("anchor");
                if (HasServer) roles.Add("keycloak");
                if (ExpectsInitializer) roles.Add("initialize");
                if (HasWorker) roles.Add("worker");
                if (lastCreated is LastCreatedWorkload.Seed or LastCreatedWorkload.Web)
                {
                    roles.Add("seed-workload");
                    if (PublicThemeAndSeeds) roles.Add("second-seed");
                }
                if (lastCreated == LastCreatedWorkload.Web) roles.Add("web-workload");
                return roles.ToArray();
            }
        }
    }

    private static Task RunScenarioAsync(WorkflowScenario scenario) => WorkflowFixture.RunAsync(scenario);

    /// <summary>Runs the Aspire host and verifies each supervised workflow scenario.</summary>
    private static class WorkflowFixture
    {
        internal static async Task RunAsync(WorkflowScenario scenario)
        {
            var failure = scenario.Failure;
            var confidential = scenario.Confidential;
            var storage = scenario.Storage;
            var usePinnedTransport = scenario.UsePinnedTransport;
            var publicThemeAndSeeds = scenario.PublicThemeAndSeeds;
            var anchorStartUncertain = failure == WorkloadFailure.AnchorStartAcknowledgement;
            var transportUnavailable = failure == WorkloadFailure.TransportUnavailable;
            var expected = scenario.Expected;

            using var directory = new TempDirectory();
            var physicalRoot = PhysicalTempRoot(directory.Path);
            var payload = TestPathUtils.PathUnder(physicalRoot, "payload");
            Directory.CreateDirectory(payload);
            File.WriteAllText(TestPathUtils.PathUnder(payload, "App.dll"), "synthetic workload payload");
            const string publicIssuer = "https://auth.example.test";
            const string publicWeb = "https://web.example.test";
            const string themeName = "fixture-theme";
            var themeRoot = TestPathUtils.PathUnder(physicalRoot, "theme");
            if (publicThemeAndSeeds)
            {
                var login = Directory.CreateDirectory(TestPathUtils.PathUnder(themeRoot, "login"));
                File.WriteAllText(TestPathUtils.PathUnder(login.FullName, "theme.properties"), "parent=keycloak\n");
                // The coverage collector instruments the in-process Core assembly. The consumer
                // payload must match the original Core bytes in the packaged worker closure.
                var workerDirectory = AppSurfaceKeycloakRealmReadyWorker.ResolveSupervisedDirectory();
                var coreAssembly = SupervisedKeycloakRunLayout.WorkerCoreAssembly.Name;
                File.Copy(TestPathUtils.PathUnder(workerDirectory, coreAssembly),
                    TestPathUtils.PathUnder(payload, coreAssembly));
            }
            var shutdownMilestone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var fixtureLifetime = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var keycloakPort = FreePort();
            using var tlsListener = usePinnedTransport ? new TcpListener(IPAddress.Loopback, keycloakPort) : null;
            var dockerFixture = new SyntheticDockerFixture(scenario, fixtureLifetime, keycloakPort, tlsListener);
            var docker = dockerFixture.Docker;

            var builder = SyntheticAspireHostFixture.CreateBuilder(physicalRoot);
            var heldHost = scenario.HoldHostStopSynchronously is { } synchronous ? new HeldHostStop(synchronous) : null;
            var runtimeLifetime = new RuntimeLifetime(scenario.HostStopFailure, scenario.HostDisposeFailure);
            builder.Services.AddSingleton<IHostLifetime>(_ => heldHost is null ? runtimeLifetime : heldHost);

            var username = builder.AddParameter("test-user", () => "test-user");
            var password = builder.AddParameter("test-password", () => SyntheticAdminPassword, secret: true);
            var execution = new AppSurfaceKeycloakSupervisedOptions
            {
                LeaseRoot = TestPathUtils.PathUnder(physicalRoot, "leases"),
                RunRoot = TestPathUtils.PathUnder(physicalRoot, "runs"),
                DockerEndpoint = DockerEndpoint(),
                TransportReadyTimeout = TimeSpan.FromSeconds(2),
                LocalSeedTimeout = TimeSpan.FromSeconds(2)
            };
            var options = new AppSurfaceKeycloakOptions
            {
                KeycloakPort = keycloakPort,
                WebProofPort = FreePort(),
                ClientMode = confidential ? KeycloakClientMode.Confidential : KeycloakClientMode.Public,
                RequireIdentitySeed = true,
                PersistentVolumeName = storage is null ? null : VolumeName,
                SupervisedExecution = execution
            };
            options.SeededUsers.Clear();
            var expectedKeycloakImage = AppSurfaceKeycloakSupervisedOptions.TaggedQualifiedKeycloakImage;
            string[]? stagedContainerRoles = null;
            if (publicThemeAndSeeds)
            {
                expectedKeycloakImage = "quay.io/keycloak/keycloak:26.6@" + ImageId;
                execution.KeycloakImage = "quay.io/keycloak/keycloak@" + ImageId;
                options.Authority = new Uri(publicIssuer + "/realms/" + options.Realm);
                options.ApprovedHttpsOrigins.Add(new Uri(publicIssuer));
                options.ApprovedHttpsOrigins.Add(new Uri(publicWeb));
                options.RedirectUris.Add(new Uri(publicWeb + options.CallbackPath));
                options.PostLogoutRedirectUris.Add(new Uri(publicWeb + options.SignedOutCallbackPath));
                options.LoginTheme = AppSurfaceKeycloakThemeOptions.Login(themeName, themeRoot,
                    AppSurfaceKeycloakImageReference.Parse(expectedKeycloakImage));
                options.LoginTheme.Platform = "linux/arm64";
            }
            if (scenario.Brand is { } brand)
            {
                brand.Configure(options, storage is "uid1000" or "mixed"
                    ? BrandedFixture.ReviewVolume(DaemonId,
                        new(VolumeName, "created", SyntheticDockerFixture.VolumeRoot, SyntheticDockerFixture.Stamp))
                    : null);
                expectedKeycloakImage = brand.Manifest;
            }
            var declaredBindings = new AppSurfaceKeycloakCredentialBindings();
            if (confidential)
            {
                options.IdentityProviders.Add(new("google", "synthetic-provider-client"));
                declaredBindings.ClientSecret = builder.AddParameter("client-secret", () => "fixture-private-client", secret: true);
                declaredBindings.IdentityProviderSecrets.Add("google",
                    builder.AddParameter("provider-secret", () => "fixture-private-provider", secret: true));
            }
            var registration = options.CreateRegistrationSnapshot();
            var bindings = declaredBindings.CreateSnapshot(builder, registration.Desired, username, password);
            var transport = new TransportReadinessHandler(publicThemeAndSeeds, transportUnavailable);
            using var http = new HttpClient(transport);
            var resource = AppSurfaceKeycloakSupervisedRun.Register(builder, "identity", registration, bindings, docker,
                httpClient: usePinnedTransport ? null : () => http);
            var run = Assert.IsType<AppSurfaceKeycloakSupervisedRun>(resource.SupervisedRun);
            if (!scenario.AttachLifecycleObservation)
            {
                Assert.Equal("Pending", run.DiagnosticCode);
                transport.BeforeResponse = () => Assert.Equal("Pending", run.DiagnosticCode);
            }
            run.InjectUnverifiedStop = scenario.UnverifiedStop;
            var seed = new AppSurfaceKeycloakSupervisedWorkload("seed-workload", payload, "App.dll", []);
            const string seedCredentialValue = "qualified-seed-only-fixture-value";
            var seedResolutions = 0;
            if (publicThemeAndSeeds)
            {
                run.WithPublicInputs(new Dictionary<string, string> { ["PublicWebOrigin"] = publicWeb });
                var seedCredential = builder.AddParameter("seed-credential", () =>
                {
                    Interlocked.Increment(ref seedResolutions);
                    return seedCredentialValue;
                }, secret: true);
                seed = seed with { PrivateInputs = seed.PrivateInputs.Add("SeedCredential", seedCredential) };
            }
            if (failure == WorkloadFailure.SeedSecretInArguments)
                seed = seed with { Arguments = ["--fixture=" + SyntheticAdminPassword] };
            if (failure == WorkloadFailure.SeedArgumentsOverCommandBudget)
                seed = seed with { Arguments = Enumerable.Repeat(new string('a', 4096), 17).ToImmutableArray() };
            if (failure == WorkloadFailure.SeedSecretInEnvironmentName)
                seed = seed with { Environment = seed.Environment.Add("FIXTURE_" + SyntheticAdminPassword, "fixture-value") };
            if (failure == WorkloadFailure.SeedSecretInEnvironmentValue)
                seed = seed with { Environment = seed.Environment.Add("FIXTURE_VALUE", SyntheticAdminPassword) };
            run.WithSeed(seed);
            if (publicThemeAndSeeds)
                run.WithSeed(seed with { Name = "second-seed" });
            run.WithWeb(new("web-workload", payload, "App.dll", [])
            {
                Environment = ImmutableDictionary<string, string>.Empty.Add("APP_WORKLOAD", "fixture-web")
            });
            if (failure == WorkloadFailure.UnownedProject)
                builder.AddResource(new ProjectResource("unowned-host-project"));
            using var appCancellation = new CancellationTokenSource();
            var heldWorkflow = failure == WorkloadFailure.WorkflowPastStopDeadline
                ? new HeldWorkflow(execution.LeaseRoot, run.OwnerId, scenario.HoldCancellationCallback)
                : null;
            if (scenario.AttachLifecycleObservation) run.LifecycleObservation = Observe;

            async Task Observe(string phase, CancellationToken token)
            {
                if (phase == "staged" && storage is not null)
                {
                    var activePath = Assert.Single(Directory.EnumerateFiles(execution.LeaseRoot, "active.json", SearchOption.AllDirectories));
                    using var marker = JsonDocument.Parse(File.ReadAllBytes(activePath));
                    stagedContainerRoles = marker.RootElement.GetProperty("Containers").EnumerateArray()
                        .Select(container => container.GetProperty("Role").GetString()!).ToArray();
                }
                if (anchorStartUncertain && phase == "anchor-start-ack")
                    throw new IOException("Fixture loses the anchor start acknowledgement before saving it.");
                if (failure == WorkloadFailure.OwnerLossDuringWorkflow && phase == "fence-ready")
                {
                    dockerFixture.DisconnectOwner();
                    // Wait for the owner-connection failure to trigger shutdown before failing the workflow too.
                    await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    throw new IOException("Fixture workflow fails after owner connection loss.");
                }
                if (failure == WorkloadFailure.SeedCancelled && phase == "seed-workload-started")
                    shutdownMilestone.TrySetResult();
                if (failure == WorkloadFailure.CancelBeforeCreate && phase == "anchor-intent")
                {
                    appCancellation.Cancel();
                    await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                }
                if (phase == "ready")
                {
                    if (heldWorkflow is not null)
                        await heldWorkflow.WaitForReleaseAsync(token);
                    if (scenario.RejectsSecretBeforeSeed)
                        appCancellation.Cancel();
                    if (failure == WorkloadFailure.WebExit)
                    {
                        lock (dockerFixture.ContainersLock)
                        {
                            var web = Assert.Single(dockerFixture.Containers.Values, container => container.Role == "web-workload");
                            web.Running = false;
                            web.Status = "exited";
                            web.ExitCode = 19;
                        }
                    }
                    if (failure == WorkloadFailure.ServerExit)
                    {
                        lock (dockerFixture.ContainersLock)
                        {
                            var server = Assert.Single(dockerFixture.Containers.Values, container => container.Role == "keycloak");
                            server.Running = false;
                            server.Status = "exited";
                            server.ExitCode = 19;
                        }
                    }
                    shutdownMilestone.TrySetResult();
                }
            }

            var beforeClean = false;
            run.BeforeCleanObservation = _ =>
            {
                beforeClean = true;
                if (storage is not null)
                {
                    Assert.NotNull(stagedContainerRoles);
                    Assert.DoesNotContain("initialize", stagedContainerRoles!);
                    Assert.DoesNotContain("observation", stagedContainerRoles!);
                    var activePath = Assert.Single(Directory.EnumerateFiles(execution.LeaseRoot, "active.json", SearchOption.AllDirectories));
                    using var marker = JsonDocument.Parse(File.ReadAllBytes(activePath));
                    var roles = marker.RootElement.GetProperty("Containers").EnumerateArray()
                        .Select(container => container.GetProperty("Role").GetString()!).ToArray();
                    Assert.DoesNotContain("initialize", roles);
                    Assert.DoesNotContain("observation", roles);
                }
                if (publicThemeAndSeeds)
                {
                    foreach (var role in new[] { "seed-workload", "second-seed" })
                    {
                        var privateDirectory = TestPathUtils.PathUnder(run.RunDirectory, "private-workloads", role);
                        var privateFile = Assert.Single(Directory.EnumerateFileSystemEntries(privateDirectory));
                        Assert.Equal(TestPathUtils.PathUnder(privateDirectory, "input.json"), privateFile);
                        var privateInput = File.ReadAllText(privateFile);
                        using var parsed = JsonDocument.Parse(privateInput);
                        Assert.Equal(seedCredentialValue, parsed.RootElement.GetProperty("SeedCredential").GetString());
                    }
                    var webPrivateDirectory = TestPathUtils.PathUnder(run.RunDirectory, "private-workloads", "web-workload");
                    Assert.False(Directory.Exists(webPrivateDirectory));
                    var publicInput = File.ReadAllText(TestPathUtils.PathUnder(run.RunDirectory, "public", "config.json"));
                    using var publicConfig = JsonDocument.Parse(publicInput);
                    Assert.Equal(publicWeb, publicConfig.RootElement.GetProperty("PublicWebOrigin").GetString());
                    Assert.Equal(options.Authority!.OriginalString, publicConfig.RootElement.GetProperty("Authority").GetString());
                    Assert.Equal($"https://localhost:{keycloakPort}/realms/{options.Realm}",
                        publicConfig.RootElement.GetProperty("AdminAuthority").GetString());
                    using var workerBindings = JsonDocument.Parse(
                        File.ReadAllText(TestPathUtils.PathUnder(run.RunDirectory, "private-worker", "bindings.json")));
                    Assert.Equal($"https://localhost:{keycloakPort}/", workerBindings.RootElement.GetProperty("BaseAddress").GetString());
                    Assert.DoesNotContain(seedCredentialValue, publicInput);
                }
                lock (dockerFixture.ContainersLock)
                {
                    Assert.All(dockerFixture.Containers.Values, container => Assert.False(container.Running));
                    foreach (var seedContainer in dockerFixture.Containers.Values.Where(container => container.Role is "seed-workload" or "second-seed"))
                    {
                        var mount = Assert.Single(seedContainer.Mounts, candidate => candidate.Destination == "/proof/private");
                        Assert.Equal(TestPathUtils.PathUnder(run.RunDirectory, "private-workloads", seedContainer.Role), mount.Source);
                        Assert.False(mount.Writable);
                        Assert.True(Assert.Single(seedContainer.Mounts, candidate => candidate.Destination == "/proof/state").Writable);
                        if (!publicThemeAndSeeds)
                        {
                            using var emptyInputs = JsonDocument.Parse(File.ReadAllText(TestPathUtils.PathUnder(mount.Source, "input.json")));
                            Assert.Empty(emptyInputs.RootElement.EnumerateObject());
                        }
                    }
                    Assert.All(dockerFixture.Commands.Where(command => command[0] == "rm"),
                        command => Assert.Contains(dockerFixture.Containers[command[1]].Role, new[] { "observation", "initialize" }));
                }
                return Task.CompletedTask;
            };

            var app = builder.Build();
            using var standardError = new StringWriter();
            var running = run.RunAsync(app, appCancellation.Token,
                heldWorkflow?.StopTimeProvider ?? heldHost?.StopTimeProvider ?? TimeProvider.System, standardError);
            var result = expected.Shutdown == ShutdownTrigger.HoldWorkflowAtReady
                ? await Assert.IsType<HeldWorkflow>(heldWorkflow).StopAndVerifyAsync(running, appCancellation, dockerFixture.AnchorStopped)
                : heldHost is not null
                    ? await heldHost.StopAndVerifyAsync(running, appCancellation, shutdownMilestone.Task)
                    : await CompleteOrdinaryRunAsync();
            if (heldWorkflow is not null) await runtimeLifetime.Disposed.WaitAsync(TimeSpan.FromSeconds(5));
            if (dockerFixture.HeartbeatFixture is not null) await dockerFixture.HeartbeatFixture.WaitAsync(TimeSpan.FromSeconds(2));
            if (usePinnedTransport)
                await Assert.IsAssignableFrom<Task>(dockerFixture.TlsFixture).WaitAsync(TimeSpan.FromSeconds(2));

            Assert.Equal(expected.Code == "Completed" ? 0 : 1, result.ExitCode);
            Assert.Equal(expected.Code, result.Code);
            Assert.Equal(result.Code, run.DiagnosticCode);
            var diagnostic = standardError.ToString();
            if (expected.FailurePhase is { } expectedPhase)
            {
                Assert.Contains($"Code: {expected.Code}.", diagnostic, StringComparison.Ordinal);
                Assert.Contains($"First failure phase: {expectedPhase}.", diagnostic, StringComparison.Ordinal);
                Assert.DoesNotContain(SyntheticAdminPassword, diagnostic, StringComparison.Ordinal);
            }
            else Assert.Empty(diagnostic);
            Assert.Equal(expected.RetainMarker, result.ActiveRetained);
            Assert.Equal(scenario.ExpectsCleanup, beforeClean);
            Assert.InRange(result.StopSeconds, 0, 30);
            if (scenario.HostDisposeFailure)
            {
                lock (dockerFixture.ContainersLock)
                    Assert.All(dockerFixture.Containers.Values, container => Assert.False(container.Running));
            }
            if (failure == WorkloadFailure.UnownedProject)
            {
                Assert.Empty(dockerFixture.Commands);
                Assert.False(Directory.Exists(run.RunDirectory));
                Assert.False(Directory.Exists(execution.LeaseRoot));
                return;
            }
            if (failure == WorkloadFailure.CancelBeforeCreate)
            {
                Assert.DoesNotContain(dockerFixture.Commands, command => command[0] is "create" or "start" or "rm");
                Assert.Empty(Directory.EnumerateFiles(execution.LeaseRoot, "active.json", SearchOption.AllDirectories));
                return;
            }
            Assert.True(Guid.TryParseExact(dockerFixture.OwnerId, "N", out _));
            Assert.Equal(dockerFixture.OwnerId, run.OwnerId);
            lock (dockerFixture.ContainersLock)
            {
                AssertCreatedRoles();
                AssertServerConfiguration();
                AssertContainerOwnership();
                AssertWorkerCommand();
                AssertWebWorkload();
            }

            var observed = dockerFixture.Commands.ToArray();
            if (failure == WorkloadFailure.ServerProfileMismatch)
            {
                var server = Assert.Single(dockerFixture.Containers.Values, item => item.Role == "keycloak");
                Assert.DoesNotContain(scenario.OmittedServerCreateFlag!, server.CreateArguments);
                Assert.DoesNotContain(observed, command => command[0] == "start" && command[1] == server.Id);
            }
            AssertVolumeCommands();
            AssertShutdownCommands();
            AssertPublicWorkload();
            var leaseName = storage is null ? "disposable-" + dockerFixture.OwnerId : VolumeName;
            var leaseKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(DaemonId + "\n" + leaseName))).ToLowerInvariant();
            var markerPath = TestPathUtils.PathUnder(execution.LeaseRoot, leaseKey, "active.json");
            Assert.Equal(expected.RetainMarker, File.Exists(markerPath));
            if (anchorStartUncertain)
            {
                using var marker = JsonDocument.Parse(File.ReadAllText(markerPath));
                Assert.True(marker.RootElement.GetProperty("LaunchUncertain").GetBoolean());
                Assert.False(marker.RootElement.GetProperty("OwnerFenceEstablished").GetBoolean());
            }
            if (transportUnavailable) Assert.True(transport.Calls >= 2);

            void AssertVolumeCommands()
            {
                if (scenario.ExpectsObservation)
                {
                    var observationNamePrefix = $"appsurface-owned-{run.OwnerId}-observe-";
                    var volumeObservers = observed.Where(command => command[0] == "create"
                        && ValueAfter(command, "--name").StartsWith(observationNamePrefix, StringComparison.Ordinal)).ToArray();
                    Assert.NotEmpty(volumeObservers);
                    Assert.All(volumeObservers, command =>
                        Assert.True(Guid.TryParseExact(ValueAfter(command, "--name").AsSpan(observationNamePrefix.Length), "N", out _)));
                    Assert.Equal(scenario.ExpectsInitializer ? KeycloakWorkerProtocol.VolumeIncarnation
                        : KeycloakWorkerProtocol.VolumeOwnership, volumeObservers[0][^1]);
                    Assert.All(volumeObservers.Skip(1), command => Assert.Equal(KeycloakWorkerProtocol.VolumeIncarnation, command[^1]));
                }
                var initializers = dockerFixture.Containers.Values.Where(container => container.Role == "initialize").ToArray();
                if (scenario.ExpectsInitializer)
                {
                    var initializer = Assert.Single(initializers);
                    var assemblyIndex = Array.IndexOf(initializer.CreateArguments, SupervisedKeycloakRunLayout.WorkerAssembly.ContainerPath);
                    Assert.True(assemblyIndex >= 0, "The initializer must launch the packaged worker.");
                    Assert.Equal(new[] { KeycloakWorkerProtocol.InitializeVolume, SupervisedKeycloakContainerProfile.UserId(),
                        JsonSerializer.Serialize(SyntheticDockerFixture.Stamp) }, initializer.CreateArguments[(assemblyIndex + 1)..]);
                    Assert.Equal(SyntheticDockerFixture.Stamp, JsonSerializer.Deserialize<KeycloakVolumeIncarnation>(
                        initializer.CreateArguments[^1], KeycloakWorkerProtocol.VolumeMetadataJson));
                    var createIndex = Array.IndexOf(observed, initializer.CreateArguments);
                    var startIndex = Array.FindIndex(observed, command => command[0] == "start" && command[1] == initializer.Id);
                    Assert.True(createIndex >= 0 && startIndex > createIndex);
                    Assert.Contains(observed.Take(createIndex), command => command[0] == "logs"
                        && dockerFixture.Containers[command[1]].Role == "observation");
                }
                else Assert.Empty(initializers);
            }

            void AssertShutdownCommands()
            {
                Assert.Contains(observed, command => command[0] == "create" && command.Contains("appsurface.run=" + dockerFixture.OwnerId, StringComparer.Ordinal)
                    && command.Contains("appsurface.supervised=1", StringComparer.Ordinal));
                Assert.Contains(observed, command => command[0] == "ps");
                Assert.Contains(observed, command => command[0] == "inspect");
                Assert.Contains(observed, command => command[0] == "stop" && command[^1] == dockerFixture.AnchorId);
                Assert.Equal(scenario.KeepsSeedRunning, dockerFixture.SeedWasRunningAtFence);
                Assert.Equal(scenario.DelayedWebStop, dockerFixture.ObservedWebStillStopping);
                Assert.DoesNotContain(observed.SelectMany(command => command),
                    argument => argument.Contains(SyntheticAdminPassword, StringComparison.Ordinal));
                var firstRemove = Array.FindIndex(observed, command => command[0] == "rm"
                    && dockerFixture.Containers[command[1]].Role is not ("observation" or "initialize"));
                var stopIndex = Array.FindIndex(observed, command => command[0] == "stop");
                if (expected.RetainMarker) Assert.Equal(-1, firstRemove);
                else Assert.True(firstRemove > stopIndex);
                string[] expectedRemoved;
                lock (dockerFixture.ContainersLock) expectedRemoved = scenario.ExpectsCleanup ? dockerFixture.Containers.Keys.Order(StringComparer.Ordinal).ToArray() : [];
                Assert.Equal(expectedRemoved, observed.Where(command => command[0] == "rm")
                    .Select(command => command[1]).Order(StringComparer.Ordinal).ToArray());
            }

            void AssertPublicWorkload()
            {
                if (publicThemeAndSeeds)
                {
                    Assert.Equal(3, transport.Calls);
                    Assert.Equal(1, seedResolutions);
                    var order = observed.Where(command => command[0] == "start")
                        .Select(command => dockerFixture.Containers[command[1]].Role).ToArray();
                    Assert.Equal(new[] { "anchor", "keycloak", "worker", "seed-workload", "second-seed", "web-workload" }, order);
                    Assert.DoesNotContain(observed.SelectMany(command => command), argument => argument.Contains(seedCredentialValue, StringComparison.Ordinal));
                    Assert.False(Directory.Exists(TestPathUtils.PathUnder(run.RunDirectory, "private-workloads")));
                }
            }

            void AssertCreatedRoles()
            {
                var roles = dockerFixture.Containers.Values.Select(container => container.Role).ToArray();
                Assert.Equal(scenario.ExpectedRoles.Order(StringComparer.Ordinal),
                    roles.Where(role => role != "observation").Order(StringComparer.Ordinal));
                if (scenario.ExpectsObservation) Assert.Contains("observation", roles);
            }

            void AssertServerConfiguration()
            {
                if (scenario.HasServer)
                {
                    var server = Assert.Single(dockerFixture.Containers.Values, item => item.Role == "keycloak");
                    Assert.Equal(expectedKeycloakImage, server.Image);
                    if (scenario.Brand?.Profile is { } profile)
                    {
                        Assert.Equal(profile.EntrypointPath, ValueAfter(server.CreateArguments, "--entrypoint"));
                        Assert.Contains(profile.SettingPrefix + "_PRIVACY_URL=" + profile.LegalOrigin + "/privacy/", server.CreateArguments);
                        Assert.Contains(profile.SettingPrefix + "_TERMS_URL=" + profile.LegalOrigin + "/terms/", server.CreateArguments);
                        Assert.Contains(profile.SettingPrefix + "_SUPPORT_URL=" + profile.SupportOrigin + "/support/", server.CreateArguments);
                        Assert.DoesNotContain(dockerFixture.Containers.Values.Where(item => item != server)
                            .SelectMany(item => item.CreateArguments), arg => execution.BrandedImage!.Environment.ContainsKey(arg.Split('=')[0]));
                        if (storage == "new") Assert.Equal(SupervisedKeycloakContainerProfile.UserId() + ":0", server.User);
                    }
                    else
                        Assert.Equal("/opt/keycloak/bin/kc.sh", ValueAfter(server.CreateArguments, "--entrypoint"));
                    const string disposableDataMount = "/opt/keycloak/data:rw,mode=1777,size=256m";
                    var namedDataMounts = server.Mounts.Where(mount => mount.Type == "volume" && mount.Source == VolumeName);
                    if (storage is null)
                    {
                        Assert.Empty(namedDataMounts);
                        Assert.Contains(disposableDataMount, server.CreateArguments);
                    }
                    else
                    {
                        var dataMount = Assert.Single(namedDataMounts);
                        Assert.Equal("/opt/keycloak/data", dataMount.Destination);
                        Assert.True(dataMount.Writable);
                        Assert.DoesNotContain(disposableDataMount, server.CreateArguments);
                    }
                    if (storage is "uid1000" or "uid1000-empty")
                    {
                        Assert.Equal("1000:0", server.User);
                        Assert.Contains("--https-certificate-file=/proof/server/server.crt", server.CreateArguments);
                    }
                    if (storage == "mixed")
                    {
                        Assert.Equal(SupervisedKeycloakContainerProfile.UserId() + ":0", server.User);
                        Assert.Contains("--https-certificate-file=/proof/public/server.crt", server.CreateArguments);
                    }
                    if (publicThemeAndSeeds || scenario.Brand is not null)
                    {
                        var mount = Assert.Single(server.Mounts, candidate => candidate.Destination ==
                            "/opt/keycloak/themes/" + (scenario.Brand?.Profile.ThemeName ?? themeName));
                        Assert.Equal(scenario.Brand?.Theme ?? themeRoot, mount.Source);
                        Assert.False(mount.Writable);
                        Assert.Contains("--spi-theme--cache-themes=false", server.CreateArguments);
                        Assert.Contains("--spi-theme--static-max-age=-1", server.CreateArguments);
                    }
                    if (publicThemeAndSeeds)
                    {
                        Assert.Contains("--hostname=" + publicIssuer, server.CreateArguments);
                        Assert.Contains("--hostname-admin=https://localhost:" + keycloakPort, server.CreateArguments);
                        Assert.Contains("--spi-theme--cache-templates=false", server.CreateArguments);
                    }
                }
            }

            void AssertContainerOwnership()
            {
                Assert.All(dockerFixture.Containers.Values, container =>
                {
                    Assert.StartsWith($"appsurface-owned-{run.OwnerId}-", container.Name, StringComparison.Ordinal);
                    Assert.False(container.Running);
                    Assert.Equal(scenario.ExpectsCleanup, container.Removed);
                });
                var anchor = Assert.Single(dockerFixture.Containers.Values, item => item.Role == "anchor");
                Assert.Equal(confidential, anchor.Mounts.Any(mount => mount.Destination == "/proof/private"));
                var expectedNamespace = "container:" + anchor.Id;
                Assert.All(dockerFixture.Containers.Values.Where(item => item.Role is not ("anchor" or "observation" or "initialize")),
                    member =>
                    {
                        Assert.Contains("--pid", member.CreateArguments);
                        Assert.Equal(expectedNamespace, ValueAfter(member.CreateArguments, "--pid"));
                        Assert.Contains("--network", member.CreateArguments);
                        Assert.Equal(expectedNamespace, ValueAfter(member.CreateArguments, "--network"));
                    });
            }

            void AssertWorkerCommand()
            {
                if (scenario.HasWorker)
                {
                    var worker = Assert.Single(dockerFixture.Containers.Values, item => item.Role == "worker");
                    var assemblyIndex = Array.IndexOf(worker.CreateArguments, SupervisedKeycloakRunLayout.WorkerAssembly.ContainerPath);
                    Assert.True(assemblyIndex >= 0, "The reconciliation command must launch the packaged worker.");
                    string[] expectedArgs =
                        ["--appsurface-keycloak-reconcile", "/proof/public/desired.json", "/proof/private/bindings.json", "/proof/state/worker-result.json"];
                    Assert.Equal(expectedArgs, worker.CreateArguments[(assemblyIndex + 1)..]);
                }
            }

            void AssertWebWorkload()
            {
                if (expected.LastCreated == LastCreatedWorkload.Web)
                {
                    var web = Assert.Single(dockerFixture.Containers.Values, item => item.Role == "web-workload");
                    Assert.DoesNotContain(web.Mounts, mount => mount.Destination == "/proof/private");
                    Assert.False(Assert.Single(web.Mounts, mount => mount.Destination == "/proof/state").Writable);
                    Assert.Contains("APP_WORKLOAD=fixture-web", web.CreateArguments);
                    Assert.Equal("NUGET_PACKAGES=/nuget", Assert.Single(web.CreateArguments,
                        argument => argument.StartsWith("NUGET_PACKAGES=", StringComparison.Ordinal)));
                    Assert.Equal("HOME=/tmp/home", Assert.Single(web.CreateArguments,
                        argument => argument.StartsWith("HOME=", StringComparison.Ordinal)));
                }
            }

            async Task<AppSurfaceKeycloakSupervisedResult> CompleteOrdinaryRunAsync()
            {
                if (expected.Shutdown != ShutdownTrigger.WorkflowExit)
                {
                    using var observation = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                    var milestone = scenario.AttachLifecycleObservation ? shutdownMilestone.Task : ObservePublicReadiness();
                    Task first;
                    try
                    {
                        first = await Task.WhenAny(milestone, running).WaitAsync(observation.Token);
                    }
                    catch (OperationCanceledException) when (observation.IsCancellationRequested)
                    {
                        appCancellation.Cancel();
                        await running.WaitAsync(TimeSpan.FromSeconds(30));
                        throw;
                    }
                    if (first == running)
                    {
                        observation.Cancel();
                        if (dockerFixture.HeartbeatFixture is { IsFaulted: true } heartbeat)
                            await heartbeat;
                        if (dockerFixture.TlsFixture is not null) await dockerFixture.TlsFixture.WaitAsync(TimeSpan.FromSeconds(2));
                        Assert.Fail($"The supervised run exited before the expected lifecycle milestone with {(await running).Code}. {standardError}");
                    }
                    await milestone;
                    if (!scenario.AttachLifecycleObservation) Assert.Equal("Ready", run.DiagnosticCode);
                    if (expected.Shutdown is ShutdownTrigger.CancelAfterReady or ShutdownTrigger.CancelDuringSeed)
                        appCancellation.Cancel();

                    async Task ObservePublicReadiness()
                    {
                        while (run.DiagnosticCode != "Ready")
                            await Task.Delay(TimeSpan.FromMilliseconds(20), observation.Token);
                    }
                }
                return await running.WaitAsync(TimeSpan.FromSeconds(30));
            }
        }
    }

    private sealed class HeldWorkflow(string leaseRoot, string ownerId, bool holdCancellationCallback)
    {
        private readonly string _volumeName = "disposable-" + ownerId;
        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _cancelling = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly StopClock _clock = new();

        internal TimeProvider StopTimeProvider => _clock;

        internal async Task WaitForReleaseAsync(CancellationToken token)
        {
            using var registration = holdCancellationCallback
                ? token.Register(() =>
                {
                    _cancelling.TrySetResult();
                    // Cancellation callbacks are synchronous even though the caller must be able to stop waiting.
                    _release.Task.GetAwaiter().GetResult();
                })
                : default;
            _ready.TrySetResult();
            // Model an in-flight operation that cannot settle until the test releases it.
            await _release.Task;
        }

        internal async Task<AppSurfaceKeycloakSupervisedResult> StopAndVerifyAsync(
            Task<AppSurfaceKeycloakSupervisedResult> running, CancellationTokenSource cancellation, Task anchorStopped)
        {
            var verifiedContention = false;
            try
            {
                var first = await Task.WhenAny(_ready.Task, running).WaitAsync(TimeSpan.FromSeconds(20));
                if (first == running)
                    Assert.Fail("The supervised run exited before the held workflow reached readiness with " + (await running).Code);

                cancellation.Cancel();
                if (holdCancellationCallback)
                    await _cancelling.Task.WaitAsync(TimeSpan.FromSeconds(5));
                // The exact anchor stop confirms shutdown has armed the timer before we advance it.
                await anchorStopped.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.False(running.IsCompleted);
                _clock.Expire();
                var result = await running.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(30d, result.StopSeconds);
                var contention = Assert.Throws<QualifiedOwnershipFailure>(() =>
                {
                    using var unexpectedLease = SupervisedVolumeLease.Acquire(leaseRoot, DaemonId, _volumeName);
                });
                Assert.Equal("Contention", contention.Kind);
                verifiedContention = true;
                return result;
            }
            finally
            {
                _release.TrySetResult();
                try
                {
                    if (!running.IsCompleted)
                    {
                        cancellation.Cancel();
                        await running.WaitAsync(TimeSpan.FromSeconds(5));
                    }

                    if (_ready.Task.IsCompletedSuccessfully)
                        await VerifyReleasedLeaseRetainsMarkerAsync();
                }
                catch when (!verifiedContention)
                {
                    // Preserve the original failure when settlement fails during teardown.
                }
            }
        }

        private async Task VerifyReleasedLeaseRetainsMarkerAsync()
        {
            using var observation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (true)
            {
                try
                {
                    using var lease = SupervisedVolumeLease.Acquire(leaseRoot, DaemonId, _volumeName);
                    Assert.True(lease.HasActive);
                    return;
                }
                catch (QualifiedOwnershipFailure error) when (error.Kind == "Contention")
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(10), observation.Token);
                }
            }
        }
    }

    private sealed class HeldHostStop(bool synchronous) : IHostLifetime, IDisposable
    {
        private readonly StopClock _clock = new();
        private readonly TaskCompletionSource _enteredStop = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _releaseStop = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TimeProvider StopTimeProvider => _clock;

        public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken)
        {
            _enteredStop.TrySetResult();
            if (synchronous) _releaseStop.Task.GetAwaiter().GetResult();
            return _releaseStop.Task;
        }

        public void Dispose() => _disposed.TrySetResult();

        internal async Task<AppSurfaceKeycloakSupervisedResult> StopAndVerifyAsync(
            Task<AppSurfaceKeycloakSupervisedResult> running, CancellationTokenSource cancellation, Task ready)
        {
            var cancellationRequest = Task.CompletedTask;
            try
            {
                var first = await Task.WhenAny(ready, running).WaitAsync(TimeSpan.FromSeconds(20));
                if (first == running)
                    Assert.Fail("The supervised run exited before the host stop test reached readiness with " + (await running).Code);

                cancellationRequest = cancellation.CancelAsync();
                await _enteredStop.Task.WaitAsync(TimeSpan.FromSeconds(5));
                _clock.Expire();
                var result = await running.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(30d, result.StopSeconds);
                Assert.False(_disposed.Task.IsCompleted);
                return result;
            }
            finally
            {
                _releaseStop.TrySetResult();
                await cancellationRequest.WaitAsync(TimeSpan.FromSeconds(5));
                if (_enteredStop.Task.IsCompleted)
                    await _disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
    }

    private sealed class StopClock : TimeProvider, ITimer
    {
        private static readonly TimeSpan StopBound = TimeSpan.FromSeconds(30);
        private long _timestamp;
        private Action? _expire;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _timestamp);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Assert.Equal(StopBound, dueTime);
            Assert.Equal(Timeout.InfiniteTimeSpan, period);
            Assert.Null(Interlocked.CompareExchange(ref _expire, () => callback(state), null));
            return this;
        }

        internal void Expire()
        {
            Interlocked.Exchange(ref _timestamp, StopBound.Ticks);
            var expire = Interlocked.Exchange(ref _expire, null);
            Assert.NotNull(expire);
            expire();
        }

        bool ITimer.Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();

        void IDisposable.Dispose() => Interlocked.Exchange(ref _expire, null);

        ValueTask IAsyncDisposable.DisposeAsync()
        {
            ((IDisposable)this).Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class SyntheticDockerFixture
    {
        internal const string VolumeRoot = "/fixture/volumes/simulated-keycloak-data/_data";
        private readonly WorkflowScenario _scenario;
        private readonly CancellationTokenSource _lifetime;
        private readonly int _keycloakPort;
        private readonly TcpListener? _tlsListener;
        private readonly bool _failSeed;
        private readonly bool _keepSeedRunning;
        private readonly bool _referenceMissing;
        private readonly bool _workerFails;
        private readonly bool _anchorStartUncertain;
        private readonly bool _publicThemeAndSeeds;
        private readonly TaskCompletionSource _disconnectOwner = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _anchorStopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal static readonly KeycloakVolumeIncarnation Stamp = new(1, 2, 3, 4, 5);
        private bool _volumeExists;
        private string _volumeInspection = SyntheticDockerVolumeInspection.Serialize(VolumeName, VolumeRoot);
        private int _nextId = 1;
        private string? _ownerId;
        private string? _anchorId;
        private Task? _heartbeatFixture;
        private Task? _tlsFixture;

        internal SyntheticDockerFixture(WorkflowScenario scenario, CancellationTokenSource lifetime, int keycloakPort,
            TcpListener? tlsListener)
        {
            _scenario = scenario;
            _lifetime = lifetime;
            _keycloakPort = keycloakPort;
            _tlsListener = tlsListener;
            _failSeed = scenario.Failure == WorkloadFailure.SeedNonzero || scenario.KeepsSeedRunning;
            _keepSeedRunning = scenario.KeepsSeedRunning;
            _referenceMissing = scenario.Failure == WorkloadFailure.MissingReference;
            _workerFails = scenario.Failure == WorkloadFailure.WorkerNonzero;
            _anchorStartUncertain = scenario.Failure == WorkloadFailure.AnchorStartAcknowledgement;
            _publicThemeAndSeeds = scenario.PublicThemeAndSeeds;
            _volumeExists = scenario.Storage is "uid1000" or "uid1000-empty" or "mixed";
            Docker = new SupervisedDocker(DockerEndpoint(), HandleCommandAsync);
        }

        internal SupervisedDocker Docker { get; }
        internal ConcurrentQueue<string[]> Commands { get; } = new();
        internal Dictionary<string, ContainerState> Containers { get; } = new(StringComparer.Ordinal);
        internal object ContainersLock { get; } = new();
        internal string? OwnerId => _ownerId;
        internal string? AnchorId => _anchorId;
        internal Task? HeartbeatFixture => _heartbeatFixture;
        internal Task? TlsFixture => _tlsFixture;
        internal Task AnchorStopped => _anchorStopped.Task;
        internal bool SeedWasRunningAtFence { get; private set; }
        internal bool ObservedWebStillStopping { get; private set; }

        internal void DisconnectOwner() => _disconnectOwner.SetResult();

        private Task<string> CreateVolume(string label)
        {
            const string prefix = "appsurface.volume-creator=";
            Assert.StartsWith(prefix, label);
            var creator = label[prefix.Length..];
            Assert.True(Guid.TryParseExact(creator, "N", out _));
            var inspection = JsonNode.Parse(_volumeInspection)!;
            inspection[0]!["Labels"] = new JsonObject { ["appsurface.volume-creator"] = creator };
            _volumeInspection = inspection.ToJsonString();
            _volumeExists = true;
            return Task.FromResult(VolumeName);
        }

        private Task<string> HandleCommandAsync(CancellationToken ct, string[] args)
        {
            ct.ThrowIfCancellationRequested();
            Commands.Enqueue(args);
            if (args[0] == "info") return Task.FromResult(AnchorStopped.IsCompleted && _scenario.InventoryDrift == "changed-daemon" ? "replacement-daemon" : DaemonId);
            if (args[0] == "volume")
            {
                if (_scenario.Storage is null) throw new InvalidOperationException("The disposable run must not use a named volume.");
                return args[1] switch
                {
                    "ls" => Task.FromResult(_volumeExists ? VolumeName : string.Empty),
                    "inspect" when _volumeExists && args[2] == VolumeName => Task.FromResult(_volumeInspection),
                    "create" when !_volumeExists && args is [_, _, "--label", var label, VolumeName] => CreateVolume(label),
                    _ => throw new InvalidOperationException("Unexpected synthetic volume command.")
                };
            }
            if (args[0] == "image" && args[1] == "inspect")
                return Task.FromResult(JsonSerializer.Serialize(new[] { new { Id = args[2] == _scenario.Brand?.Manifest ? args[2] : ImageId } }));
            if (args[0] == "create")
            {
                var runLabel = args.Single(value => value.StartsWith("appsurface.run=", StringComparison.Ordinal))["appsurface.run=".Length..];
                _ownerId ??= runLabel;
                if (_ownerId != runLabel || !Guid.TryParseExact(runLabel, "N", out _))
                    throw new InvalidOperationException("Synthetic run label mismatch.");
                var name = ValueAfter(args, "--name");
                var role = name[("appsurface-owned-" + _ownerId + "-").Length..];
                if (role.StartsWith("observe-", StringComparison.Ordinal)) role = "observation";
                var createArguments = args;
                if (role == "keycloak" && _scenario.OmittedServerCreateFlag is { } omittedFlag)
                {
                    var flagIndex = Array.IndexOf(args, omittedFlag);
                    if (flagIndex >= 0) createArguments = [.. args[..flagIndex], .. args[(flagIndex + 2)..]];
                }
                var id = (_nextId++).ToString("x64", System.Globalization.CultureInfo.InvariantCulture);
                var imageId = role == "keycloak" ? _scenario.Brand?.Manifest ?? ImageId : ImageId;
                var projection = SyntheticDockerCreateProjection.FromArguments(id, imageId, createArguments);
                var state = new ContainerState(role, projection, createArguments);
                lock (ContainersLock) Containers.Add(id, state);
                if (role == "anchor") _anchorId = id;
                return Task.FromResult(id);
            }
            if (args[0] == "start")
            {
                lock (ContainersLock)
                {
                    var container = Containers[args[1]];
                    var staysCreated = (_scenario.Failure, container.Role) is
                        (WorkloadFailure.WorkerStillCreated, "worker") or (WorkloadFailure.SeedStillCreated, "seed-workload");
                    if (container.Role is "anchor" or "keycloak" or "web-workload" || _keepSeedRunning && container.Role == "seed-workload")
                    {
                        container.Running = true;
                        container.Status = "running";
                    }
                    else if (!staysCreated)
                    {
                        container.ExitCode = (_failSeed && container.Role == "seed-workload")
                            || (_workerFails && container.Role == "worker") ? 17 : 0;
                        container.Status = "exited";
                    }
                }
                if (Containers[args[1]].Role == "anchor" && !_anchorStartUncertain)
                {
                    var anchor = Containers[args[1]];
                    var assemblyIndex = Array.IndexOf(anchor.CreateArguments, SupervisedKeycloakRunLayout.WorkerAssembly.ContainerPath);
                    Assert.True(assemblyIndex >= 0, "The anchor must launch the packaged worker.");
                    var fence = KeycloakOwnerFenceCommand.ParseArguments(anchor.CreateArguments.AsSpan(assemblyIndex + 1));
                    Assert.NotNull(fence);
                    Assert.Equal(_scenario.Confidential, fence.InputPath is not null);
                    var stateRoot = anchor.Mounts.Single(mount => mount.Destination == "/proof/state").Source;
                    var marker = TestPathUtils.PathUnder(stateRoot, _scenario.Confidential ? "client-reference.json.listening" : "owner-fence.listening");
                    if (_scenario.Confidential && !_referenceMissing)
                        File.WriteAllText(TestPathUtils.PathUnder(stateRoot, "client-reference.json"), "{}");
                    var disconnect = _scenario.Failure is WorkloadFailure.OwnerLossDuringWorkflow or WorkloadFailure.FenceFailureAfterStop
                        ? _disconnectOwner.Task : null;
                    _heartbeatFixture = ServeOwnerAsync(fence.Port, fence.OwnerId, marker, _lifetime.Token, disconnect);
                }
                if (_tlsListener is not null && Containers[args[1]].Role == "keycloak")
                {
                    var server = Containers[args[1]];
                    var publicRoot = server.Mounts.Single(mount => mount.Destination == "/proof/public").Source;
                    var privateRoot = server.Mounts.Single(mount => mount.Destination == "/proof/server").Source;
                    _tlsListener.Start();
                    _tlsFixture = ServeKeycloakTransportAsync(_tlsListener, publicRoot, privateRoot, _lifetime.Token);
                }
                return Task.FromResult(args[1]);
            }
            if (args[0] == "ps")
            {
                var filter = ValueAfter(args, "--filter");
                lock (ContainersLock)
                {
                    if (filter == "volume=" + VolumeName)
                        return Task.FromResult(string.Join('\n', Containers.Values
                            .Where(container => !container.Removed && container.Mounts.Any(mount => mount.Type == "volume" && mount.Source == VolumeName))
                            .Select(container => container.Id)));
                    var match = filter.StartsWith("name=^/", StringComparison.Ordinal)
                        ? Containers.Values.SingleOrDefault(container => !container.Removed && container.Name == filter[7..^1])
                        : filter.StartsWith("id=", StringComparison.Ordinal)
                            ? Containers.GetValueOrDefault(filter[3..]) is { Removed: false } byId ? byId : null
                            : throw new InvalidOperationException("Unexpected synthetic ps filter.");
                    return Task.FromResult(match?.Id ?? string.Empty);
                }
            }
            if (args[0] == "inspect")
            {
                lock (ContainersLock)
                {
                    var container = Containers[args[1]];
                    var snapshot = container.Projection.InspectJson(container.Running ? "running" : container.Status,
                        container.ExitCode, runningPid: 123, translateTheme: _publicThemeAndSeeds);
                    if (AnchorStopped.IsCompleted && _scenario.DelayedWebStop && container.Role == "web-workload" && container.Running)
                    {
                        ObservedWebStillStopping = true;
                        container.Running = false;
                        container.Status = "exited";
                    }
                    var target = _scenario.InventoryDrift is "nonloopback-port" or "missing-anchor-port" or "extra-anchor-port"
                        or "multiple-anchor-bindings" or "invalid-anchor-port-mapping" or "alternate-host-port"
                        or "anchor-network" or "anchor-pid-namespace" ? "anchor" : "web-workload";
                    return Task.FromResult(AnchorStopped.IsCompleted && _scenario.InventoryDrift is not null && container.Role == target
                        ? WithInventoryDrift(snapshot, _scenario.InventoryDrift)
                        : snapshot);
                }
            }
            if (args[0] == "wait")
            {
                lock (ContainersLock)
                {
                    var container = Containers[args[1]];
                    if (container.Role is not ("observation" or "initialize") || container.Status != "exited")
                        throw new InvalidOperationException("Only a stopped volume helper can be observed here.");
                    return Task.FromResult("0");
                }
            }
            if (args[0] == "logs")
            {
                lock (ContainersLock)
                {
                    var observer = Containers[args[1]];
                    if (observer.Role != "observation" || observer.Status != "exited")
                        throw new InvalidOperationException("The volume stamp must come from the stopped observer.");
                    if (!observer.CreateArguments.Contains("--appsurface-keycloak-volume-ownership", StringComparer.Ordinal))
                        return Task.FromResult(JsonSerializer.Serialize(Stamp));
                    var databaseUid = _scenario.Storage == "mixed"
                        ? uint.Parse(SupervisedKeycloakContainerProfile.UserId(), System.Globalization.CultureInfo.InvariantCulture)
                        : 1000u;
                    var database = _scenario.Storage == "uid1000-empty" ? null : new KeycloakWorkerDatabaseOwnership(databaseUid, 0);
                    return Task.FromResult(JsonSerializer.Serialize(new KeycloakWorkerVolumeOwnership(Stamp, 1000, 0, database)));
                }
            }
            if (args[0] == "stop")
            {
                if (_anchorId != args[^1]) throw new InvalidOperationException("Only the exact anchor may be fenced.");
                lock (ContainersLock)
                {
                    SeedWasRunningAtFence = Containers.Values.Any(container => container.Role == "seed-workload" && container.Running);
                    foreach (var container in Containers.Values.Where(container =>
                                 !(_scenario.DelayedWebStop && !ObservedWebStillStopping && container.Role == "web-workload")))
                    {
                        container.Running = false;
                        if (container.Status == "running") container.Status = "exited";
                    }
                    _anchorStopped.TrySetResult();
                }
                if (_scenario.Failure == WorkloadFailure.FenceFailureAfterStop)
                {
                    DisconnectOwner();
                    throw new IOException("The fixture loses the stop acknowledgement after the daemon stops the anchor.");
                }
                return Task.FromResult(args[^1]);
            }
            if (args[0] == "rm")
            {
                lock (ContainersLock)
                {
                    var container = Containers[args[1]];
                    if (container.Running) throw new InvalidOperationException("A running synthetic container cannot be removed.");
                    container.Removed = true;
                    return Task.FromResult(args[1]);
                }
            }
            throw new InvalidOperationException("Unexpected synthetic Docker command.");
        }
    }

    private static async Task ServeOwnerAsync(int port, string ownerId, string listeningMarker, CancellationToken cancellationToken,
        Task? disconnect = null)
    {
        await using var heartbeat = await KeycloakOwnerHeartbeat.AcceptAsync(port, ownerId, cancellationToken,
            () => File.WriteAllText(listeningMarker, "ready"));
        await heartbeat.AcknowledgeAsync(cancellationToken);
        if (disconnect is null) await heartbeat.WaitForLossAsync(cancellationToken);
        else await disconnect.WaitAsync(cancellationToken);
    }

    private static async Task ServeKeycloakTransportAsync(
        TcpListener listener, string publicRoot, string privateRoot, CancellationToken token)
    {
        using var certificate = X509Certificate2.CreateFromPemFile(
            TestPathUtils.PathUnder(publicRoot, "server.crt"), TestPathUtils.PathUnder(privateRoot, "server.key"));
        using var client = await listener.AcceptTcpClientAsync(token);
        await using var stream = new SslStream(client.GetStream());
        await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, token);
        using var reader = new StreamReader(stream, leaveOpen: true);
        Assert.Equal("GET /realms/master/.well-known/openid-configuration HTTP/1.1", await reader.ReadLineAsync(token));
        while (await reader.ReadLineAsync(token) is { Length: > 0 }) { }
        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), token);
    }

    private static string PhysicalTempRoot(string path) =>
        Directory.ResolveLinkTarget("/var", returnFinalTarget: true) is { } varDirectory
        && path.StartsWith("/var/", StringComparison.Ordinal)
            ? varDirectory.FullName + path["/var".Length..]
            : path;

    private static string DockerEndpoint()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return "unix://" + Path.GetFullPath(TestPathUtils.PathUnder(home, ".docker", "run", "docker.sock")).Replace('\\', '/');
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static string ValueAfter(string[] arguments, string flag) => arguments[Array.IndexOf(arguments, flag) + 1];

    private static string WithInventoryDrift(string snapshot, string drift)
    {
        var root = JsonNode.Parse(snapshot)!.AsArray();
        var container = root[0]!.AsObject();
        var config = container["Config"]!.AsObject();
        var host = container["HostConfig"]!.AsObject();
        var mount = container["Mounts"]![0]!.AsObject();
        switch (drift)
        {
            case "image": config["Image"] = "unexpected-image"; break;
            case "image-id": container["Image"] = "sha256:" + new string('c', 64); break;
            case "user": config["User"] = "0:0"; break;
            case "privileged": host["Privileged"] = true; break;
            case "restart": host["RestartPolicy"]!["Name"] = "always"; break;
            case "init": host["Init"] = true; break;
            case "writable-root": host["ReadonlyRootfs"] = false; break;
            case "pid-namespace": host["PidMode"] = "host"; break;
            case "network-namespace": host["NetworkMode"] = "host"; break;
            case "capabilities": host["CapAdd"] = new JsonArray(JsonValue.Create("CAP_CHOWN")); break;
            case "retained-capabilities": host["CapDrop"] = new JsonArray(); break;
            case "security-options": host["SecurityOpt"] = new JsonArray(); break;
            case "process-limit": host["PidsLimit"] = 0; break;
            case "memory-limit": host["Memory"] = 0; break;
            case "devices": host["Devices"] = new JsonArray(new JsonObject()); break;
            case "undeclared-mount": mount["Destination"] = "/unexpected"; break;
            case "missing-mount": container["Mounts"]!.AsArray().RemoveAt(0); break;
            case "mount-type": mount["Type"] = "volume"; break;
            case "writable-mount": mount["RW"] = true; break;
            case "changed-mount-source": mount["Source"] = "/unexpected"; break;
            case "unexpected-port": host["PortBindings"]!["1234/tcp"] = new JsonArray(); break;
            case "nonloopback-port":
                host["PortBindings"]!.AsObject().First().Value![0]!["HostIp"] = "0.0.0.0";
                break;
            case "missing-anchor-port": host["PortBindings"]!.AsObject().Clear(); break;
            case "extra-anchor-port": host["PortBindings"]!["1234/tcp"] = new JsonArray(); break;
            case "multiple-anchor-bindings":
                var binding = host["PortBindings"]!.AsObject().First().Value!.AsArray();
                binding.Add(binding[0]!.DeepClone());
                break;
            case "invalid-anchor-port-mapping": host["PortBindings"] = 17; break;
            case "alternate-host-port": host["PortBindings"]!.AsObject().First().Value![0]!["HostPort"] = "0"; break;
            case "anchor-network": host["NetworkMode"] = "host"; break;
            case "anchor-pid-namespace": host["PidMode"] = "host"; break;
            default: throw new InvalidOperationException("Unknown inventory drift.");
        }
        return root.ToJsonString();
    }

    private sealed class ContainerState(string role, SyntheticDockerCreateProjection projection, string[] createArguments)
    {
        public string Id => Projection.Id;
        public string Name => Projection.Name;
        public string Role { get; } = role;
        public string Image => Projection.Image;
        public string User => Projection.User;
        public SyntheticDockerCreateProjection.MountProjection[] Mounts => Projection.Mounts;
        public SyntheticDockerCreateProjection Projection { get; } = projection;
        public string[] CreateArguments { get; } = createArguments;
        public bool Running { get; set; }
        public bool Removed { get; set; }
        public string Status { get; set; } = "created";
        public int ExitCode { get; set; }
    }


    private sealed class TransportReadinessHandler(bool transientFailure, bool unavailable) : HttpMessageHandler
    {
        private int _calls;

        internal int Calls => _calls;
        internal Action? BeforeResponse { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            BeforeResponse?.Invoke();
            var observedAttempt = Interlocked.Increment(ref _calls);
            if (transientFailure && observedAttempt == 1)
                throw new HttpRequestException("Synthetic listener startup.");
            var status = unavailable || transientFailure && observedAttempt == 2 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK;
            return Task.FromResult(new HttpResponseMessage(status));
        }
    }

    private sealed class RuntimeLifetime(bool failStop, bool failDispose) : IHostLifetime, IDisposable
    {
        private readonly TaskCompletionSource _disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Task Disposed => _disposed.Task;
        public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => failStop
            ? Task.FromException(new IOException("Fixture host stop failed.")) : Task.CompletedTask;
        public void Dispose()
        {
            _disposed.TrySetResult();
            if (failDispose) throw new IOException("Fixture host disposal failed.");
        }
    }
}
