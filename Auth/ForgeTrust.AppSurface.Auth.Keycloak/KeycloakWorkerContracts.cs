using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ForgeTrust.AppSurface.Auth.Keycloak;

/// <summary>Names the worker input role used when applying its character-count bound.</summary>
internal enum KeycloakWorkerInputRole
{
    AdministratorUsername,
    AdministratorPassword,
    ClientSecret,
    BrokerSecret,
    WorkloadPrivateInput
}

/// <summary>Stable command, environment, and timing contracts shared by the Keycloak host and its package-owned worker.</summary>
/// <remarks>These values cross a process boundary and must remain compatible with existing callers.</remarks>
internal static class KeycloakWorkerProtocol
{
    /// <summary>Maximum administrator username length, measured in UTF-16 code units.</summary>
    internal const int MaximumAdminUsernameCharacters = 256;

    /// <summary>Existing maximum for passwords, secrets, and workload private input values in UTF-16 code units.</summary>
    internal const int MaximumCredentialCharacters = 4096;

    /// <summary>Maximum identity provider profiles accepted by reconciliation and covered by the bindings budget.</summary>
    internal const int MaximumProviderProfiles = 16;

    /// <summary>Worst-case JSON escaping size for one UTF-16 code unit in UTF-8 output.</summary>
    internal const int MaximumJsonEscapedBytesPerUtf16CodeUnit = 6;

    /// <summary>Metadata allowance retained by the worker bindings reader.</summary>
    internal const int WorkerBindingsMetadataBytes = 56 * 1024;

    /// <summary>UTF-8 JSON byte limit for the credential bindings declaration.</summary>
    /// <remarks>The historical envelope reserves the general credential limit for all 19 possible values.</remarks>
    internal const int MaximumSerializedWorkerBindingsBytes =
        (MaximumProviderProfiles + 3) * MaximumCredentialCharacters * MaximumJsonEscapedBytesPerUtf16CodeUnit
        + WorkerBindingsMetadataBytes;

    /// <summary>UTF-8 JSON byte limit for the sealed-memory client anchor input.</summary>
    internal const int MaximumSerializedMemoryAnchorInputBytes = 32 * 1024;

    /// <summary>UTF-8 JSON byte limit for the published client credential reference.</summary>
    internal const int MaximumSerializedCredentialReferenceBytes = 16 * 1024;

    /// <summary>UTF-8 JSON byte limit for the realm reconciliation declaration.</summary>
    internal const int MaximumSerializedRealmDeclarationBytes = 1024 * 1024;

    /// <summary>Returns the UTF-16 code-unit limit for the specified worker input role.</summary>
    internal static int MaximumCharacters(KeycloakWorkerInputRole role) => role switch
    {
        KeycloakWorkerInputRole.AdministratorUsername => MaximumAdminUsernameCharacters,
        KeycloakWorkerInputRole.AdministratorPassword
            or KeycloakWorkerInputRole.ClientSecret
            or KeycloakWorkerInputRole.BrokerSecret
            or KeycloakWorkerInputRole.WorkloadPrivateInput => MaximumCredentialCharacters,
        _ => throw new ArgumentOutOfRangeException(nameof(role))
    };

    /// <summary>Starts the packaged legacy realm-ready verification mode.</summary>
    internal const string RealmReady = "--appsurface-keycloak-realm-ready";

    /// <summary>Checks the localhost and IPv4 loopback hosts supported by the AppHost and its legacy readiness worker.</summary>
    internal static bool IsSupportedLoopbackHost(string host) =>
        string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
        || string.Equals(host, "127.0.0.1", StringComparison.Ordinal);

    /// <summary>Names the nonsecret inputs projected by the legacy AppHost gate and read by its worker.</summary>
    internal static class RealmReadyEnvironment
    {
        internal const string Authority = "APPSURFACE_KEYCLOAK_REALM_READY_AUTHORITY";
        internal const string CallbackPath = "APPSURFACE_KEYCLOAK_REALM_READY_CALLBACK_PATH";
        internal const string ClientId = "APPSURFACE_KEYCLOAK_REALM_READY_CLIENT_ID";
        internal const string LoginThemeName = "APPSURFACE_KEYCLOAK_REALM_READY_LOGIN_THEME_NAME";
        internal const string PostLogoutRedirectUris = "APPSURFACE_KEYCLOAK_REALM_READY_POST_LOGOUT_REDIRECT_URIS";
        internal const string RealmImportDirectory = "APPSURFACE_KEYCLOAK_REALM_READY_REALM_IMPORT_DIRECTORY";
        internal const string RedirectUris = "APPSURFACE_KEYCLOAK_REALM_READY_REDIRECT_URIS";
        internal const string SeededUserNames = "APPSURFACE_KEYCLOAK_REALM_READY_SEEDED_USER_NAMES";
        internal const string SignedOutCallbackPath = "APPSURFACE_KEYCLOAK_REALM_READY_SIGNED_OUT_CALLBACK_PATH";
    }

    /// <summary>Starts the realm-reconciliation worker mode.</summary>
    internal const string Reconcile = "--appsurface-keycloak-reconcile";

    /// <summary>Execution budget for reconciliation and for admitting retries inside the reconciler.</summary>
    internal static readonly TimeSpan ReconciliationTimeout = TimeSpan.FromSeconds(120);

    /// <summary>Additional time the host allows for the worker to publish its receipt and exit.</summary>
    internal static readonly TimeSpan ReconciliationReceiptAllowance = TimeSpan.FromSeconds(5);

    /// <summary>Starts the fenced memory-anchor worker mode.</summary>
    internal const string FencedMemoryAnchor = "--appsurface-keycloak-fenced-memory-anchor";

    /// <summary>Starts the credential-free owner-fence worker mode.</summary>
    internal const string OwnerFence = "--appsurface-keycloak-owner-fence";

    /// <summary>Initializes an empty volume with a UID and the supervised observer's JSON root identity.</summary>
    /// <remarks>The legacy fixture retains the UID-only form.</remarks>
    internal const string InitializeVolume = "--appsurface-keycloak-initialize-volume";

    /// <summary>Reads the Keycloak volume incarnation.</summary>
    internal const string VolumeIncarnation = "--appsurface-keycloak-volume-incarnation";

    /// <summary>Reads Keycloak volume and database ownership metadata.</summary>
    internal const string VolumeOwnership = "--appsurface-keycloak-volume-ownership";

    /// <summary>Defines the JSON contract for writing and reading observer output and the initializer's root argument.</summary>
    /// <remarks>
    /// The host and worker must reject missing constructor arguments and duplicate or unknown properties.
    /// Durable recovery markers have their own compatibility policy.
    /// </remarks>
    internal static readonly JsonSerializerOptions VolumeMetadataJson = new()
    {
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    /// <summary>Names the environment variable containing the PEM for the expected server certificate.</summary>
    internal const string CertificateFileEnvironmentVariable = "APPSURFACE_KEYCLOAK_CA_CERTIFICATE_FILE";

    /// <summary>Returns the listening marker path by appending its suffix to a ready path or leaf.</summary>
    internal static string ListeningMarkerPath(string readyPath) => readyPath + ".listening";

    private const int OwnerIdLength = 32;

    /// <summary>Bytes in a GUID <c>N</c> owner identifier followed by a newline.</summary>
    internal const int OwnerHeartbeatFrameLength = OwnerIdLength + 1;

    /// <summary>Single byte sent by the anchor after accepting an owner heartbeat.</summary>
    internal const byte OwnerHeartbeatAcknowledgement = (byte)'R';

    /// <summary>Inclusive lower bound for ports used by either heartbeat endpoint.</summary>
    internal const int MinimumOwnerHeartbeatPort = 1025;

    /// <summary>Inclusive upper bound for ports used by either heartbeat endpoint.</summary>
    internal const int MaximumOwnerHeartbeatPort = 65535;

    /// <summary>Default time budget for each endpoint to complete a heartbeat protocol operation.</summary>
    internal static readonly TimeSpan OwnerHeartbeatOperationTimeout = TimeSpan.FromSeconds(8);

    /// <summary>Checks the port range shared by the heartbeat client and listener.</summary>
    internal static bool IsOwnerHeartbeatPort(int port) => port is >= MinimumOwnerHeartbeatPort and <= MaximumOwnerHeartbeatPort;

    /// <summary>Checks for an exact, unpadded GUID <c>N</c> owner identifier without normalizing its case.</summary>
    /// <remarks>The heartbeat wire format and both credential custody profiles use the same identifier text.</remarks>
    internal static bool IsOwnerId(string? ownerId) =>
        ownerId is { Length: OwnerIdLength } && Guid.TryParseExact(ownerId, "N", out _);

    /// <summary>Encodes an already validated owner identifier verbatim with its ASCII newline terminator.</summary>
    internal static byte[] EncodeOwnerHeartbeatFrame(string ownerId) => Encoding.ASCII.GetBytes(ownerId + "\n");
}

/// <summary>Shares the positional reconciliation command between the host launcher and the worker dispatcher.</summary>
/// <param name="DesiredPath">The public desired realm declaration.</param>
/// <param name="BindingsPath">The private runtime bindings.</param>
/// <param name="ResultPath">The destination for the reconciliation receipt.</param>
internal sealed record KeycloakReconcileCommand(string DesiredPath, string BindingsPath, string ResultPath)
{
    /// <summary>Writes the mode flag followed by the desired declaration, bindings, and receipt paths.</summary>
    internal string[] ToArguments() => [KeycloakWorkerProtocol.Reconcile, DesiredPath, BindingsPath, ResultPath];

    /// <summary>Reads the exact reconciliation argument layout. A different flag or argument count returns null.</summary>
    internal static KeycloakReconcileCommand? ParseArguments(ReadOnlySpan<string> args) => args switch
    {
        [KeycloakWorkerProtocol.Reconcile, var desired, var bindings, var result] => new(desired, bindings, result),
        _ => null
    };
}

/// <summary>Shares the argument layout of the two fenced worker modes across the host and the worker.</summary>
/// <param name="ReadyPath">The path used for the listening marker and, when present, the credential reference.</param>
/// <param name="Port">The local heartbeat port. The listener validates the allowed range before binding.</param>
/// <param name="OwnerId">The exact owner identifier carried by the heartbeat.</param>
/// <param name="InputPath">The private credential declaration path. A null path selects the credential-free fence.</param>
internal sealed record KeycloakOwnerFenceCommand(string ReadyPath, int Port, string OwnerId, string? InputPath = null)
{
    /// <summary>Writes the worker arguments, starting with the mode flag and using an invariant port number.</summary>
    internal string[] ToArguments()
    {
        var port = Port.ToString(CultureInfo.InvariantCulture);
        return InputPath is null
            ? [KeycloakWorkerProtocol.OwnerFence, ReadyPath, port, OwnerId]
            : [KeycloakWorkerProtocol.FencedMemoryAnchor, InputPath, ReadyPath, port, OwnerId];
    }

    /// <summary>Reads the exact argument shape for either fenced mode. A different flag or argument count returns null.</summary>
    /// <exception cref="FormatException">The port in a recognized command is malformed.</exception>
    /// <exception cref="OverflowException">The port in a recognized command is outside the integer range.</exception>
    internal static KeycloakOwnerFenceCommand? ParseArguments(ReadOnlySpan<string> args) => args switch
    {
        [KeycloakWorkerProtocol.OwnerFence, var ready, var port, var owner]
            => new(ready, int.Parse(port, CultureInfo.InvariantCulture), owner),
        [KeycloakWorkerProtocol.FencedMemoryAnchor, var input, var ready, var port, var owner]
            => new(ready, int.Parse(port, CultureInfo.InvariantCulture), owner, input),
        _ => null
    };
}

/// <summary>Private JSON declaration shared by the host-side stager and the sealed-memory anchor.</summary>
internal sealed record KeycloakMemoryAnchorInput(string RunId, string Authority, string ClientId, string ClientSecret)
{
    /// <summary>Returns the contract type name without printing the credential or run metadata.</summary>
    public override string ToString() => nameof(KeycloakMemoryAnchorInput);
}

/// <summary>JSON bindings shared by the package-owned Keycloak worker and its host-side stager.</summary>
internal sealed record KeycloakWorkerBindings(
    string BaseAddress,
    string AdminUsername,
    string AdminPassword,
    string? ClientSecret,
    string? CaptureRoot,
    string? CaptureRunId,
    ImmutableDictionary<string, string>? BrokerSecrets)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public KeycloakClientCredentialReference? ClientCredentialReference { get; init; }
    public string? ClientCredentialReferenceFile { get; init; }
    public string? ExpectedCaptureRunId { get; init; }

    /// <summary>Creates the supervised wire declaration with a sealed-memory reference file for confidential clients.</summary>
    /// <remarks>A public client passes no reference file. The run ID is written only when the file is present.</remarks>
    internal static KeycloakWorkerBindings ForSupervised(
        string baseAddress, string adminUsername, string adminPassword,
        ImmutableDictionary<string, string> brokerSecrets, string? clientReferenceFile, string runId) =>
        new(baseAddress, adminUsername, adminPassword, null, null, null, brokerSecrets)
        {
            ClientCredentialReferenceFile = clientReferenceFile,
            ExpectedCaptureRunId = clientReferenceFile is null ? null : runId
        };

    /// <summary>Rejects a partial legacy capture identity during worker configuration.</summary>
    internal void ValidateCapturePair()
    {
        if ((CaptureRoot is null) != (CaptureRunId is null)) throw new InvalidDataException();
    }

    /// <summary>Selects the sole credential source allowed by the client mode and wire fields without reading it.</summary>
    /// <remarks>Reference identity and custody are verified by the worker when it reads the selected source.</remarks>
    internal KeycloakClientCredentialSource SelectClientSource(bool confidential) =>
        (confidential, ClientSecret, CaptureRoot, CaptureRunId, ClientCredentialReference, ClientCredentialReferenceFile) switch
        {
            (false, null, null, null, null, null) => new KeycloakClientCredentialSource.None(),
            (true, { } secret, null, null, null, null) => new KeycloakClientCredentialSource.Inline(secret),
            (true, null, { } root, { } runId, null, null) => new KeycloakClientCredentialSource.Capture(root, runId),
            (true, null, null, null, { } reference, null) => new KeycloakClientCredentialSource.Reference(reference, ExpectedCaptureRunId),
            (true, null, null, null, null, { } file) => new KeycloakClientCredentialSource.ReferenceFile(file, ExpectedCaptureRunId),
            _ => throw new InvalidDataException()
        };

    /// <summary>Returns the fixed contract type name without exposing credentials or capture metadata.</summary>
    public override string ToString() => nameof(KeycloakWorkerBindings);
}

/// <summary>Identifies a selected wire source without performing credential I/O.</summary>
/// <remarks>These values can contain secrets or private metadata and must never print their contents.</remarks>
internal abstract class KeycloakClientCredentialSource
{
    private KeycloakClientCredentialSource() { }

    /// <summary>Returns a fixed value without exposing source contents.</summary>
    public sealed override string ToString() => nameof(KeycloakClientCredentialSource);

    /// <summary>No credential is supplied for a public client.</summary>
    internal sealed class None : KeycloakClientCredentialSource { }

    /// <summary>Legacy inline credential.</summary>
    internal sealed class Inline(string secret) : KeycloakClientCredentialSource
    {
        internal string Secret { get; } = secret;
    }

    /// <summary>Legacy capture directory and run identity.</summary>
    internal sealed class Capture(string root, string runId) : KeycloakClientCredentialSource
    {
        internal string Root { get; } = root;
        internal string RunId { get; } = runId;
    }

    /// <summary>Inline credential reference metadata.</summary>
    internal sealed class Reference(KeycloakClientCredentialReference reference, string? expectedRunId) : KeycloakClientCredentialSource
    {
        internal KeycloakClientCredentialReference Value { get; } = reference;
        internal string? ExpectedRunId { get; } = expectedRunId;
    }

    /// <summary>Path to protected credential reference metadata.</summary>
    internal sealed class ReferenceFile(string path, string? expectedRunId) : KeycloakClientCredentialSource
    {
        internal string Path { get; } = path;
        internal string? ExpectedRunId { get; } = expectedRunId;
    }
}

/// <summary>Metadata-only volume owner response emitted by the realm-ready worker.</summary>
internal sealed record KeycloakWorkerVolumeOwnership(
    KeycloakVolumeIncarnation? Incarnation,
    uint Uid,
    uint Gid,
    [property: JsonRequired] KeycloakWorkerDatabaseOwnership? Database);

/// <summary>UID and GID of the pinned H2 database file, or null when the database is absent.</summary>
internal sealed record KeycloakWorkerDatabaseOwnership(
    [property: JsonRequired] uint Uid,
    [property: JsonRequired] uint Gid);
