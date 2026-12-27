using System.Globalization;
using System.Runtime.InteropServices;
using ForgeTrust.AppSurface.Auth.Keycloak;
using static ForgeTrust.AppSurface.Auth.Aspire.Keycloak.SupervisedKeycloakOwnership;

namespace ForgeTrust.AppSurface.Auth.Aspire.Keycloak;

/// <summary>Describes the Docker execution policy for stock and branded owned containers.</summary>
/// <remarks>New launches render arguments from this policy. Recovery applies the same expectations to independently
/// observed Docker inventory using the already persisted role, namespace, and mount declarations.</remarks>
internal readonly record struct SupervisedKeycloakContainerProfile(OwnedContainer Container)
{
    internal const string RestartPolicy = "no";
    internal const string SecurityOption = "no-new-privileges";
    internal const string PublishedHost = "127.0.0.1";
    internal const int ProcessLimit = 256;
    private const string DroppedCapabilities = "ALL";
    private const string IsolatedNetwork = "none";
    private const string AnchorNetwork = "bridge";
    // The HistoricalServerUser flag binds this identity for launch and recovery.
    private const uint HistoricalServerUid = 1000;
    private const uint HistoricalServerGid = 0;
    private static readonly string HistoricalServerUser = FormattableString.Invariant($"{HistoricalServerUid}:{HistoricalServerGid}");
    private static readonly string[] InitializationCapabilities = ["CHOWN", "FOWNER"];
    private static readonly Dictionary<string, string> RuntimeEnvironment = new(StringComparer.Ordinal)
    {
        ["NUGET_PACKAGES"] = SupervisedKeycloakRunLayout.EmptyNuGet.ContainerDirectory,
        ["HOME"] = "/tmp/home"
    };

    private ContainerRole Role => ClassifyRole(Container.Role);

    /// <summary>Defines the init, server, and isolated volume-helper settings for a classified role.</summary>
    internal static (bool Init, bool Server, bool VolumeHelper) GetRoleSettings(ContainerRole role) => role switch
    {
        ContainerRole.Anchor => (true, false, false),
        ContainerRole.Server => (false, true, false),
        ContainerRole.VolumeObservation or ContainerRole.VolumeInitialization => (true, false, true),
        _ => (false, false, false)
    };

    internal bool VolumeHelper => GetRoleSettings(Role).VolumeHelper && HasValidRole;

    /// <summary>Checks persisted profile flags and helper isolation against the recorded role.</summary>
    internal bool HasValidRole
    {
        get
        {
            var settings = GetRoleSettings(Role);
            return Container.Init == settings.Init && Container.Server == settings.Server
                && (!settings.VolumeHelper || Container.AnchorId is null)
                && (!Container.HistoricalServerUser || settings.Server)
                && (Container.BrandedLaunchDigest is null
                    ? !IsLocalManifest
                    : settings.Server && IsLocalManifest && Container.ImageId == Container.Image);
        }
    }

    private bool IsLocalManifest => AppSurfaceKeycloakImageReference.IsLocalManifest(Container.Image);

    internal bool ReadOnlyRoot => !Container.Server;
    internal int MemoryMiB => Container.Server ? 1024 : 512;
    internal string User => VolumeHelper ? "0:0"
        : Container.HistoricalServerUser && Container.Server ? HistoricalServerUser
        : UserId() + ":" + (Container.Server ? "0" : getgid().ToString(CultureInfo.InvariantCulture));

    /// <summary>Checks whether the qualified image can use its historical user for the observed volume.</summary>
    /// <remarks>The root must match. A present H2 database must also match, since the host user may have created it.</remarks>
    internal static bool CanUseHistoricalServerUser(KeycloakWorkerVolumeOwnership? ownership) =>
        ownership is
        {
            Uid: HistoricalServerUid, Gid: HistoricalServerGid,
            Database: null or { Uid: HistoricalServerUid, Gid: HistoricalServerGid }
        };

    /// <summary>Identifies environment keys supplied by the runtime profile for consumer workloads.</summary>
    internal static bool IsReservedWorkloadEnvironmentKey(string key) => RuntimeEnvironment.ContainsKey(key);

    /// <summary>Builds the create command for the already recorded intent.</summary>
    /// <remarks>Branded creation requires the original in-process binding. A persisted digest alone cannot launch.</remarks>
    internal string[] CreateArguments(string ownerId, bool disposableData, IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string>? environment, SupervisedKeycloakBrandedImage? brandedImage = null)
    {
        if (Container.BrandedLaunchDigest != brandedImage?.ExpectedLaunchDigest
            || brandedImage is not null && (!Container.Server || Container.Image != brandedImage.ManifestDigest
                || environment != brandedImage.Environment))
            throw new InvalidOperationException("The recorded server intent requires the same reviewed image and public links.");

        var command = new List<string> { "create", "--name", Container.Name, "--label", "appsurface.run=" + ownerId };
        if (!VolumeHelper) command.AddRange(["--label", "appsurface.supervised=1"]);
        command.AddRange(["--restart", RestartPolicy, "--cap-drop", DroppedCapabilities]);
        if (VolumeHelper && Role == ContainerRole.VolumeInitialization)
        {
            foreach (var capability in InitializationCapabilities) command.AddRange(["--cap-add", capability]);
        }
        command.AddRange(["--security-opt", SecurityOption, "--pids-limit", ProcessLimit.ToString(CultureInfo.InvariantCulture),
            "--memory", MemoryMiB.ToString(CultureInfo.InvariantCulture) + "m", "--user", User]);
        if (Container.Init) command.Add("--init");
        var (sharedMode, requiredNetwork, specifyNetwork) = GetNamespaceSettings();
        if (sharedMode is not null)
            command.AddRange(["--pid", sharedMode, "--network", sharedMode]);
        else if (specifyNetwork && requiredNetwork is not null)
            command.AddRange(["--network", requiredNetwork]);

        foreach (var port in Container.Ports) command.AddRange(["--publish", $"{PublishedHost}:{port}:{port}"]);
        if (ReadOnlyRoot) command.Add("--read-only");
        if (!VolumeHelper) command.AddRange(["--ulimit", "core=0", "--tmpfs", "/tmp:rw,mode=1777,size=256m"]);
        if (Container.Server && disposableData)
            command.AddRange(["--tmpfs", SupervisedKeycloakRunLayout.ServerDataDirectory + ":rw,mode=1777,size=256m"]);
        foreach (var mount in Container.Mounts)
            command.AddRange(["--mount", $"type={(mount.Volume ? "volume" : "bind")},source={mount.Source},target={mount.Target}"
                + (mount.Writable ? "" : ",readonly")]);

        if (!VolumeHelper)
            AddEnvironmentArguments(command, RuntimeEnvironment);
        if (Container.Server) command.AddRange(["--env", "JAVA_OPTS_KC_HEAP=-Xms128m -Xmx512m"]);
        if (Role == ContainerRole.Worker)
            command.AddRange(["--env", KeycloakWorkerProtocol.CertificateFileEnvironmentVariable + "=" + SupervisedKeycloakRunLayout.PublicCertificate.ContainerPath]);
        if (environment is not null)
            AddEnvironmentArguments(command, environment);

        var entrypoint = Container.Server ? brandedImage?.Entrypoint ?? "/opt/keycloak/bin/kc.sh" : "/usr/share/dotnet/dotnet";
        command.AddRange(["--entrypoint", entrypoint, Container.Image]);
        command.AddRange(arguments);
        return command.ToArray();
    }

    private static void AddEnvironmentArguments(List<string> command, IReadOnlyDictionary<string, string> environment)
    {
        foreach (var (key, value) in environment)
            command.AddRange(["--env", key + "=" + value]);
    }

    /// <summary>Checks one Docker observation against this recorded execution profile.</summary>
    /// <param name="proof">The observed profile from the exact container's inspect snapshot.</param>
    /// <returns>Whether the observed execution profile matches all recorded settings.</returns>
    internal bool Matches(SupervisedContainerProfileProof proof)
    {
        var observed = proof.Execution;
        if (!HasValidRole || observed.Image != Container.Image || observed.ImageId != Container.ImageId || observed.Privileged
            || Container.BrandedLaunchDigest != proof.BrandedLaunchDigest
            || observed.Init != Container.Init || observed.RestartPolicy != RestartPolicy
            || observed.ReadonlyRoot != ReadOnlyRoot || observed.User != User
            || !MatchesNamespace(observed) || !MatchesCapabilities(proof)
            || !proof.SecurityOptions.SequenceEqual([SecurityOption])
            || proof.ProcessLimit != ProcessLimit || proof.MemoryBytes != MemoryMiB * 1024L * 1024
            || proof.DeviceCount != 0)
            return false;

        return MatchesMounts(proof.Mounts) && MatchesPublishedPorts(proof.PortBindings);
    }

    /// <summary>Resolves the shared namespace and network requirement from the recorded container.</summary>
    /// <remarks>The anchor relies on Docker's default bridge at launch and requires bridge in the observation.</remarks>
    private (string? SharedMode, string? RequiredNetwork, bool SpecifyNetwork) GetNamespaceSettings()
    {
        if (VolumeHelper) return (null, IsolatedNetwork, true);

        var sharedMode = Container.AnchorId is { } anchor ? "container:" + anchor : null;
        return (sharedMode, Role == ContainerRole.Anchor ? AnchorNetwork : null, false);
    }

    /// <summary>Checks observed namespace settings against the persisted topology.</summary>
    private bool MatchesNamespace(SupervisedContainerExecutionSettings observed)
    {
        var (sharedMode, requiredNetwork, _) = GetNamespaceSettings();
        var pidMatches = sharedMode is null ? observed.PidMode is "" or "private" : observed.PidMode == sharedMode;
        return pidMatches
            && (sharedMode is null || observed.NetworkMode == sharedMode)
            && (requiredNetwork is null || observed.NetworkMode == requiredNetwork);
    }

    /// <summary>Checks the observed dropped capabilities and the initialization-only additions.</summary>
    private bool MatchesCapabilities(SupervisedContainerProfileProof observed)
    {
        var added = observed.CapAdd;
        if (!observed.CapDrop.SequenceEqual([DroppedCapabilities]))
            return false;
        return VolumeHelper && Role == ContainerRole.VolumeInitialization
            ? added is not null
                && added.Order().SequenceEqual(InitializationCapabilities.Select(value => "CAP_" + value))
            : added is null || added.Length == 0;
    }

    private bool MatchesMounts(SupervisedObservedMount[] actualMounts)
    {
        if (actualMounts.Length != Container.Mounts.Length) return false;
        var remaining = Container.Mounts.ToDictionary(value => value.Target, StringComparer.Ordinal);
        foreach (var mount in actualMounts)
        {
            if (mount.Destination is null || !remaining.Remove(mount.Destination, out var declared)
                || mount.Type != (declared.Volume ? "volume" : "bind")
                || mount.Writable != declared.Writable
                || !MountSourceMatches(declared, declared.Volume ? mount.Name : mount.Source))
                return false;
        }
        return remaining.Count == 0;
    }

    private bool MatchesPublishedPorts(SupervisedObservedPortBinding[] ports)
    {
        if (ports.Length != Container.Ports.Length) return false;
        foreach (var port in Container.Ports)
        {
            var binding = ports.LastOrDefault(value => value.Name == port + "/tcp");
            if (binding?.Mappings is not { Length: 1 } mappings || mappings[0].HostIp != PublishedHost
                || mappings[0].HostPort != port.ToString(CultureInfo.InvariantCulture))
                return false;
        }
        return true;
    }

    /// <summary>Accepts Docker Desktop's VM prefix only for the read-only theme or isolated database reader bind.</summary>
    internal static bool MountSourceMatches(OwnedMount declared, string? observed) =>
        observed == declared.Source
        || !declared.Volume && !declared.Writable
            && (declared.Target == SupervisedPostgresDependency.ReaderTarget
                || declared.Target.StartsWith(AppSurfaceKeycloakThemeRegistrationState.ContainerDirectoryPrefix, StringComparison.Ordinal))
            && observed == "/host_mnt" + declared.Source;

    internal static string UserId() => getuid().ToString(CultureInfo.InvariantCulture);

    [DllImport("libSystem.B.dylib")] private static extern uint getuid();
    [DllImport("libSystem.B.dylib")] private static extern uint getgid();
}
