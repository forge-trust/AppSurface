using System.Text.Json;
using ForgeTrust.AppSurface.Auth.Keycloak;
using static ForgeTrust.AppSurface.Auth.Aspire.Keycloak.SupervisedKeycloakRunLayout;

namespace ForgeTrust.AppSurface.Auth.Aspire.Keycloak;

/// <summary>Tracks durable launch intent and verifies the stopped state of one owner under its native lease.</summary>
/// <remarks>The caller holds the lease. Recovery supplies a recorded owner and uses the same inventory and
/// volume observations independently of Aspire graph resources or credentials.</remarks>
internal sealed class SupervisedKeycloakOwnership(
    SupervisedDocker docker, string runtimeImage, SupervisedVolumeLease lease,
    SupervisedKeycloakOwnership.ActiveRecord active, Func<AppSurfaceKeycloakException> failure,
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
    private readonly List<OwnedContainer> _containers = [.. active.Containers];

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
        var snapshot = owner with { Containers = _containers.ToArray() };
        lease.ReplaceActive(JsonSerializer.SerializeToUtf8Bytes(snapshot));
        Active = snapshot;
    }

    /// <summary>Clears a verified marker within the original stop deadline and restores it on deadline failure.</summary>
    /// <remarks>Stopped-state verification must precede this operation. Recovery also supplies the exact original
    /// marker bytes, which must still match while the lease is held.</remarks>
    /// <param name="heldLease">The lease for the stopped workloads.</param>
    /// <param name="deadline">The original deadline for both verification and marker removal.</param>
    /// <param name="expected">The original marker bytes for guarded recovery, when supplied.</param>
    internal static void ClearVerifiedMarker(
        SupervisedVolumeLease heldLease, SupervisedKeycloakStopDeadline deadline, byte[]? expected = null)
    {
        var saved = heldLease.ReadActive();
        if (expected is not null && !saved.AsSpan().SequenceEqual(expected))
            throw new QualifiedOwnershipFailure("MarkerChanged");

        deadline.ThrowIfExpired();
        heldLease.ClearActive();
        try
        {
            deadline.ThrowIfExpired();
        }
        catch
        {
            heldLease.RestoreActive(saved);
            throw;
        }
    }

    /// <summary>Creates and starts a container only after persisting the intent and verifying its created profile.</summary>
    /// <remarks>The role determines the name suffix and the init and server flags on new intents.
    /// Recovery uses the recorded schema-3 values.</remarks>
    internal async Task<OwnedContainer> StartContainerAsync(
        string role, string image, OwnedMount[] mounts, int[] ports, string? anchorId,
        bool historicalServerUser, IReadOnlyList<string> arguments, CancellationToken ct,
        IReadOnlyDictionary<string, string>? environment = null, IReadOnlyList<string>? privateValues = null)
    {
        var imageId = await docker.ImageIdAsync(image, ct);
        var suffix = role switch
        {
            VolumeInitializationRole => InitializationNameSuffix,
            VolumeObservationRole => ObservationNamePrefix + Guid.NewGuid().ToString("N"),
            _ => role
        };
        var name = "appsurface-owned-" + Active.OwnerId + "-" + suffix;
        var (init, server, _) = SupervisedKeycloakContainerProfile.GetRoleSettings(role);
        var intent = new OwnedContainer(role, name, null, image, imageId, anchorId, init, server, mounts, ports)
        {
            HistoricalServerUser = server && historicalServerUser
        };
        var profile = new SupervisedKeycloakContainerProfile(intent);
        if (!profile.HasValidRole) throw failure();
        _containers.Add(intent);
        ReplaceMarker(Active);
        await ObserveWorkloadAsync(profile, role + "-intent", ct);
        if (privateValues is not null
            && SupervisedKeycloakCredentialGuard.ContainsResolvedSecret(privateValues, arguments, environment))
            throw failure();

        var command = profile.CreateArguments(Active.OwnerId, Active.VolumeName is null, arguments, environment);
        var id = await LaunchMutationAsync(role == AnchorRole ? "anchor-create-ack" : null, ct, command);
        await ObserveWorkloadAsync(profile, role + "-created-unrecorded", ct);
        var container = intent with { Id = id };
        _containers[^1] = container;
        ReplaceMarker(Active);
        await ObserveWorkloadAsync(profile, role + "-created", ct);
        if (await VerifyContainerAsync(Active, container, ct) is null) throw failure();
        await ObserveWorkloadAsync(profile, role + "-before-start", ct);
        await LaunchMutationAsync(role == AnchorRole ? "anchor-start-ack" : null, ct, "start", id);
        await ObserveWorkloadAsync(profile, role + "-started", ct);
        return container;
    }

    private Task ObserveWorkloadAsync(SupervisedKeycloakContainerProfile profile, string phase, CancellationToken ct) =>
        profile.VolumeHelper ? Task.CompletedTask : observe?.Invoke(phase, ct) ?? Task.CompletedTask;

    // A lost response can precede a daemon-side commit. Only an acknowledged result clears that uncertainty.
    private async Task<string> LaunchMutationAsync(string? acknowledgement, CancellationToken ct, params string[] arguments)
    {
        ct.ThrowIfCancellationRequested();
        ReplaceMarker(Active with { LaunchUncertain = true });
        var result = await docker.RunAsync(ct, arguments);
        if (acknowledgement is not null && observe is not null)
            await observe(acknowledgement, ct);
        ReplaceMarker(Active with { LaunchUncertain = false });
        return result;
    }

    /// <summary>Requests a bounded stop only on the verified anchor for this owner.</summary>
    internal async Task FenceAsync(CancellationToken ct)
    {
        var anchor = _containers.FirstOrDefault(container => container.Role == AnchorRole);
        if (anchor is null) return;
        var actual = await VerifyContainerAsync(Active, anchor, ct);
        if (actual?.Running == true) await docker.RunAsync(ct, "stop", "--time", "1", actual.Id);
    }

    /// <summary>Initializes a newly reserved empty volume. The caller owns the creation and has excluded attachments.</summary>
    internal async Task InitializeNewVolumeAsync(string volume, CancellationToken ct)
    {
        var container = await StartContainerAsync(VolumeInitializationRole, runtimeImage,
            [WorkerMount(), new OwnedMount(volume, KeycloakVolumeIncarnation.VolumeRoot, true, true)],
            [], null, historicalServerUser: false,
            [WorkerAssembly.ContainerPath, KeycloakWorkerProtocol.InitializeVolume, SupervisedKeycloakContainerProfile.UserId()], ct);
        var id = container.Id!;
        if (await docker.RunAsync(ct, "wait", id) != "0") throw failure();
        if (!await RemoveVerifiedStoppedContainerAsync(Active, container, ct)) throw failure();
    }

    /// <summary>Checks the exact daemon, owner, and recorded container profile.</summary>
    /// <returns>The verified snapshot, or null when the owned container is conclusively absent.</returns>
    /// <remarks>The required typed profile proof is obtained here before matching. The profile contains all recorded
    /// execution settings. Callers that require a stopped workload use
    /// <see cref="SupervisedObservedContainer.RequireStoppedState"/> on the result.</remarks>
    private async Task<SupervisedObservedContainer?> VerifyContainerAsync(ActiveRecord owner, OwnedContainer expected, CancellationToken ct)
    {
        if (await docker.DaemonAsync(ct) != owner.DaemonId) throw failure();
        var observed = await docker.ContainerAsync(expected.Name, expected.Id, owner.OwnerId, ct, requireProfile: true);
        if (observed is null) return null;
        if (!new SupervisedKeycloakContainerProfile(expected).Matches(observed)) throw failure();
        return observed;
    }

    /// <summary>Verifies all recorded workloads are stopped and any persistent volume still has its original identity.</summary>
    internal Task VerifyStoppedAsync(CancellationToken ct) => VerifyStoppedCoreAsync(ObserveVolumeIdentityAsync, ct);

    /// <summary>Verifies stopped ownership for guarded recovery, restoring the exact original marker after observer removal.</summary>
    /// <remarks>The observer's intent remains recorded if its stop or removal cannot be confirmed.</remarks>
    /// <param name="originalMarker">The exact marker bytes read under the held lease before observing the volume.</param>
    /// <param name="ct">Cancellation for the original recovery deadline.</param>
    internal Task VerifyStoppedForRecoveryAsync(byte[] originalMarker, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(originalMarker);
        return VerifyStoppedCoreAsync(ObserveAndRestoreAsync, ct);

        async Task<VolumeIdentity> ObserveAndRestoreAsync(SupervisedVolume volume, CancellationToken token)
        {
            var original = Active;
            var (identity, _, observer) = await RunIncarnationObserverAsync(volume, token);
            lease.ReplaceActive(originalMarker);
            _containers.Remove(observer);
            Active = original;
            return identity;
        }
    }

    private async Task VerifyStoppedCoreAsync(
        Func<SupervisedVolume, CancellationToken, Task<VolumeIdentity>> observeVolume, CancellationToken ct)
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
            if (owner.Volume is null || await observeVolume(current, ct) != owner.Volume)
                throw new QualifiedOwnershipFailure("VolumeChanged");
            var allowed = owner.Containers.Where(c => SupervisedKeycloakContainerProfile.GetRoleSettings(c.Role).Server)
                .Select(c => c.Id).ToHashSet();
            if ((await docker.AttachmentsAsync(owner.VolumeName, ct)).Any(id => !allowed.Contains(id))) throw failure();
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
    /// <returns>True after acknowledged removal, or false when the container is conclusively absent.</returns>
    private async Task<bool> RemoveVerifiedStoppedContainerAsync(ActiveRecord owner, OwnedContainer container, CancellationToken ct)
    {
        var observed = await VerifyContainerAsync(owner, container, ct);
        if (observed is null) return false;
        observed.RequireStoppedState();
        await docker.RunAsync(ct, "rm", observed.Id);
        return true;
    }

    /// <summary>Reads the physical volume identity with a read-only observer.</summary>
    internal async Task<VolumeIdentity> ObserveVolumeIdentityAsync(SupervisedVolume volume, CancellationToken ct) =>
        (await RunIncarnationObserverAsync(volume, ct)).Identity;

    /// <summary>Reads the physical volume identity and root and pinned H2 database owners with a read-only observer.</summary>
    internal async Task<(VolumeIdentity Identity, KeycloakWorkerVolumeOwnership Owner)> ObserveVolumeOwnershipAsync(
        SupervisedVolume volume, CancellationToken ct)
    {
        var (identity, owner, _) = await RunVolumeObserverAsync<KeycloakWorkerVolumeOwnership>(
            volume, KeycloakWorkerProtocol.VolumeOwnership, static ownership => ownership.Incarnation, ct);
        return (identity, owner);
    }

    private Task<(VolumeIdentity Identity, KeycloakVolumeIncarnation Observation, OwnedContainer Observer)> RunIncarnationObserverAsync(
        SupervisedVolume volume, CancellationToken ct) =>
        RunVolumeObserverAsync<KeycloakVolumeIncarnation>(
            volume, KeycloakWorkerProtocol.VolumeIncarnation, static incarnation => incarnation, ct);

    private async Task<(VolumeIdentity Identity, T Observation, OwnedContainer Observer)> RunVolumeObserverAsync<T>(
        SupervisedVolume volume, string command, Func<T, KeycloakVolumeIncarnation?> getIncarnation,
        CancellationToken ct) where T : class
    {
        var observer = await StartContainerAsync(VolumeObservationRole, runtimeImage,
            [WorkerMount(), new OwnedMount(volume.Mountpoint, KeycloakVolumeIncarnation.VolumeRoot, false, false)],
            [], null, historicalServerUser: false,
            [WorkerAssembly.ContainerPath, command], ct);
        var id = observer.Id!;
        if (await docker.RunAsync(ct, "wait", id) != "0") throw failure();
        var text = await docker.RunAsync(ct, "logs", id);
        var observation = JsonSerializer.Deserialize<T>(text) ?? throw failure();
        var stamp = getIncarnation(observation) ?? throw failure();
        if (await docker.VolumeAsync(volume.Name, ct) != volume) throw failure();
        if (!await RemoveVerifiedStoppedContainerAsync(Active, observer, ct)) throw failure();

        return (new(volume.Name, volume.CreatedAt, volume.Mountpoint, stamp), observation, observer);
    }

    private OwnedMount WorkerMount() => new(Worker.HostPath(Active.RunRoot), Worker.ContainerDirectory, false, false);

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
