using System.Diagnostics.CodeAnalysis;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using ForgeTrust.AppSurface.Evidence.Supervision;

namespace ForgeTrust.AppSurface.Evidence.Contracts;

/// <summary>Protected Linux launcher facts delivered over a root-owned credential-checked control channel.</summary>
/// <remarks>
/// This provisional internal schema is not an envelope, portable receipt or public provider registration.
/// BrokerPid and DescriptorPath retain actual launcher metadata; only ConnectAsync binds the PID to a root peer.
/// The empty Observation worker accepts the version 1 descriptor only.
/// All parsed path/profile/producer lists are defensively copied and wrapped read-only.
/// </remarks>
internal sealed record EvidenceLinuxWorkerDescriptor(
    string Schema,
    string RunId,
    int WorkerPid,
    uint WorkerUid,
    uint WorkerGid,
    uint SubjectUid,
    uint SubjectGid,
    string Unit,
    string Cgroup,
    DateTimeOffset JobDeadlineUtc,
    string ToolRoot,
    string SubjectRoot,
    string OutputParent,
    string OutputSlot,
    string DotnetPath,
    string TestOutputRoot,
    string PolicyFile,
    string Mode,
    string SocketPath,
    string EntrySha256,
    string BaseRevision,
    string SubjectRevision,
    string WorkflowIdentity,
    string Provider,
    string Platform,
    string ProofDigest,
    string PolicySha256,
    EvidenceLinuxArtifactIdentity OutputParentIdentity,
    IReadOnlyList<string> ObservationProfileIds,
    IReadOnlyList<string> ObservationProducerIds,
    IReadOnlyList<string> Paths,
    int AdmissionSeconds,
    int StartSeconds,
    int CollectionSeconds,
    int CleanupSeconds,
    int StoppingSeconds,
    string? DiffFile = null,
    string? Solution = null,
    string? DiffSha256 = null,
    int BrokerPid = 0,
    string? DescriptorPath = null);

/// <summary>Talks to the independently armed, root-owned systemd launcher through a credential-checked Unix socket.</summary>
/// <remarks>
/// The broker supplies protected facts and owns the workload. This client exposes only empty Observation
/// lifecycle operations. Admission closure is local and irreversible. Stop and wait use fresh connections,
/// and a timeout is never an exit acknowledgement.
/// </remarks>
internal sealed partial class EvidenceLinuxWorkerSupervisor : IEvidenceExecutionSupervisor
{
    private const int MaximumResponseBytes = 3 * 1024 * 1024;

    /// <summary>Checks the root broker peer and validates its single worker/run descriptor before callbacks.</summary>
    internal static async Task<EvidenceLinuxWorkerSupervisor> ConnectAsync(string socketPath, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsLinux()) throw new EvidenceAdmissionException("ASEVD402", "Linux worker supervision is unavailable on this platform.");
        ArgumentException.ThrowIfNullOrWhiteSpace(socketPath);
        if (!Path.IsPathFullyQualified(socketPath) || socketPath.Length > 100)
            throw new EvidenceAdmissionException("ASEVD402", "The protected control channel is invalid.");
        using var handshakeDeadline = new CancellationTokenSource(EvidenceRunBudgetLimits.Admission);
        using var handshakeCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, handshakeDeadline.Token);
        var handshakeStarted = TimeProvider.System.GetTimestamp();
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        int brokerPid;
        EvidenceLinuxWorkerDescriptor descriptor;
        TimeSpan allowance;
        long allowanceSampledAt;
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), handshakeCancellation.Token).ConfigureAwait(false);
            brokerPid = RequireRootPeer(socket);
            (descriptor, allowance, allowanceSampledAt) = await ReadAuthenticatedReadyAsync(socket, socketPath, brokerPid,
                handshakeStarted, handshakeDeadline, handshakeCancellation.Token, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (handshakeDeadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new EvidenceAdmissionException("ASEVD402", "Protected worker authentication exceeded its admission deadline.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new EvidenceAdmissionException("ASEVD402", "Protected worker preparation or admission exceeded its original allowance.");
        }
        catch (EvidenceAdmissionException error) { throw NormalizeWorkerHandshakeFailure(error); }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException
            or FormatException or OverflowException)
        { throw NormalizeWorkerHandshakeFailure(error); }

        return new EvidenceLinuxWorkerSupervisor(socketPath, brokerPid, descriptor, allowanceSampledAt, allowance);
    }

    /// <summary>Preserves a host-selected channel diagnostic and normalizes malformed handshake failures.</summary>
    /// <param name="error">Failure from the credential or bounded ready-response checks.</param>
    /// <returns>The original ASEVD402 admission exception, or a fixed ASEVD402 with no supplied values or inner error.</returns>
    /// <remarks>This data-only helper authenticates no peer and creates no supervisor or admission capability.</remarks>
    internal static EvidenceAdmissionException NormalizeWorkerHandshakeFailure(Exception error) =>
        error is EvidenceAdmissionException admission && admission.Code == "ASEVD402"
            ? admission : InvalidWorkerDescriptor();

    /// <summary>Parses a closed version 1 descriptor as immutable data, without authenticating a peer or issuing admission.</summary>
    /// <param name="facts">Root descriptor object with actual launcher fields, including broker PID and descriptor path.</param>
    /// <returns>Bounded metadata; only ConnectAsync can construct an armed supervisor after runtime binding.</returns>
    /// <exception cref="EvidenceAdmissionException">Fixed ASEVD402 for malformed, ambiguous or unsupported metadata.</exception>
    internal static EvidenceLinuxWorkerDescriptor ParseWorkerDescriptor(JsonElement facts)
    {
        WorkerRequire(facts.ValueKind == JsonValueKind.Object);
        WorkerRequire(Encoding.UTF8.GetByteCount(facts.GetRawText()) <= MaximumResponseBytes);
        WorkerRequire(facts.TryGetProperty("schema", out var schemaValue));
        var schema = WorkerText(schemaValue, 128);
        WorkerRequire(schema == "evidence-worker-linux-v1");
        var required = new[] { "schema", "run_id", "worker_pid", "broker_pid", "worker_uid", "worker_gid", "subject_uid", "subject_gid",
            "unit", "cgroup", "job_deadline_utc", "tool_root", "subject_root", "output_parent", "output_slot", "dotnet_path", "test_output_root",
            "policy_file", "mode", "socket_path", "descriptor_path", "entry_sha256", "base_revision", "subject_revision", "workflow_identity",
            "provider", "platform", "proof_digest", "policy_sha256", "output_parent_identity", "observation_profile_ids", "observation_producer_ids",
            "paths", "admission_seconds", "start_seconds", "collection_seconds", "cleanup_seconds", "stopping_seconds" };
        WorkerObject(facts, required, ["diff_file", "diff_sha256", "solution"]);
        var workerUid = WorkerUInt(facts, "worker_uid"); var workerGid = WorkerUInt(facts, "worker_gid");
        var subjectUid = WorkerUInt(facts, "subject_uid"); var subjectGid = WorkerUInt(facts, "subject_gid");
        WorkerRequire(workerUid > 0 && workerGid > 0 && subjectUid > 0 && subjectGid > 0
            && workerUid != subjectUid && workerGid != subjectGid);
        var descriptor = new EvidenceLinuxWorkerDescriptor(
            Schema: schema,
            RunId: WorkerString(facts, "run_id", 256),
            WorkerPid: WorkerInt(facts, "worker_pid", 1, int.MaxValue),
            WorkerUid: workerUid,
            WorkerGid: workerGid,
            SubjectUid: subjectUid,
            SubjectGid: subjectGid,
            Unit: WorkerString(facts, "unit", 128),
            Cgroup: WorkerString(facts, "cgroup", 256),
            JobDeadlineUtc: WorkerDate(facts, "job_deadline_utc"),
            ToolRoot: WorkerPath(facts, "tool_root"),
            SubjectRoot: WorkerPath(facts, "subject_root"),
            OutputParent: WorkerPath(facts, "output_parent"),
            OutputSlot: WorkerString(facts, "output_slot", 96),
            DotnetPath: WorkerPath(facts, "dotnet_path"),
            TestOutputRoot: WorkerPath(facts, "test_output_root"),
            PolicyFile: WorkerPath(facts, "policy_file"),
            Mode: WorkerString(facts, "mode", 32),
            SocketPath: WorkerPath(facts, "socket_path", 100),
            EntrySha256: WorkerHash(facts, "entry_sha256"),
            BaseRevision: WorkerString(facts, "base_revision", 256),
            SubjectRevision: WorkerString(facts, "subject_revision", 256),
            WorkflowIdentity: WorkerString(facts, "workflow_identity", 256),
            Provider: WorkerString(facts, "provider", 128),
            Platform: WorkerString(facts, "platform", 128),
            ProofDigest: WorkerString(facts, "proof_digest", 64, allowEmpty: true),
            PolicySha256: WorkerHash(facts, "policy_sha256"),
            OutputParentIdentity: ReadParentIdentity(facts.GetProperty("output_parent_identity")),
            ObservationProfileIds: WorkerStrings(facts, "observation_profile_ids", 32, identifiers: true),
            ObservationProducerIds: WorkerStrings(facts, "observation_producer_ids", 32, identifiers: true),
            Paths: WorkerStrings(facts, "paths", 4096, identifiers: false),
            AdmissionSeconds: WorkerInt(facts, "admission_seconds", 1, SupervisionTimeLimits.AdmissionSeconds),
            StartSeconds: WorkerInt(facts, "start_seconds", 1, SupervisionTimeLimits.StartSeconds),
            CollectionSeconds: WorkerInt(facts, "collection_seconds", 1, SupervisionTimeLimits.CollectionSeconds),
            CleanupSeconds: WorkerInt(facts, "cleanup_seconds", 1, SupervisionTimeLimits.CleanupSeconds),
            StoppingSeconds: WorkerInt(facts, "stopping_seconds", 1, SupervisionTimeLimits.StoppingSeconds),
            DiffFile: WorkerOptionalPath(facts, "diff_file"),
            Solution: WorkerOptionalPath(facts, "solution"),
            DiffSha256: WorkerOptionalHash(facts, "diff_sha256"),
            BrokerPid: WorkerInt(facts, "broker_pid", 1, int.MaxValue),
            DescriptorPath: WorkerPath(facts, "descriptor_path"));
        var runParts = descriptor.RunId.Split('/');
        WorkerRequire(runParts.Length == 2 && runParts.All(static item => WorkerName(item, 128))
            && WorkerName(descriptor.Unit, 128) && descriptor.Unit.EndsWith(".service", StringComparison.Ordinal)
            && descriptor.Cgroup == "/system.slice/" + descriptor.Unit && WorkerName(descriptor.OutputSlot, 96));
        WorkerRequire(descriptor.BrokerPid != descriptor.WorkerPid && descriptor.Provider == "github-actions" && descriptor.Platform == "linux-x64"
            && descriptor.Mode == "observation" && descriptor.StoppingSeconds <= descriptor.CleanupSeconds
            && descriptor.ProofDigest.Length == 0 && descriptor.ObservationProducerIds.Count == 0
            && descriptor.Solution is null);
        WorkerRequire(!WorkerRootsOverlap(descriptor.ToolRoot, descriptor.SubjectRoot)
            && !WorkerRootsOverlap(descriptor.ToolRoot, descriptor.OutputParent) && !WorkerRootsOverlap(descriptor.SubjectRoot, descriptor.OutputParent)
            && Contained(descriptor.ToolRoot, descriptor.PolicyFile)
            && (descriptor.DiffFile is null ? descriptor.DiffSha256 is null : descriptor.DiffSha256 is not null && Contained(descriptor.ToolRoot, descriptor.DiffFile)));
        var descriptorPath = descriptor.DescriptorPath!;
        var separator = descriptorPath.LastIndexOf('/');
        var controlRoot = descriptorPath[..separator];
        WorkerRequire(controlRoot.Length > 0 && descriptorPath[(separator + 1)..] == "worker-control.json"
            && descriptor.SocketPath == controlRoot + "/broker/control.sock"
            && !WorkerRootsOverlap(controlRoot, descriptor.ToolRoot) && !WorkerRootsOverlap(controlRoot, descriptor.SubjectRoot)
            && !WorkerRootsOverlap(controlRoot, descriptor.OutputParent));
        WorkerRequire(descriptor.OutputParentIdentity.Uid == workerUid && descriptor.OutputParentIdentity.Gid == workerGid);
        return descriptor;
    }

    /// <summary>Parses the closed ready success wrapper and frozen allowance as data only.</summary>
    /// <param name="response">Exact ok/descriptor/job_remaining_seconds wrapper.</param>
    /// <returns>Positive finite allowance at most one hour; does not reset the handshake timestamp.</returns>
    internal static TimeSpan ParseWorkerRemainingAllowance(JsonElement response)
    {
        WorkerObject(response, ["ok", "descriptor", "job_remaining_seconds"], []);
        WorkerRequire(response.GetProperty("ok").ValueKind == JsonValueKind.True && response.GetProperty("descriptor").ValueKind == JsonValueKind.Object);
        var number = response.GetProperty("job_remaining_seconds");
        WorkerRequire(number.ValueKind == JsonValueKind.Number && number.TryGetDouble(out var seconds)
            && double.IsFinite(seconds) && seconds is > 0 and <= SupervisionTimeLimits.JobSeconds);
        var allowance = TimeSpan.FromSeconds(number.GetDouble());
        WorkerRequire(allowance > TimeSpan.Zero);
        return allowance;
    }

    private static bool Contained(string root, string file) => file.StartsWith(root.TrimEnd('/') + "/", StringComparison.Ordinal);

    private static EvidenceLinuxArtifactIdentity ReadParentIdentity(JsonElement identity)
    {
        WorkerObject(identity, ["device_major", "device_minor", "inode", "uid", "gid"], []);
        var inode = identity.GetProperty("inode");
        WorkerRequire(inode.ValueKind == JsonValueKind.Number && inode.TryGetUInt64(out var number) && number > 0);
        return new(WorkerUInt(identity, "device_major"), WorkerUInt(identity, "device_minor"), inode.GetUInt64(),
            WorkerUInt(identity, "uid"), WorkerUInt(identity, "gid"));
    }

    private static void WorkerObject(JsonElement value, IReadOnlyList<string> required, IReadOnlyList<string> optional)
    {
        WorkerRequire(value.ValueKind == JsonValueKind.Object);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in value.EnumerateObject())
            WorkerRequire(names.Add(property.Name) && (required.Contains(property.Name, StringComparer.Ordinal)
                || optional.Contains(property.Name, StringComparer.Ordinal)));
        WorkerRequire(required.All(name => value.TryGetProperty(name, out _)));
    }

    private static string WorkerText(JsonElement value, int maximum, bool allowEmpty = false)
    {
        WorkerRequire(value.ValueKind == JsonValueKind.String);
        var text = value.GetString();
        WorkerRequire(text is not null && text.Length <= maximum && (allowEmpty || !string.IsNullOrWhiteSpace(text)) && !text.Any(char.IsControl));
        return text;
    }
    private static string WorkerString(JsonElement value, string name, int maximum, bool allowEmpty = false) =>
        WorkerText(value.GetProperty(name), maximum, allowEmpty);
    private static int WorkerInt(JsonElement value, string name, int minimum, int maximum)
    {
        var item = value.GetProperty(name); WorkerRequire(item.ValueKind == JsonValueKind.Number
            && item.TryGetInt32(out var number) && number >= minimum && number <= maximum);
        return item.GetInt32();
    }
    private static uint WorkerUInt(JsonElement value, string name)
    {
        var item = value.GetProperty(name); WorkerRequire(item.ValueKind == JsonValueKind.Number && item.TryGetUInt32(out _));
        return item.GetUInt32();
    }
    private static DateTimeOffset WorkerDate(JsonElement value, string name)
    {
        var item = value.GetProperty(name); WorkerRequire(item.ValueKind == JsonValueKind.String && item.TryGetDateTimeOffset(out _));
        return item.GetDateTimeOffset();
    }
    private static string WorkerHash(JsonElement value, string name)
    {
        var hash = WorkerString(value, name, 64); WorkerRequire(WorkerLowerHash(hash)); return hash;
    }
    private static string? WorkerOptionalHash(JsonElement value, string name) =>
        !value.TryGetProperty(name, out var item) || item.ValueKind == JsonValueKind.Null ? null : WorkerHash(value, name);
    private static string? WorkerOptionalPath(JsonElement value, string name) =>
        !value.TryGetProperty(name, out var item) || item.ValueKind == JsonValueKind.Null ? null : WorkerPath(value, name);
    private static string WorkerPath(JsonElement value, string name, int maximumBytes = 4095)
    {
        var path = WorkerString(value, name, maximumBytes);
        WorkerRequire(path.Length > 1 && path[0] == '/' && !path.Contains('\\') && Encoding.UTF8.GetByteCount(path) <= maximumBytes
            && WorkerSegments(path[1..]));
        return path;
    }
    private static IReadOnlyList<string> WorkerStrings(JsonElement value, string name, int maximum, bool identifiers)
    {
        var array = value.GetProperty(name); WorkerRequire(array.ValueKind == JsonValueKind.Array && array.GetArrayLength() <= maximum);
        var values = array.EnumerateArray().Select(item => WorkerText(item, identifiers ? 96 : 4095)).ToArray();
        WorkerRequire(values.Distinct(StringComparer.Ordinal).Count() == values.Length);
        WorkerRequire(values.All(item => identifiers ? WorkerName(item, 96) : item[0] != '/' && !item.Contains('\\')
            && Encoding.UTF8.GetByteCount(item) <= 4095 && WorkerSegments(item)));
        return Array.AsReadOnly(values);
    }
    private static bool WorkerName(string value, int maximum) => value.Length is > 0 && value.Length <= maximum
        && char.IsAsciiLetterOrDigit(value[0]) && value.All(static item => char.IsAsciiLetterOrDigit(item) || item is '.' or '_' or '-');
    private static bool WorkerSegments(string value) => value.Split('/').All(static part => part.Length > 0 && part is not "." and not "..");
    private static bool WorkerLowerHash(string value) => value is { Length: 64 }
        && value.All(static item => item is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static bool WorkerRootsOverlap(string left, string right) => left == right || Contained(left, right) || Contained(right, left);
    private static void WorkerRequire([DoesNotReturnIf(false)] bool condition) { if (!condition) throw InvalidWorkerDescriptor(); }
    private static EvidenceAdmissionException InvalidWorkerDescriptor() => new("ASEVD402", "The protected worker descriptor or acknowledgement is invalid.");

    private static int RequireRootPeer(Socket socket)
    {
        // Socket.GetSocketOption rejects SO_PEERCRED on .NET. Read the Linux ucred directly
        // through libc while SafeSocketHandle retains ownership for the native call.
        uint length = 12;
        if (GetPeerCredentials(socket.SafeHandle, 1, 17, out var credentials, ref length) != 0
            || length != 12 || credentials.Pid <= 0 || credentials.Uid != 0)
            throw new EvidenceAdmissionException("ASEVD402", "A root-owned independent supervisor is required.");
        return credentials.Pid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PeerCredentials
    {
        internal int Pid;
        internal uint Uid;
        internal uint Gid;
    }

    [LibraryImport("libc", EntryPoint = "getuid")]
    private static partial uint GetUid();
    [LibraryImport("libc", EntryPoint = "getgid")]
    private static partial uint GetGid();
    [LibraryImport("libc", EntryPoint = "getsockopt")]
    private static partial int GetPeerCredentials(SafeSocketHandle socket, int level, int option,
        out PeerCredentials credentials, ref uint length);
}
