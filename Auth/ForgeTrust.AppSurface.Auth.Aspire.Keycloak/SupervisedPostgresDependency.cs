using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using ForgeTrust.AppSurface.Core;
using static ForgeTrust.AppSurface.Auth.Aspire.Keycloak.SupervisedKeycloakOwnership;

namespace ForgeTrust.AppSurface.Auth.Aspire.Keycloak;

/// <summary>One pinned DCP session container and three supervised Unix socket consumers.</summary>
/// <remarks>
/// DCP owns PostgreSQL. The supervisor never adopts its process or data volume. Only the migration,
/// application mapping and web workloads receive the owner-specific Unix socket. The diagnostic
/// WaitFor edge alone cannot delay a supervisor-owned process, so startup checks real readiness too.
/// </remarks>
internal sealed class SupervisedPostgresDependency
{
    internal const string ResourceName = "app-postgres";
    internal const string VolumeLabel = "appsurface.postgres";
    internal const string Digest = "a58e0deb74f7f4e9241cabc21dc18b9ba9d1e6d311fe099edbfd52fc8692c811";
    internal const string ReaderTarget = "/proof/database";
    private const string Socket = "/var/run/postgresql";
    private readonly string _socketVolume;
    private readonly AppSurfaceKeycloakPostgresVolume _dataVolume;
    private readonly string _binding;
    private SupervisedVolume? _existing;
    private SupervisedVolume? _prepared;
    private readonly string _name;
    private readonly string _bootstrap;
    private readonly string _reader;
    private readonly ExecutableResource _mapping;
    private readonly ExecutableResource _web;
    private readonly IResourceAnnotation[] _launch;
    private string? _id;

    /// <summary>Registers a session-only server without a TCP listener, an Aspire endpoint or a projected connection string.</summary>
    internal SupervisedPostgresDependency(IDistributedApplicationBuilder builder, string ownerId, string directory,
        string keycloakVolume, string database, AppSurfaceKeycloakPostgresVolume volume,
        IResourceBuilder<ExecutableResource> migration, ExecutableResource mapping, ExecutableResource web)
    {
        Migration = migration.Resource;
        _mapping = mapping;
        _web = web;
        _name = "mixed-pg-" + ownerId;
        _socketVolume = SocketVolume(ownerId);
        _dataVolume = volume;
        _binding = Binding(keycloakVolume, volume.Name, database, volume.CreatorOwnerId ?? ownerId);
        _bootstrap = PathUtils.PathUnder(directory, "private-postgres", "bootstrap");
        _reader = PathUtils.PathUnder(directory, "private-reader");
        var postgres = builder.AddContainer(ResourceName, "postgres", "16.16")
            .WithImageSHA256(Digest)
            .WithImagePullPolicy(ImagePullPolicy.Never)
            .WithContainerName(_name)
            .WithVolume(volume.Name, "/var/lib/postgresql/data")
            .WithVolume(_socketVolume, Socket)
            .WithBindMount(_bootstrap, "/run/secrets/bootstrap", isReadOnly: true)
            .WithEnvironment("POSTGRES_DB", database)
            .WithEnvironment("POSTGRES_PASSWORD_FILE", "/run/secrets/bootstrap")
            .WithEnvironment("POSTGRES_INITDB_ARGS", "--auth-local=scram-sha-256")
            .WithArgs("-c", "listen_addresses=")
            .WithContainerRuntimeArgs("--health-cmd", "test \"$(cat /proc/1/comm)\" = postgres && pg_isready -q -U postgres",
                "--health-interval", "1s", "--health-start-period", "20s");
        Resource = postgres.Resource;
        migration.WaitFor(postgres);
        _launch = LaunchAnnotations().ToArray();
    }

    /// <summary>Derives the per-run socket name used for launch and independent stopped-state checks.</summary>
    internal static string SocketVolume(string ownerId) => "mixed-socket-" + ownerId;

    /// <summary>Prevents either persistent volume from becoming the shared socket mount.</summary>
    internal static bool DistinctVolumes(string? keycloak, string data, string ownerId)
    {
        var socket = SocketVolume(ownerId);
        return keycloak is not null && keycloak != data && keycloak != socket && data != socket;
    }

    /// <summary>The exact DCP resource allowed alongside the supervised handles.</summary>
    internal ContainerResource Resource { get; }
    /// <summary>The first finite workload, which may start only after the database accepts connections.</summary>
    internal ExecutableResource Migration { get; }

    // Snapshot launch callbacks and mounts by identity. Aspire may add diagnostic annotations during Build.
    private IEnumerable<IResourceAnnotation> LaunchAnnotations() => Resource.Annotations.Where(annotation => annotation is
        ContainerMountAnnotation or ContainerRuntimeArgsCallbackAnnotation or CommandLineArgsCallbackAnnotation
        or EnvironmentCallbackAnnotation or ContainerImagePullPolicyAnnotation or ContainerNameAnnotation);

    /// <summary>Rejects launch mutations before contacting Docker or acquiring a lease.</summary>
    internal void ValidateLaunch()
    {
        if (Resource.Entrypoint is not null
            || Resource.Annotations.Any(a => a is EndpointAnnotation or WaitAnnotation or ExplicitStartupAnnotation or ContainerLifetimeAnnotation)
            || Resource.Annotations.OfType<ContainerImageAnnotation>().Single() is not { Image: "postgres", SHA256: Digest, Registry: null }
            || !LaunchAnnotations().SequenceEqual(_launch, ReferenceEqualityComparer.Instance)
            || Resource.Annotations.OfType<ContainerNameAnnotation>().Single().Name != _name
            || Resource.Annotations.OfType<ContainerImagePullPolicyAnnotation>().Single().ImagePullPolicy != ImagePullPolicy.Never)
            throw new InvalidOperationException();
    }

    /// <summary>Requires a fresh socket and an absent or explicitly bound, detached data volume under the Keycloak lease.</summary>
    internal async Task PreflightAsync(SupervisedDocker docker, CancellationToken ct)
    {
        _existing = await docker.VolumeAsync(_dataVolume.Name, ct);
        if ((_dataVolume.CreatorOwnerId is null ? _existing is not null : _existing?.PostgresBinding != _binding)
            || (await docker.AttachmentsAsync(_dataVolume.Name, ct)).Length != 0
            || await docker.VolumeAsync(_socketVolume, ct) is not null)
            throw new InvalidOperationException();
        _ = await docker.ImageIdAsync("postgres:16.16@sha256:" + Digest, ct);
    }

    /// <summary>Creates only after reservation, then checks the exact binding even if Docker returned an existing volume.</summary>
    internal async Task<SupervisedVolume> PrepareVolumeAsync(SupervisedDocker docker, IReadOnlyList<string> secrets, CancellationToken ct)
    {
        if (SupervisedKeycloakCredentialGuard.ContainsResolvedSecret(secrets, [_binding])) throw new InvalidOperationException();
        if (_dataVolume.CreatorOwnerId is null)
            await docker.RunAsync(ct, "volume", "create", "--label", VolumeLabel + "=" + _binding, _dataVolume.Name);
        var current = await docker.VolumeAsync(_dataVolume.Name, ct);
        if (current?.PostgresBinding != _binding || _existing is not null && current != _existing
            || (await docker.AttachmentsAsync(_dataVolume.Name, ct)).Length != 0)
            throw new InvalidOperationException();
        _prepared = current;
        return current;
    }

    // Docker names and accepted database identifiers exclude the separator.
    private static string Binding(string keycloak, string volume, string database, string creator) =>
        $"v1:{keycloak}:{volume}:{database}:{creator}";

    /// <summary>Checks all recorded data-volume fields before allowing the stopped-state inventory to run.</summary>
    internal static bool ValidVolume(SupervisedVolume volume, string? keycloak, string ownerId) =>
        volume is { Driver: "local", Scope: "local" } && SupervisedDocker.IsSupportedVolumeName(volume.Name)
        && DistinctVolumes(keycloak, volume.Name, ownerId) && !string.IsNullOrWhiteSpace(volume.CreatedAt)
        && SupervisedDockerInspectDecoder.IsValidMountpoint(volume.Mountpoint)
        && volume.PostgresBinding?.Split(':') is ["v1", var boundKeycloak, var name, var database, var creator]
        && boundKeycloak == keycloak && name == volume.Name && AppSurfaceKeycloakSupervisedPostgres.ValidDatabaseName(database)
        && ForgeTrust.AppSurface.Auth.Keycloak.KeycloakWorkerProtocol.IsOwnerId(creator);

    /// <summary>Stages the same screened migration bindings under the lease. Web only receives the reader file.</summary>
    internal void Stage(IReadOnlyDictionary<string, string> inputs, IReadOnlyList<string> secrets)
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
        // The stager resolves each parameter once. Different parameters can still return the same value.
        if (inputs.Values.Any(password => secrets.Count(value => value == password) != 1))
            throw new InvalidOperationException();
        Directory.CreateDirectory(Path.GetDirectoryName(_bootstrap)!, QualifiedLeaseDirectory.PrivateDirectoryMode);
        Directory.CreateDirectory(_reader, QualifiedLeaseDirectory.PrivateDirectoryMode);
        File.WriteAllText(_bootstrap, inputs["DatabasePassword"]);
        // The image's entrypoint reopens this individual bind as the PostgreSQL uid.
        File.SetUnixFileMode(_bootstrap, UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        var file = PathUtils.PathUnder(_reader, "password");
        File.WriteAllText(file, inputs["ReaderPassword"]);
        File.SetUnixFileMode(file, UnixFileMode.UserRead);
    }

    /// <summary>Records only read-only mounts in the existing owner inventory for stop and recovery.</summary>
    internal void AddMounts(ExecutableResource resource, List<OwnedMount> mounts)
    {
        if (resource != _web && resource != Migration && resource != _mapping) return;
        mounts.Add(new(_socketVolume, Socket, Writable: false, Volume: true));
        if (resource == _web) mounts.Add(new(_reader, ReaderTarget, Writable: false, Volume: false));
    }

    /// <summary>Waits for Aspire startup and a healthy final postmaster, excluding the temporary initdb server.</summary>
    internal async Task WaitAsync(ResourceNotificationService notifications, SupervisedDocker docker, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        var token = deadline.Token;
        var state = await notifications.WaitForResourceAsync(Resource.Name,
            [KnownResourceStates.Running, KnownResourceStates.FailedToStart, KnownResourceStates.RuntimeUnhealthy,
                KnownResourceStates.Exited, KnownResourceStates.Finished, KnownResourceStates.Stopping], token);
        if (state != KnownResourceStates.Running) throw new InvalidOperationException();
        await WaitForPostmasterAsync(docker, token);
    }

    /// <summary>After the expected server attaches, require the exact prepared volume before releasing migration.</summary>
    /// <remarks>Docker can recreate a missing named volume when it attaches the server. Health alone cannot prove identity.</remarks>
    internal async Task WaitForPostmasterAsync(SupervisedDocker docker, CancellationToken token)
    {
        var prepared = _prepared ?? throw new InvalidOperationException();
        var id = (await docker.AttachmentsAsync(_dataVolume.Name, token)).Single();
        while (await StatusAsync(docker, id, token) == "starting") await Task.Delay(200, token);
        if (await docker.VolumeAsync(_dataVolume.Name, token) != prepared) throw new InvalidOperationException();
        _id = id;
    }

    /// <summary>Fails closed when the original server ceases accepting connections or changes identity.</summary>
    internal async Task RequireHealthyAsync(SupervisedDocker docker, CancellationToken ct)
    {
        if (_id is null || await StatusAsync(docker, _id, ct) != "healthy") throw new InvalidOperationException();
    }

    private async Task<string> StatusAsync(SupervisedDocker docker, string expectedId, CancellationToken ct)
    {
        var status = await docker.RunAsync(ct, "inspect", "--format",
            "{{.Id}} {{.Name}} {{.State.Running}} {{len .HostConfig.PortBindings}} {{.State.Health.Status}}", expectedId);
        var fields = status.Split(' ');
        if (fields is not [var id, var name, "true", "0", "starting" or "healthy"] || id != expectedId || name != "/" + _name)
            throw new InvalidOperationException();
        return fields[4];
    }
}
