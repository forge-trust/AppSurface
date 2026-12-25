using System.Text.Json;
using ForgeTrust.AppSurface.Auth.Keycloak;
using static ForgeTrust.AppSurface.Auth.Aspire.Keycloak.AppSurfaceKeycloakDiagnosticCodes;
using static ForgeTrust.AppSurface.Auth.Aspire.Keycloak.AppSurfaceKeycloakException;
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

    /// <summary>Classifies the role stored in an ownership marker or assigned to a workload.</summary>
    internal static ContainerRole ClassifyRole(string role) => role switch
    {
        AnchorRole => ContainerRole.Anchor,
        ServerRole => ContainerRole.Server,
        WorkerRole => ContainerRole.Worker,
        VolumeObservationRole => ContainerRole.VolumeObservation,
        VolumeInitializationRole => ContainerRole.VolumeInitialization,
        _ => ContainerRole.Workload
    };

    /// <summary>Distinguishes infrastructure roles from user-named workloads without changing persisted role names.</summary>
    internal enum ContainerRole { Anchor, Server, Worker, VolumeObservation, VolumeInitialization, Workload }

    /// <summary>Returns whether a workload name would overlap an infrastructure role or its Docker name suffix.</summary>
    internal static bool IsReservedWorkloadName(string name) =>
        ClassifyRole(name) != ContainerRole.Workload || name == InitializationNameSuffix
        || (name.StartsWith(ObservationNamePrefix, StringComparison.Ordinal)
            && Guid.TryParseExact(name.AsSpan(ObservationNamePrefix.Length), "N", out _));

    /// <summary>Gets the supplied baseline or the latest successfully persisted ownership snapshot.</summary>
    internal ActiveRecord Active { get; private set; } = active;

    /// <summary>Creates the initial owner reservation before staging or creating workloads.</summary>
    /// <exception cref="QualifiedOwnershipFailure">The lease cannot create a new marker, including when one already exists.</exception>
    internal void Reserve() => lease.WriteNewActive(JsonSerializer.SerializeToUtf8Bytes(Active));

    /// <summary>Records staged inputs and any qualified database identity before DCP can launch.</summary>
    internal void MarkStagingComplete(SupervisedVolume? postgres) => ReplaceMarker(Active with
    {
        StagingComplete = true,
        Schema = postgres is null ? Active.Schema : ActiveRecord.PostgresSchemaVersion,
        Postgres = postgres
    });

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
    internal Task<StartedContainer> StartAnchorAsync(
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
    /// <param name="brandedImage">Optional inspected server binding. Its public links use the same secret guard as workloads.</param>
    /// <param name="ct">Cancellation for the recorded launch.</param>
    internal Task<StartedContainer> StartServerAsync(
        string anchorId, string image, IReadOnlyList<OwnedMount> mounts, IReadOnlyList<string> arguments,
        bool historicalServerUser, IReadOnlyList<string> privateValues,
        SupervisedKeycloakBrandedImage? brandedImage, CancellationToken ct) =>
        StartContainerAsync(new(ServerRole, image, mounts.ToArray())
        {
            AnchorId = anchorId,
            HistoricalServerUser = historicalServerUser,
            BrandedImage = brandedImage
        }, arguments, ct, brandedImage?.Environment, privateValues);

    /// <summary>Starts the realm worker or a registered consumer in the anchor namespace.</summary>
    /// <remarks>Members use the pinned runtime image and the ordinary runtime user.</remarks>
    /// <param name="anchorId">The acknowledged anchor container ID.</param>
    /// <param name="role">The realm worker role or a validated consumer workload name.</param>
    /// <param name="mounts">The mounts assigned to the worker or consumer.</param>
    /// <param name="arguments">The managed entry point and arguments.</param>
    /// <param name="privateValues">Resolved values that must stay out of Docker arguments and environment.</param>
    /// <param name="ct">Cancellation for the recorded launch.</param>
    /// <param name="environment">Optional registered public workload environment values.</param>
    internal Task<StartedContainer> StartMemberAsync(
        string anchorId, string role, IReadOnlyList<OwnedMount> mounts, IReadOnlyList<string> arguments,
        IReadOnlyList<string> privateValues, CancellationToken ct, IReadOnlyDictionary<string, string>? environment = null)
    {
        if (ClassifyRole(role) is not (ContainerRole.Worker or ContainerRole.Workload))
            throw UnverifiedInventory();
        return StartContainerAsync(new(role, runtimeImage, mounts.ToArray()) { AnchorId = anchorId },
            arguments, ct, environment, privateValues);
    }

    private Task<StartedContainer> StartIsolatedVolumeHelperAsync(
        string role, OwnedMount volumeMount, IReadOnlyList<string> arguments, CancellationToken ct) =>
        StartContainerAsync(new(role, runtimeImage, [WorkerMount(), volumeMount]),
            [WorkerAssembly.ContainerPath, .. arguments], ct);

    /// <summary>The launch topology used to create an intent. The durable schema is defined by <see cref="OwnedContainer"/>.</summary>
    private sealed record ContainerLaunch(string Role, string Image, OwnedMount[] Mounts)
    {
        internal int[] Ports { get; init; } = [];
        internal string? AnchorId { get; init; }
        internal bool HistoricalServerUser { get; init; }
        internal SupervisedKeycloakBrandedImage? BrandedImage { get; init; }
    }

    /// <summary>Creates and starts a container after persisting intent and verifying the created profile.</summary>
    private async Task<StartedContainer> StartContainerAsync(
        ContainerLaunch launch, IReadOnlyList<string> arguments, CancellationToken ct,
        IReadOnlyDictionary<string, string>? environment = null, IReadOnlyList<string>? privateValues = null)
    {
        var imageId = await docker.ImageIdAsync(launch.Image, ct);
        launch.BrandedImage?.VerifyLocalId(imageId);
        var role = launch.Role;
        var kind = ClassifyRole(role);
        var isAnchor = kind == ContainerRole.Anchor;
        var suffix = kind switch
        {
            ContainerRole.VolumeInitialization => InitializationNameSuffix,
            ContainerRole.VolumeObservation => ObservationNamePrefix + Guid.NewGuid().ToString("N"),
            _ => role
        };
        var name = "appsurface-owned-" + Active.OwnerId + "-" + suffix;
        var (init, server, _) = SupervisedKeycloakContainerProfile.GetRoleSettings(kind);
        var intent = new OwnedContainer(role, name, null, launch.Image, imageId, launch.AnchorId,
            init, server, launch.Mounts, launch.Ports)
        {
            HistoricalServerUser = launch.HistoricalServerUser,
            BrandedLaunchDigest = launch.BrandedImage?.ExpectedLaunchDigest
        };
        var profile = new SupervisedKeycloakContainerProfile(intent);
        if (!profile.HasValidRole) throw UnverifiedInventory();
        var owner = Active;
        var intentIndex = owner.Containers.Length;
        ReplaceMarker(owner with
        {
            Schema = launch.BrandedImage is null || owner.Postgres is not null ? owner.Schema : ActiveRecord.BrandedSchemaVersion,
            Containers = [.. owner.Containers, intent]
        });
        await ObserveWorkloadAsync(profile, role + "-intent", ct);
        var publicArguments = launch.BrandedImage is { } branded ? arguments.Append(branded.Entrypoint) : arguments;
        if (privateValues is not null
            && SupervisedKeycloakCredentialGuard.ContainsResolvedSecret(privateValues, publicArguments, environment))
            throw UnverifiedInventory();

        var command = profile.CreateArguments(Active.OwnerId, Active.VolumeName is null, arguments, environment, launch.BrandedImage);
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
        return new(container);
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

    /// <summary>Qualifies the reserved persistent volume and records its physical identity before any initialization.</summary>
    /// <remarks>Call after reserving the owner and staging the worker payload for the volume helpers.</remarks>
    /// <param name="existing">The volume observed under the lease, or null when creation is permitted.</param>
    /// <param name="inspectHistoricalOwnership">Whether the selected Keycloak image qualifies for reading historical data ownership.</param>
    /// <param name="ct">Cancellation for volume preparation and helper operations.</param>
    /// <returns>The historical ownership observation for a qualified existing volume, or null when only identity was needed.</returns>
    /// <exception cref="AppSurfaceKeycloakException">The volume is unqualified, attached, or unavailable after creation.</exception>
    internal async Task<KeycloakWorkerVolumeOwnership?> PreparePersistentVolumeAsync(
        SupervisedVolume? existing, bool inspectHistoricalOwnership, CancellationToken ct)
    {
        var volume = Active.VolumeName ?? throw ForSupervisedExecution(OwnershipUnavailable);
        var created = existing is null;
        if (existing is null)
        {
            // Docker may return a same-named volume created by someone else after preflight.
            await docker.RunAsync(ct, "volume", "create", "--label", SupervisedDocker.VolumeCreatorLabel + "=" + Active.OwnerId, volume);
            existing = await docker.VolumeAsync(volume, Active.OwnerId, ct) ?? throw ForSupervisedExecution(OwnershipUnavailable);
        }

        if ((await docker.AttachmentsAsync(volume, ct)).Length != 0) throw ForSupervisedExecution(OwnershipUnavailable);

        VolumeIdentity identity;
        KeycloakWorkerVolumeOwnership? volumeOwnership = null;
        if (!created && inspectHistoricalOwnership)
            (identity, volumeOwnership) = await ObserveVolumeOwnershipAsync(existing, ct);
        else
            identity = await ObserveVolumeIdentityAsync(existing, ct);

        if (created && await docker.VolumeAsync(volume, Active.OwnerId, ct) != existing)
            throw UnverifiedInventory();
        ReplaceMarker(Active with { Volume = identity });
        if (created) await InitializeNewVolumeAsync(identity, ct);
        return volumeOwnership;
    }

    /// <summary>Initializes the new empty volume only if the worker sees the recorded physical root.</summary>
    /// <param name="volume">The volume identity recorded by the read-only observer under the lease.</param>
    /// <param name="ct">Cancellation for initializer launch, completion, and removal.</param>
    private async Task InitializeNewVolumeAsync(VolumeIdentity volume, CancellationToken ct)
    {
        var container = await StartIsolatedVolumeHelperAsync(VolumeInitializationRole,
            new(volume.Name, KeycloakVolumeIncarnation.VolumeRoot, Writable: true, Volume: true),
            [KeycloakWorkerProtocol.InitializeVolume, SupervisedKeycloakContainerProfile.UserId(),
                JsonSerializer.Serialize(volume.Root, KeycloakWorkerProtocol.VolumeMetadataJson)], ct);
        if (await docker.RunAsync(ct, "wait", container.Id) != "0") throw UnverifiedInventory();
        await RemoveCompletedVolumeHelperAsync(container, ct);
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

    /// <summary>Verifies the active marker, all stopped workloads, and the identity of any persistent volume.</summary>
    /// <returns>Only socket consumers whose exact Docker identity, profile and stopped state were verified in this pass.</returns>
    /// <remarks>An anchor acknowledgement awaiting persistence can be used for fencing only.</remarks>
    internal Task<IReadOnlySet<string>> VerifyStoppedAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _pendingAnchor) is not null) throw UnverifiedInventory();
        ct.ThrowIfCancellationRequested();
        lease.VerifyActiveUnchanged();
        return VerifyStoppedCoreAsync(ct);
    }

    /// <summary>Checks stopped workloads, then verifies the volume identity and attachment census.</summary>
    /// <param name="ct">Cancellation token for the original verification deadline.</param>
    /// <param name="recoveryMarker">The exact recovery snapshot to restore after observer removal, when recovering.</param>
    private async Task<IReadOnlySet<string>> VerifyStoppedCoreAsync(
        CancellationToken ct, RecoveryMarker? recoveryMarker = null)
    {
        var owner = Active;
        var socket = SupervisedPostgresDependency.SocketVolume(owner.OwnerId);
        var stoppedConsumers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var container in owner.Containers)
        {
            while (true)
            {
                var observed = await VerifyContainerAsync(owner, container, ct);
                if (observed is null) break;
                if (!observed.Running)
                {
                    observed.RequireStoppedState();
                    // A crash after create acknowledgement can leave the exact intent without its ID.
                    if (container.Mounts.Any(m => m.Volume && m.Source == socket))
                        stoppedConsumers.Add(observed.Id);
                    break;
                }
                await Task.Delay(30, ct);
            }
        }
        if (owner.VolumeName is not null)
        {
            var current = await docker.VolumeAsync(owner.VolumeName, ct) ?? throw new QualifiedOwnershipFailure("VolumeMissing");
            if (owner.Volume is null || await ObserveVolumeIdentityAsync(current, ct, recoveryMarker) != owner.Volume)
                throw new QualifiedOwnershipFailure("VolumeChanged");
            var allowed = owner.Containers.Where(c => ClassifyRole(c.Role) == ContainerRole.Server)
                .Select(c => c.Id).ToHashSet();
            if ((await docker.AttachmentsAsync(owner.VolumeName, ct)).Any(id => !allowed.Contains(id))) throw UnverifiedInventory();
        }
        return stoppedConsumers;
    }

    /// <summary>After Aspire stop, require the original detached database and only verified stopped socket consumers.</summary>
    /// <remarks>DCP owns the server. Never stop or remove an attachment here, including during recovery.</remarks>
    private async Task VerifyPostgresDetachedAsync(IReadOnlySet<string> stoppedConsumers, CancellationToken ct)
    {
        if (Active.Postgres is not { } database) return;
        if (await docker.VolumeAsync(database.Name, ct) != database
            || (await docker.AttachmentsAsync(database.Name, ct)).Length != 0)
            throw new QualifiedOwnershipFailure("PostgresVolumeChangedOrAttached");
        var socket = SupervisedPostgresDependency.SocketVolume(Active.OwnerId);
        if ((await docker.AttachmentsAsync(socket, ct)).Except(stoppedConsumers).Any())
            throw new QualifiedOwnershipFailure("PostgresSocketAttached");
    }

    /// <summary>Rebuilds the stopped inventory for each post-Aspire check under the original stop deadline.</summary>
    internal async Task VerifyStoppedAndDetachedAsync(CancellationToken ct)
    {
        var stoppedConsumers = await VerifyStoppedAsync(ct);
        await VerifyPostgresDetachedAsync(stoppedConsumers, ct);
    }

    /// <summary>Removes only exact owned containers after reverifying stopped state, in reverse launch order.</summary>
    internal async Task RemoveStoppedAsync(CancellationToken ct)
    {
        var owner = Active;
        foreach (var container in owner.Containers.Reverse())
        {
            var observed = await VerifyContainerAsync(owner, container, ct);
            if (observed is null) continue;

            observed.RequireStoppedState();
            await RemoveWithCurrentMarkerAsync(observed.Id, ct);
        }
    }

    /// <summary>Checks the active marker immediately before dispatching removal of a verified stopped container.</summary>
    private Task RemoveWithCurrentMarkerAsync(string id, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lease.VerifyActiveUnchanged();
        return docker.RunAsync(ct, "rm", id);
    }

    /// <summary>Verifies the exact volume helper's zero exit, removes it, and updates its active marker.</summary>
    /// <remarks>Call after a successful Docker wait. The marker changes only after Docker acknowledges removal.</remarks>
    /// <param name="helper">The volume helper with an acknowledged start and a committed ownership record.</param>
    /// <param name="ct">Cancellation for final inspection and removal.</param>
    /// <param name="recoveryMarker">Restores the original marker bytes for recovery. Normal removal retires only this helper.</param>
    /// <exception cref="QualifiedOwnershipFailure">The helper is absent, mismatched, or lacks a confirmed zero exit.</exception>
    /// <exception cref="IOException">Docker did not establish stopped state or acknowledge removal.</exception>
    private async Task RemoveCompletedVolumeHelperAsync(
        StartedContainer helper, CancellationToken ct, RecoveryMarker? recoveryMarker = null)
    {
        var observed = await VerifyContainerAsync(Active, helper.OwnershipRecord, ct);
        if (observed is null || observed.GetStoppedExitCode() != 0) throw UnverifiedInventory();

        await RemoveWithCurrentMarkerAsync(observed.Id, ct);

        if (recoveryMarker is not null)
        {
            recoveryMarker.RestoreAfterObserverRemoval(this);
            return;
        }

        ct.ThrowIfCancellationRequested();
        var owner = Active;
        ReplaceMarker(owner with
        {
            Containers = owner.Containers.Where(container => container.Id != helper.Id || container.Name != helper.Name).ToArray()
        });
    }

    /// <summary>Reads the physical volume identity and retires the verified read-only observer.</summary>
    /// <param name="volume">The qualified Docker volume to observe.</param>
    /// <param name="ct">Cancellation token for the observation and helper removal.</param>
    /// <param name="recoveryMarker">The original marker to restore in recovery.</param>
    private async Task<VolumeIdentity> ObserveVolumeIdentityAsync(
        SupervisedVolume volume, CancellationToken ct, RecoveryMarker? recoveryMarker = null)
    {
        var (identity, _) = await ReadVolumeAndRemoveObserverAsync<KeycloakVolumeIncarnation>(
            volume, KeycloakWorkerProtocol.VolumeIncarnation, static incarnation => incarnation, ct, recoveryMarker);
        return identity;
    }

    /// <summary>Reads the physical volume identity and root and pinned H2 database owners with a read-only observer.</summary>
    private Task<(VolumeIdentity Identity, KeycloakWorkerVolumeOwnership Observation)> ObserveVolumeOwnershipAsync(
        SupervisedVolume volume, CancellationToken ct) =>
        ReadVolumeAndRemoveObserverAsync<KeycloakWorkerVolumeOwnership>(
            volume, KeycloakWorkerProtocol.VolumeOwnership, static ownership => ownership.Incarnation, ct);

    /// <summary>Reads volume metadata, verifies and removes the observer, and updates the active marker.</summary>
    /// <remarks>Malformed metadata leaves the exact observer recorded in the active marker.</remarks>
    private async Task<(VolumeIdentity Identity, T Observation)> ReadVolumeAndRemoveObserverAsync<T>(
        SupervisedVolume volume, string command, Func<T, KeycloakVolumeIncarnation?> getIncarnation,
        CancellationToken ct, RecoveryMarker? recoveryMarker = null) where T : class
    {
        var observer = await StartIsolatedVolumeHelperAsync(VolumeObservationRole,
            new(volume.Mountpoint, KeycloakVolumeIncarnation.VolumeRoot, Writable: false, Volume: false), [command], ct);
        if (await docker.RunAsync(ct, "wait", observer.Id) != "0") throw UnverifiedInventory();
        var text = await docker.RunAsync(ct, "logs", observer.Id);
        var observation = JsonSerializer.Deserialize<T>(text, KeycloakWorkerProtocol.VolumeMetadataJson) ?? throw UnverifiedInventory();
        var stamp = getIncarnation(observation) ?? throw UnverifiedInventory();
        if (await docker.VolumeAsync(volume.Name, ct) != volume) throw UnverifiedInventory();
        await RemoveCompletedVolumeHelperAsync(observer, ct, recoveryMarker);

        return (new(volume.Name, volume.CreatedAt, volume.Mountpoint, stamp), observation);
    }

    private OwnedMount WorkerMount() =>
        new(Worker.HostPath(Active.RunRoot), Worker.ContainerDirectory, Writable: false, Volume: false);

    private static QualifiedOwnershipFailure UnverifiedInventory() => new("StoppedInventoryUnverified");

    /// <summary>Identifies an exact container after its start was acknowledged.</summary>
    /// <remarks>Runtime state queries require the full ID. Volume helper cleanup also needs the recorded profile.</remarks>
    /// <param name="record">The ownership record committed for this container before starting it.</param>
    internal sealed class StartedContainer(OwnedContainer record)
    {
        /// <summary>The exact Docker name recorded before creation.</summary>
        internal string Name => OwnershipRecord.Name;
        /// <summary>The full native identifier acknowledged by Docker.</summary>
        internal string Id { get; } = record.Id ?? throw UnverifiedInventory();
        /// <summary>The persisted profile used when verifying removal of a volume helper.</summary>
        internal OwnedContainer OwnershipRecord { get; } = record;
    }

    /// <summary>Binds a decoded owner to the original marker bytes and the lease that read them.</summary>
    /// <remarks>Hold the original lease through stopped-state verification, restoration, and compare-and-clear.</remarks>
    internal sealed class RecoveryMarker
    {
        private static readonly JsonSerializerOptions RecoveryMarkerJson = new()
        {
            RespectRequiredConstructorParameters = true,
            AllowDuplicateProperties = false
        };

        private readonly SupervisedVolumeLease _lease;
        private readonly byte[] _bytes;

        private RecoveryMarker(SupervisedVolumeLease lease, byte[] bytes, ActiveRecord owner)
        {
            _lease = lease;
            _bytes = bytes;
            Owner = owner;
        }

        /// <summary>The owner decoded from the exact bytes captured by this snapshot.</summary>
        internal ActiveRecord Owner { get; }

        /// <summary>Reads and decodes the active marker under the held lease.</summary>
        /// <param name="lease">The lease acquired for the requested daemon and volume.</param>
        /// <returns>The decoded snapshot, or null for a JSON null marker.</returns>
        /// <exception cref="JsonException">The marker is malformed, omits a required field, or repeats a property.</exception>
        internal static RecoveryMarker? Read(SupervisedVolumeLease lease)
        {
            var bytes = lease.ReadActive();
            var owner = JsonSerializer.Deserialize<ActiveRecord>(bytes, RecoveryMarkerJson);
            return owner is null ? null : new(lease, bytes, owner);
        }

        /// <summary>Verifies stopped ownership, then clears the exact marker captured by this snapshot.</summary>
        /// <remarks>The caller checks the requested owner and stopped AppHost process before invoking this method.
        /// The volume observer remains recorded until its removal is verified.</remarks>
        /// <param name="docker">The qualified inventory and metadata observer endpoint.</param>
        /// <param name="runtimeImage">The pinned image for the metadata observer.</param>
        /// <param name="deadline">The original recovery deadline.</param>
        /// <param name="beforeClear">Optional test observation before the final marker comparison.</param>
        internal async Task VerifyStoppedAndClearAsync(SupervisedDocker docker, string runtimeImage,
            SupervisedKeycloakStopDeadline deadline, Func<CancellationToken, Task>? beforeClear)
        {
            var verifier = new SupervisedKeycloakOwnership(docker, runtimeImage, _lease, Owner);
            var stoppedConsumers = await verifier.VerifyStoppedCoreAsync(deadline.Token, this);
            if (beforeClear is not null) await beforeClear(deadline.Token);
            await verifier.VerifyPostgresDetachedAsync(stoppedConsumers, deadline.Token);
            _lease.ClearActive(deadline, _bytes);
        }

        /// <summary>Restores the exact original bytes and ownership snapshot after acknowledged observer removal.</summary>
        /// <param name="verifier">The verifier using this recovery snapshot and its held lease.</param>
        internal void RestoreAfterObserverRemoval(SupervisedKeycloakOwnership verifier)
        {
            _lease.ReplaceActive(_bytes);
            verifier.Active = Owner;
        }
    }

    // These record members and their JSON names are the durable schema-3 contract.
    internal sealed record OwnedMount(string Source, string Target, bool Writable, bool Volume);
    internal sealed record OwnedContainer(string Role, string Name, string? Id, string Image, string ImageId, string? AnchorId, bool Init, bool Server, OwnedMount[] Mounts, int[] Ports)
    {
        public bool HistoricalServerUser { get; init; }

        /// <summary>Exact wrapper and public-link digest for a local manifest launch. Omitted on existing schema-3 roles.</summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? BrandedLaunchDigest { get; init; }
    }
    internal sealed record VolumeIdentity(string Name, string CreatedAt, string Mountpoint, KeycloakVolumeIncarnation Root);
    internal sealed record ActiveRecord(
        int Schema, string OwnerId, string DaemonId, string? VolumeName, VolumeIdentity? Volume,
        string RunRoot, QualifiedOwnedProcess OwnerProcess, OwnedContainer[] Containers,
        bool StagingComplete, bool OwnerFenceEstablished, bool LaunchUncertain)
    {
        /// <summary>The durable marker schema written at reservation and accepted by recovery.</summary>
        internal const int SchemaVersion = 3;

        /// <summary>Only branded intents require schema 4. Older recovery readers must refuse them.</summary>
        internal const int BrandedSchemaVersion = 4;

        /// <summary>Schema 5 requires a database binding in addition to any branded launch evidence.</summary>
        internal const int PostgresSchemaVersion = 5;

        /// <summary>Durable, nonsecret Docker volume identity. Earlier schemas must remain byte-compatible.</summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public SupervisedVolume? Postgres { get; init; }

        /// <summary>The persisted role for the Aspire host process that owns the lease.</summary>
        internal const string AppHostRole = "apphost";

        /// <summary>Checks the persisted prerequisites for attempting guarded recovery.</summary>
        /// <remarks>The caller binds the record to the recovery request and verifies the live owner inventory.</remarks>
        internal bool IsEligibleForRecovery() =>
            !LaunchUncertain && Volume is not null && StagingComplete
            && OwnerProcess is { Role: AppHostRole, Pid: > 1, StartTimeUtcTicks: > 0 }
            && Containers is not null
            && (Postgres is null
                ? Schema == (Containers.Any(container => container?.BrandedLaunchDigest is not null) ? BrandedSchemaVersion : SchemaVersion)
                : Schema == PostgresSchemaVersion && SupervisedPostgresDependency.ValidVolume(Postgres, VolumeName, OwnerId))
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
