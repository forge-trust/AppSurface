using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using ForgeTrust.AppSurface.Core;
using static ForgeTrust.AppSurface.Auth.Aspire.Keycloak.SupervisedKeycloakOwnership;

namespace ForgeTrust.AppSurface.Auth.Aspire.Keycloak;

/// <summary>Internal mixed-resource experiment for one DCP session container and three socket consumers.</summary>
/// <remarks>
/// DCP owns PostgreSQL. The supervisor never adopts its process or data volume. Only the migration,
/// application mapping and web workloads receive the owner-specific Unix socket. The diagnostic
/// WaitFor edge alone cannot delay a supervisor-owned process, so startup checks real readiness too.
/// </remarks>
internal sealed class SupervisedPostgresDependency
{
    internal const string Digest = "a58e0deb74f7f4e9241cabc21dc18b9ba9d1e6d311fe099edbfd52fc8692c811";
    internal const string ReaderTarget = "/proof/database";
    private const string Socket = "/var/run/postgresql";
    private readonly string _socketVolume;
    private readonly string _dataVolume;
    private readonly string _name;
    private readonly string _bootstrap;
    private readonly string _reader;
    private readonly ExecutableResource _mapping;
    private readonly ExecutableResource _web;
    private readonly IResourceAnnotation[] _launch;
    private string? _id;

    /// <summary>Requires the same two distinct secret bindings for both database steps, without resolving them.</summary>
    internal static bool HasDatabaseBindings(AppSurfaceKeycloakSupervisedWorkload migration,
        AppSurfaceKeycloakSupervisedWorkload mapping)
    {
        var inputs = migration.PrivateInputs;
        return inputs.Count == 2 && mapping.PrivateInputs.Count == 2
            && inputs.TryGetValue("DatabasePassword", out var database)
            && inputs.TryGetValue("ReaderPassword", out var reader)
            && database.Resource.Secret && reader.Resource.Secret && database.Resource != reader.Resource
            && inputs.All(pair => mapping.PrivateInputs.TryGetValue(pair.Key, out var value)
                && value.Resource == pair.Value.Resource);
    }

    /// <summary>Registers a session-only server without a TCP listener, an Aspire endpoint or a projected connection string.</summary>
    internal SupervisedPostgresDependency(IDistributedApplicationBuilder builder, string ownerId, string directory,
        string volume, IResourceBuilder<ExecutableResource> migration, ExecutableResource mapping, ExecutableResource web)
    {
        Migration = migration.Resource;
        _mapping = mapping;
        _web = web;
        _name = "mixed-pg-" + ownerId;
        _socketVolume = "mixed-socket-" + ownerId;
        _dataVolume = volume + "-pg";
        _bootstrap = PathUtils.PathUnder(directory, "private-postgres", "bootstrap");
        _reader = PathUtils.PathUnder(directory, "private-reader");
        var postgres = builder.AddContainer("app-postgres", "postgres", "16.16")
            .WithImageSHA256(Digest)
            .WithImagePullPolicy(ImagePullPolicy.Never)
            .WithContainerName(_name)
            .WithVolume(_dataVolume, "/var/lib/postgresql/data")
            .WithVolume(_socketVolume, Socket)
            .WithBindMount(_bootstrap, "/run/secrets/bootstrap", isReadOnly: true)
            .WithEnvironment("POSTGRES_PASSWORD_FILE", "/run/secrets/bootstrap")
            .WithEnvironment("POSTGRES_INITDB_ARGS", "--auth-local=scram-sha-256")
            .WithArgs("-c", "listen_addresses=")
            .WithContainerRuntimeArgs("--health-cmd", "test \"$(cat /proc/1/comm)\" = postgres && pg_isready -q -U postgres",
                "--health-interval", "1s", "--health-start-period", "20s");
        Resource = postgres.Resource;
        migration.WaitFor(postgres);
        _launch = LaunchAnnotations().ToArray();
    }

    /// <summary>The exact DCP resource allowed alongside the supervised handles.</summary>
    internal ContainerResource Resource { get; }
    /// <summary>The first finite workload, which may start only after the database accepts connections.</summary>
    internal ExecutableResource Migration { get; }

    // Snapshot launch callbacks and mounts by identity. Aspire may add diagnostic annotations during Build.
    private IEnumerable<IResourceAnnotation> LaunchAnnotations() => Resource.Annotations.Where(annotation => annotation is
        ContainerMountAnnotation or ContainerRuntimeArgsCallbackAnnotation or CommandLineArgsCallbackAnnotation
        or EnvironmentCallbackAnnotation or ContainerImagePullPolicyAnnotation or ContainerNameAnnotation);

    /// <summary>Refuses a conflicting server, external endpoint, or data already in use before launch.</summary>
    internal async Task PreflightAsync(SupervisedDocker docker, CancellationToken ct)
    {
        if (Resource.Entrypoint is not null
            || Resource.Annotations.Any(a => a is EndpointAnnotation or WaitAnnotation or ExplicitStartupAnnotation or ContainerLifetimeAnnotation)
            || Resource.Annotations.OfType<ContainerImageAnnotation>().Single() is not { Image: "postgres", SHA256: Digest, Registry: null }
            || !LaunchAnnotations().SequenceEqual(_launch, ReferenceEqualityComparer.Instance)
            || Resource.Annotations.OfType<ContainerNameAnnotation>().Single().Name != _name
            || (await docker.AttachmentsAsync(_dataVolume, ct)).Length != 0
            || await docker.VolumeAsync(_socketVolume, ct) is not null)
            throw new InvalidOperationException();
    }

    /// <summary>Stages the same screened migration bindings under the lease. Web only receives the reader file.</summary>
    internal void Stage(IReadOnlyDictionary<string, string> inputs)
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
        if (inputs["DatabasePassword"] == inputs["ReaderPassword"]) throw new InvalidOperationException();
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

    /// <summary>Requires one exact data-volume attachment and checks its Docker health under the startup token.</summary>
    internal async Task WaitForPostmasterAsync(SupervisedDocker docker, CancellationToken token)
    {
        _id = (await docker.AttachmentsAsync(_dataVolume, token)).Single();
        while (await StatusAsync(docker, token) == "starting") await Task.Delay(200, token);
    }

    /// <summary>Fails closed when the original server ceases accepting connections or changes identity.</summary>
    internal async Task RequireHealthyAsync(SupervisedDocker docker, CancellationToken ct)
    {
        if (await StatusAsync(docker, ct) != "healthy") throw new InvalidOperationException();
    }

    private async Task<string> StatusAsync(SupervisedDocker docker, CancellationToken ct)
    {
        var status = await docker.RunAsync(ct, "inspect", "--format",
            "{{.Id}} {{.Name}} {{.State.Running}} {{len .HostConfig.PortBindings}} {{.State.Health.Status}}", _id ?? throw new InvalidOperationException());
        var fields = status.Split(' ');
        if (fields is not [var id, var name, "true", "0", "starting" or "healthy"] || id != _id || name != "/" + _name)
            throw new InvalidOperationException();
        return fields[4];
    }

    /// <summary>Checks DCP detached the database before cleanup, under the supervisor's existing stop token.</summary>
    internal async Task VerifyDetachedAsync(SupervisedDocker docker, CancellationToken ct)
    {
        if ((await docker.AttachmentsAsync(_dataVolume, ct)).Length != 0) throw new InvalidOperationException();
    }
}
