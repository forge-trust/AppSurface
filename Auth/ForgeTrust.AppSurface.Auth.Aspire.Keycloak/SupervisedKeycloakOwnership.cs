using System.Text.Json;
using ForgeTrust.AppSurface.Auth.Keycloak;
using static ForgeTrust.AppSurface.Auth.Aspire.Keycloak.SupervisedKeycloakRunLayout;

namespace ForgeTrust.AppSurface.Auth.Aspire.Keycloak;

/// <summary>Tracks durable launch intent and verifies the stopped state of one owner under its native lease.</summary>
/// <remarks>The caller holds the lease. Recovery supplies a recorded owner and uses the same inventory and
/// volume observations independently of Aspire graph resources or credentials.</remarks>
internal sealed class SupervisedKeycloakOwnership(
    SupervisedDocker docker, string runtimeImage, SupervisedVolumeLease lease,
    SupervisedKeycloakOwnership.ActiveRecord active,
    Func<string, CancellationToken, Task>? observe = null)
{
    // Persisted schema-3 role values. Helper name suffixes differ from their logical roles.
    internal const string AnchorRole = "anchor";
    internal const string ServerRole = "keycloak";
    internal const string WorkerRole = "worker";
    internal const string VolumeObservationRole = "observation";
    internal const string VolumeInitializationRole = "initialization";
    private const string InitializationNameSuffix = "initialize";
    private const string ObservationNamePrefix = "observe-";
    // Fencing can use the acknowledged anchor identity before its marker write completes.
    private OwnedContainer? _pendingAnchor;

    /// <summary>Returns whether a workload name would overlap an infrastructure role or its Docker name suffix.</summary>
    internal static bool IsReservedWorkloadName(string name) =>
        name is AnchorRole or ServerRole or WorkerRole or VolumeObservationRole or VolumeInitializationRole or InitializationNameSuffix
        || (name.StartsWith(ObservationNamePrefix, StringComparison.Ordinal)
            && Guid.TryParseExact(name.AsSpan(ObservationNamePrefix.Length), "N", out _));

    /// <summary>Gets the supplied baseline or the latest successfully persisted ownership snapshot.</summary>
    internal ActiveRecord Active { get; private set; } = active;

    /// <summary>Creates the initial owner reservation before staging or creating workloads.</summary>
    /// <exception cref="QualifiedOwnershipFailure">The lease cannot create a new marker, including when one already exists.</exception>
    internal void Reserve() => lease.WriteNewActive(JsonSerializer.SerializeToUtf8Bytes(Active));

    /// <summary>Records the verified physical volume identity on the latest ownership snapshot.</summary>
    internal void RecordVolumeIdentity(VolumeIdentity volume) => ReplaceMarker(Active with { Volume = volume });

    /// <summary>Records that the owned runtime and its inputs have been staged.</summary>
    internal void MarkStagingComplete() => ReplaceMarker(Active with { StagingComplete = true });

    /// <summary>Records the owner fence after the anchor acknowledges the connection.</summary>
    internal void MarkOwnerFenceEstablished() => ReplaceMarker(Active with { OwnerFenceEstablished = true });

    private void ReplaceMarker(ActiveRecord owner)
    {
        lease.ReplaceActive(JsonSerializer.SerializeToUtf8Bytes(owner));
        Active = owner;
    }

    /// <summary>Starts the runtime anchor with exclusive ownership of the published loopback ports.</summary>
    /// <param name="mounts">The anchor's worker, state, and optional confidential input mounts.</param>
    /// <param name="ports">The Keycloak, web, and owner-heartbeat ports published by the anchor.</param>
    /// <param name="arguments">The owner-fence command and arguments.</param>
    /// <param name="privateValues">Resolved values that must stay out of Docker arguments.</param>
    /// <param name="ct">Cancellation for the recorded launch.</param>
    internal Task<OwnedContainer> StartAnchorAsync(
        IReadOnlyList<OwnedMount> mounts, int[] ports, IReadOnlyList<string> arguments,
        IReadOnlyList<string> privateValues, CancellationToken ct) =>
        StartContainerAsync(new(AnchorRole, runtimeImage, mounts.ToArray()) { Ports = ports },
            arguments, ct, privateValues: privateValues);

    /// <summary>Starts the Keycloak server in the anchor namespace with the qualified server identity.</summary>
    /// <param name="anchorId">The acknowledged anchor container ID.</param>
    /// <param name="image">The selected pinned Keycloak image.</param>
    /// <param name="mounts">The server's bootstrap, public, and optional volume or theme mounts.</param>
    /// <param name="arguments">The Keycloak command and arguments.</param>
    /// <param name="historicalServerUser">Selects the historical UID only when the volume and pinned image qualify.</param>
    /// <param name="privateValues">Resolved values that must stay out of Docker arguments.</param>
    /// <param name="ct">Cancellation for the recorded launch.</param>
    internal Task<OwnedContainer> StartServerAsync(
        string anchorId, string image, IReadOnlyList<OwnedMount> mounts, IReadOnlyList<string> arguments,
        bool historicalServerUser, IReadOnlyList<string> privateValues, CancellationToken ct) =>
        StartContainerAsync(new(ServerRole, image, mounts.ToArray())
        {
            AnchorId = anchorId,
            HistoricalServerUser = historicalServerUser
        }, arguments, ct, privateValues: privateValues);

    /// <summary>Starts the realm worker or a registered consumer in the anchor namespace.</summary>
    /// <remarks>Members use the pinned runtime image and the ordinary runtime user.</remarks>
    /// <param name="anchorId">The acknowledged anchor container ID.</param>
    /// <param name="role">The realm worker role or a validated consumer workload name.</param>
    /// <param name="mounts">The mounts assigned to the worker or consumer.</param>
    /// <param name="arguments">The managed entry point and arguments.</param>
    /// <param name="privateValues">Resolved values that must stay out of Docker arguments and environment.</param>
    /// <param name="ct">Cancellation for the recorded launch.</param>
    /// <param name="environment">Optional registered public workload environment values.</param>
    internal Task<OwnedContainer> StartMemberAsync(
        string anchorId, string role, IReadOnlyList<OwnedMount> mounts, IReadOnlyList<string> arguments,
        IReadOnlyList<string> privateValues, CancellationToken ct, IReadOnlyDictionary<string, string>? environment = null)
    {
        if (role is AnchorRole or ServerRole or VolumeObservationRole or VolumeInitializationRole)
            throw UnverifiedInventory();
        return StartContainerAsync(new(role, runtimeImage, mounts.ToArray()) { AnchorId = anchorId },
            arguments, ct, environment, privateValues);
    }

    private Task<OwnedContainer> StartIsolatedVolumeHelperAsync(
        string role, OwnedMount volumeMount, IReadOnlyList<string> arguments, CancellationToken ct) =>
        StartContainerAsync(new(role, runtimeImage, [WorkerMount(), volumeMount]),
            [WorkerAssembly.ContainerPath, .. arguments], ct);

    /// <summary>The launch topology used to create an intent. The durable schema is defined by <see cref="OwnedContainer"/>.</summary>
    private sealed record ContainerLaunch(string Role, string Image, OwnedMount[] Mounts)
    {
        internal int[] Ports { get; init; } = [];
        internal string? AnchorId { get; init; }
        internal bool HistoricalServerUser { get; init; }
    }

    /// <summary>Creates and starts a container after persisting intent and verifying the created profile.</summary>
    private async Task<OwnedContainer> StartContainerAsync(
        ContainerLaunch launch, IReadOnlyList<string> arguments, CancellationToken ct,
        IReadOnlyDictionary<string, string>? environment = null, IReadOnlyList<string>? privateValues = null)
    {
        var imageId = await docker.ImageIdAsync(launch.Image, ct);
        var role = launch.Role;
        var isAnchor = role == AnchorRole;
        var suffix = role switch
        {
            VolumeInitializationRole => InitializationNameSuffix,
            VolumeObservationRole => ObservationNamePrefix + Guid.NewGuid().ToString("N"),
            _ => role
        };
        var name = "appsurface-owned-" + Active.OwnerId + "-" + suffix;
        var (init, server, _) = SupervisedKeycloakContainerProfile.GetRoleSettings(role);
        var intent = new OwnedContainer(role, name, null, launch.Image, imageId, launch.AnchorId,
            init, server, launch.Mounts, launch.Ports)
        {
            HistoricalServerUser = launch.HistoricalServerUser
        };
        var profile = new SupervisedKeycloakContainerProfile(intent);
        if (!profile.HasValidRole) throw UnverifiedInventory();
        var owner = Active;
        var intentIndex = owner.Containers.Length;
        ReplaceMarker(owner with { Containers = [.. owner.Containers, intent] });
        await ObserveWorkloadAsync(profile, role + "-intent", ct);
        if (privateValues is not null
            && SupervisedKeycloakCredentialGuard.ContainsResolvedSecret(privateValues, arguments, environment))
            throw UnverifiedInventory();

        var command = profile.CreateArguments(Active.OwnerId, Active.VolumeName is null, arguments, environment);
        var id = await LaunchMutationAsync(isAnchor ? "anchor-create-ack" : null, ct, command,
            anchorIntent: isAnchor ? intent : null);
        await ObserveWorkloadAsync(profile, role + "-created-unrecorded", ct);
        var container = intent with { Id = id };
        owner = Active;
        var containers = owner.Containers.ToArray();
        if (intentIndex >= containers.Length || containers[intentIndex] != intent)
            throw UnverifiedInventory();
        containers[intentIndex] = container;
        ReplaceMarker(owner with { Containers = containers });
        if (isAnchor) Volatile.Write(ref _pendingAnchor, null);
        await ObserveWorkloadAsync(profile, role + "-created", ct);
        if (await VerifyContainerAsync(Active, container, ct) is null) throw UnverifiedInventory();
        await ObserveWorkloadAsync(profile, role + "-before-start", ct);
        await LaunchMutationAsync(isAnchor ? "anchor-start-ack" : null, ct, ["start", id]);
        await ObserveWorkloadAsync(profile, role + "-started", ct);
        return container;
    }

    private Task ObserveWorkloadAsync(SupervisedKeycloakContainerProfile profile, string phase, CancellationToken ct) =>
        profile.VolumeHelper ? Task.CompletedTask : observe?.Invoke(phase, ct) ?? Task.CompletedTask;

    // Qualify locally first. After dispatch becomes possible, only an acknowledgement clears the uncertainty.
    private async Task<string> LaunchMutationAsync(
        string? acknowledgement, CancellationToken ct, string[] arguments, OwnedContainer? anchorIntent = null)
    {
        ct.ThrowIfCancellationRequested();
        docker.ValidateCommandArguments(arguments);
        ReplaceMarker(Active with { LaunchUncertain = true });
        var result = await docker.RunAsync(ct, arguments);
        if (anchorIntent is not null) Volatile.Write(ref _pendingAnchor, anchorIntent with { Id = result });
        if (acknowledgement is not null && observe is not null)
            await observe(acknowledgement, ct);
        ReplaceMarker(Active with { LaunchUncertain = false });
        return result;
    }

    /// <summary>Requests a bounded stop only on the verified anchor for this owner.</summary>
    internal async Task FenceAsync(CancellationToken ct)
    {
        // Read the pending acknowledgement first. Clearing it publishes the committed snapshot.
        var anchor = Volatile.Read(ref _pendingAnchor);
        var owner = Active;
        anchor ??= owner.Containers.FirstOrDefault(container => container.Role == AnchorRole);
        if (anchor is null) return;
        var actual = await VerifyContainerAsync(owner, anchor, ct);
        if (actual?.Running == true) await docker.RunAsync(ct, "stop", "--time", "1", actual.Id);
    }

    /// <summary>Initializes a newly reserved empty volume. The caller owns the creation and has excluded attachments.</summary>
    internal async Task InitializeNewVolumeAsync(string volume, CancellationToken ct)
    {
        var container = await StartIsolatedVolumeHelperAsync(VolumeInitializationRole,
            new(volume, KeycloakVolumeIncarnation.VolumeRoot, Writable: true, Volume: true),
            [KeycloakWorkerProtocol.InitializeVolume, SupervisedKeycloakContainerProfile.UserId()], ct);
        var id = container.Id!;
        if (await docker.RunAsync(ct, "wait", id) != "0") throw UnverifiedInventory();
        if (!await RemoveVerifiedStoppedContainerAsync(Active, container, ct, requireSuccessfulExit: true))
            throw UnverifiedInventory();
        RetireVolumeHelper(container, ct);
    }

    /// <summary>Checks the exact daemon, owner, and recorded container profile.</summary>
    /// <returns>The verified snapshot, or null when the owned container is conclusively absent.</returns>
    /// <remarks>Callers that require a stopped workload use
    /// <see cref="SupervisedContainerState.RequireStoppedState"/> on the returned state after profile verification.</remarks>
    private async Task<SupervisedContainerState?> VerifyContainerAsync(ActiveRecord owner, OwnedContainer expected, CancellationToken ct)
    {
        if (await docker.DaemonAsync(ct) != owner.DaemonId) throw UnverifiedInventory();
        var observed = await docker.ContainerInventoryAsync(expected.Name, expected.Id, owner.OwnerId, ct);
        if (observed is null) return null;
        if (!new SupervisedKeycloakContainerProfile(expected).Matches(observed.Profile)) throw UnverifiedInventory();
        return observed.State;
    }

    /// <summary>Verifies all recorded workloads are stopped and any persistent volume still has its original identity.</summary>
    /// <remarks>An anchor acknowledgement awaiting persistence can be used for fencing only.</remarks>
    internal Task VerifyStoppedAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _pendingAnchor) is not null) throw UnverifiedInventory();
        return VerifyStoppedCoreAsync(ObserveVolumeIdentityAsync, ct);
    }

    /// <summary>Verifies stopped ownership for guarded recovery, restoring the exact original marker after observer removal.</summary>
    /// <remarks>The observer's intent remains recorded if its stop or removal cannot be confirmed.</remarks>
    /// <param name="originalMarker">The exact marker bytes read under the held lease before observing the volume.</param>
    /// <param name="ct">Cancellation for the original recovery deadline.</param>
    internal Task VerifyStoppedForRecoveryAsync(byte[] originalMarker, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(originalMarker);
        return VerifyStoppedCoreAsync(ObserveAndRestoreMarkerAsync, ct);

        async Task<VolumeIdentity> ObserveAndRestoreMarkerAsync(SupervisedVolume volume, CancellationToken stop)
        {
            var original = Active;
            var (identity, _, _) = await ReadVolumeIncarnationAsync(volume, stop);
            lease.ReplaceActive(originalMarker);
            Active = original;
            return identity;
        }
    }

    /// <summary>Checks stopped workloads, then verifies the volume identity and attachment census.</summary>
    /// <param name="observeIdentity">Observes the volume and completes the caller's marker update after verified removal.</param>
    /// <param name="ct">Cancellation token for the original verification deadline.</param>
    private async Task VerifyStoppedCoreAsync(
        Func<SupervisedVolume, CancellationToken, Task<VolumeIdentity>> observeIdentity, CancellationToken ct)
    {
        var owner = Active;
        foreach (var container in owner.Containers)
        {
            while (true)
            {
                var observed = await VerifyContainerAsync(owner, container, ct);
                if (observed is null) break;
                if (!observed.Running) { observed.RequireStoppedState(); break; }
                await Task.Delay(30, ct);
            }
        }
        if (owner.VolumeName is not null)
        {
            var current = await docker.VolumeAsync(owner.VolumeName, ct) ?? throw new QualifiedOwnershipFailure("VolumeMissing");
            if (owner.Volume is null || await observeIdentity(current, ct) != owner.Volume)
                throw new QualifiedOwnershipFailure("VolumeChanged");
            var allowed = owner.Containers.Where(c => SupervisedKeycloakContainerProfile.GetRoleSettings(c.Role).Server)
                .Select(c => c.Id).ToHashSet();
            if ((await docker.AttachmentsAsync(owner.VolumeName, ct)).Any(id => !allowed.Contains(id))) throw UnverifiedInventory();
        }
    }

    /// <summary>Removes only exact owned containers after reverifying stopped state, in reverse launch order.</summary>
    internal async Task RemoveStoppedAsync(CancellationToken ct)
    {
        var owner = Active;
        foreach (var container in owner.Containers.Reverse())
            await RemoveVerifiedStoppedContainerAsync(owner, container, ct);
    }

    /// <summary>Removes a verified stopped container by its observed identifier.</summary>
    /// <remarks>Completed volume helpers require a confirmed zero exit. General cleanup also admits created containers.</remarks>
    /// <returns>True after acknowledged removal, or false when the container is conclusively absent.</returns>
    private async Task<bool> RemoveVerifiedStoppedContainerAsync(
        ActiveRecord owner, OwnedContainer container, CancellationToken ct, bool requireSuccessfulExit = false)
    {
        var observed = await VerifyContainerAsync(owner, container, ct);
        if (observed is null) return false;
        if (requireSuccessfulExit)
        {
            if (observed.GetStoppedExitCode() != 0) throw UnverifiedInventory();
        }
        else observed.RequireStoppedState();
        await docker.RunAsync(ct, "rm", observed.Id);
        return true;
    }

    /// <summary>Reads the physical volume identity and retires the verified read-only observer.</summary>
    /// <param name="volume">The qualified Docker volume to observe.</param>
    /// <param name="ct">Cancellation token for the observation and helper removal.</param>
    internal async Task<VolumeIdentity> ObserveVolumeIdentityAsync(SupervisedVolume volume, CancellationToken ct)
    {
        var (identity, _, observer) = await ReadVolumeIncarnationAsync(volume, ct);
        RetireVolumeHelper(observer, ct);
        return identity;
    }

    private Task<(VolumeIdentity Identity, KeycloakVolumeIncarnation Observation, OwnedContainer RemovedObserver)>
        ReadVolumeIncarnationAsync(SupervisedVolume volume, CancellationToken ct) =>
        ReadVolumeAndRemoveObserverAsync<KeycloakVolumeIncarnation>(
            volume, KeycloakWorkerProtocol.VolumeIncarnation, static incarnation => incarnation, ct);

    /// <summary>Reads the physical volume identity and root and pinned H2 database owners with a read-only observer.</summary>
    internal async Task<(VolumeIdentity Identity, KeycloakWorkerVolumeOwnership Owner)> ObserveVolumeOwnershipAsync(
        SupervisedVolume volume, CancellationToken ct)
    {
        var (identity, owner, observer) = await ReadVolumeAndRemoveObserverAsync<KeycloakWorkerVolumeOwnership>(
            volume, KeycloakWorkerProtocol.VolumeOwnership, static ownership => ownership.Incarnation, ct);
        RetireVolumeHelper(observer, ct);
        return (identity, owner);
    }

    /// <summary>Reads volume metadata and removes the observer only after verifying its successful exit.</summary>
    /// <remarks>The caller updates the active marker after removal is acknowledged.</remarks>
    private async Task<(VolumeIdentity Identity, T Observation, OwnedContainer RemovedObserver)> ReadVolumeAndRemoveObserverAsync<T>(
        SupervisedVolume volume, string command, Func<T, KeycloakVolumeIncarnation?> getIncarnation,
        CancellationToken ct) where T : class
    {
        var observer = await StartIsolatedVolumeHelperAsync(VolumeObservationRole,
            new(volume.Mountpoint, KeycloakVolumeIncarnation.VolumeRoot, Writable: false, Volume: false), [command], ct);
        var id = observer.Id!;
        if (await docker.RunAsync(ct, "wait", id) != "0") throw UnverifiedInventory();
        var text = await docker.RunAsync(ct, "logs", id);
        var observation = JsonSerializer.Deserialize<T>(text) ?? throw UnverifiedInventory();
        var stamp = getIncarnation(observation) ?? throw UnverifiedInventory();
        if (await docker.VolumeAsync(volume.Name, ct) != volume) throw UnverifiedInventory();
        if (!await RemoveVerifiedStoppedContainerAsync(Active, observer, ct, requireSuccessfulExit: true))
            throw UnverifiedInventory();

        return (new(volume.Name, volume.CreatedAt, volume.Mountpoint, stamp), observation, observer);
    }

    /// <summary>Removes exactly one acknowledged volume helper from the durable cleanup inventory.</summary>
    private void RetireVolumeHelper(OwnedContainer helper, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var owner = Active;
        ReplaceMarker(owner with
        {
            Containers = owner.Containers.Where(container => container.Id != helper.Id || container.Name != helper.Name).ToArray()
        });
    }

    private OwnedMount WorkerMount() =>
        new(Worker.HostPath(Active.RunRoot), Worker.ContainerDirectory, Writable: false, Volume: false);

    private static QualifiedOwnershipFailure UnverifiedInventory() => new("StoppedInventoryUnverified");

    // These record members and their JSON names are the durable schema-3 contract.
    internal sealed record OwnedMount(string Source, string Target, bool Writable, bool Volume);
    internal sealed record OwnedContainer(string Role, string Name, string? Id, string Image, string ImageId, string? AnchorId, bool Init, bool Server, OwnedMount[] Mounts, int[] Ports)
    {
        public bool HistoricalServerUser { get; init; }
    }
    internal sealed record VolumeIdentity(string Name, string CreatedAt, string Mountpoint, KeycloakVolumeIncarnation Root);
    internal sealed record ActiveRecord(
        int Schema, string OwnerId, string DaemonId, string? VolumeName, VolumeIdentity? Volume,
        string RunRoot, QualifiedOwnedProcess OwnerProcess, OwnedContainer[] Containers,
        bool StagingComplete, bool OwnerFenceEstablished, bool LaunchUncertain)
    {
        /// <summary>The durable marker schema written at reservation and accepted by recovery.</summary>
        internal const int SchemaVersion = 3;

        /// <summary>The persisted role for the Aspire host process that owns the lease.</summary>
        internal const string AppHostRole = "apphost";

        private static readonly JsonSerializerOptions RecoveryMarkerJson = new()
        {
            RespectRequiredConstructorParameters = true,
            AllowDuplicateProperties = false
        };

        /// <summary>Reads an active marker for recovery with explicit values for all required schema fields.</summary>
        /// <exception cref="JsonException">The marker JSON is malformed, omits a required field, or repeats a property.</exception>
        internal static ActiveRecord? ReadForRecovery(ReadOnlySpan<byte> marker) =>
            JsonSerializer.Deserialize<ActiveRecord>(marker, RecoveryMarkerJson);

        /// <summary>Checks the persisted prerequisites for attempting guarded recovery.</summary>
        /// <remarks>The caller binds the record to the recovery request and verifies the live owner inventory.</remarks>
        internal bool IsEligibleForRecovery() =>
            Schema == SchemaVersion && !LaunchUncertain && Volume is not null && StagingComplete
            && OwnerProcess is { Role: AppHostRole, Pid: > 1, StartTimeUtcTicks: > 0 }
            && Containers is not null
            && Containers.All(container => container is { Mounts: not null, Ports: not null }
                && new SupervisedKeycloakContainerProfile(container).HasValidRole
                && (container.Role != AnchorRole || OwnerFenceEstablished));

        /// <summary>Creates the initial marker before the run stages files or launches workloads.</summary>
        internal static ActiveRecord CreateReservation(
            string ownerId, string daemonId, string? volumeName, string runRoot, int processId, long processStartTimeUtcTicks) =>
            new(
                Schema: SchemaVersion,
                OwnerId: ownerId,
                DaemonId: daemonId,
                VolumeName: volumeName,
                Volume: null,
                RunRoot: runRoot,
                OwnerProcess: new(AppHostRole, processId, processStartTimeUtcTicks),
                Containers: [],
                StagingComplete: false,
                OwnerFenceEstablished: false,
                LaunchUncertain: false);
    }
}
