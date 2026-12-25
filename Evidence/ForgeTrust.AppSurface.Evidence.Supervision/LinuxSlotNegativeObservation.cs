using System.Text;
using System.Text.Json;
using ForgeTrust.AppSurface.Evidence.Contracts;

namespace ForgeTrust.AppSurface.Evidence.Supervision;

/// <summary>Bounded detached protected worker records; data never creates a native owner or acceptance proof.</summary>
internal static class LinuxSlotNegativeObservation
{
    internal const int MaximumInspectionBytes = 1024;
    internal const int MaximumWorkerBytes = 2048;
    /// <summary>First N04 frame, emitted only after the worker completes the original READY exchange.</summary>
    internal const string BrokerReady = "ASEVDOBS-READY:N04\n";
    internal const string BrokerPeerPrefix = "ASEVDOBS-PEER:";
    private const string DiagnosticHelp = " Fix: use an explicit mode and supported protected worker. See start-here/evidencehost.md.\n";
    internal const string WorkerTerminal = "ASEVDOBS:Allocate:Io\n" + AllocationRejected;
    internal const string AllocationRejected = "ASEVD409: Fresh output allocation or activation failed." + DiagnosticHelp;

    /// <summary>Projects a fixed fixture after actual descriptor checks; pure calls validate shape only.</summary>
    internal static byte[] EncodeInspection(string caseId, string phase, LinuxProtectedMetadata parent,
        LinuxProtectedMetadata occupied, LinuxProtectedMetadata sentinel, string sha256,
        LinuxProtectedMetadata? target = null)
    {
        if (caseId is not ("N05" or "N06") || phase is not ("setup" or "post_join")
            || parent.Inode == 0 || parent.Uid == 0 || parent.Gid == 0 || parent.Mode != 0x41c0
            || occupied.Inode == 0 || occupied.Inode == parent.Inode || sentinel.Inode == 0
            || sentinel.LinkCount != 1 || sentinel.Length is 0 or > 128 || sentinel.Mode != 0x8180
            || !Digest(sha256)) throw Rejected();
        if (caseId == "N05" && (target is not null || occupied.Mode != 0x41c0
            || occupied.Uid != parent.Uid || occupied.Gid != parent.Gid
            || sentinel.Uid != parent.Uid || sentinel.Gid != parent.Gid)) throw Rejected();
        if (caseId == "N06" && (target is null || target.Value.Inode == 0
            || target.Value.Mode != 0x41c8 || target.Value.Uid == 0 || target.Value.Gid == 0
            || occupied.Mode != 0xa1ff || occupied.Uid != 0 || occupied.Gid != 0
            || occupied.LinkCount != 1 || occupied.Length != 14
            || sentinel.Uid != 0 || sentinel.Gid != 0)) throw Rejected();
        var bytes = caseId == "N05"
            ? JsonSerializer.SerializeToUtf8Bytes(new
            {
                schema = "issue779-n05-slot-inspection-v1",
                phase,
                parent = Identity(parent),
                slot = Identity(occupied),
                sentinel = Identity(sentinel),
                sha256
            })
            : JsonSerializer.SerializeToUtf8Bytes(new
            {
                schema = "issue779-n06-symlink-inspection-v1",
                phase,
                parent = Identity(parent),
                target = Identity(target!.Value),
                link = Identity(occupied),
                target_sha256 = sha256,
                sentinel = Identity(sentinel),
                sha256
            });
        if (bytes.Length > MaximumInspectionBytes) throw Rejected();
        return bytes;
    }

    /// <summary>Copies the retained parent and the one optional second directory, never a custody receipt.</summary>
    /// <remarks>The caller checks exact names and empty inventories through the original descriptors.
    /// Only a completed signal operation permits a post-join cancellation observation.</remarks>
    internal static byte[] EncodeCheckpoint(string caseId, string phase, LinuxRunAccountSnapshot accounts,
        LinuxProtectedMetadata parent, LinuxProtectedMetadata? other, int signal)
    {
        if (caseId is not ("N04" or "N07" or "N08" or "N09") || phase is not ("setup" or "post_join")
            || signal != (phase == "post_join" && caseId is ("N08" or "N09") ? LinuxAllocationCancellation.SigInt : 0)
            || !accounts.HasDistinctNonRootIdentities() || (other is null) != (caseId is "N04" or "N08")
            || !WorkerDirectory(parent, accounts)) throw Rejected();
        if (other is { } directory && (!WorkerDirectory(directory, accounts) || directory.Inode == parent.Inode
            || directory.DeviceMajor != parent.DeviceMajor || directory.DeviceMinor != parent.DeviceMinor))
            throw Rejected();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema = "issue779-slot-lifecycle-inspection-v1",
            control = caseId,
            phase,
            accounts = new[] { accounts.WorkerUid, accounts.WorkerGid, accounts.SubjectUid, accounts.SubjectGid, accounts.ResultsGid },
            parent = Identity(parent),
            replacement = caseId == "N07" ? Identity(other!.Value) : null,
            slot = caseId == "N09" ? Identity(other!.Value) : null,
            signal
        });
        return bytes.Length <= MaximumInspectionBytes ? bytes : throw Rejected();
    }

    private static bool WorkerDirectory(LinuxProtectedMetadata directory, LinuxRunAccountSnapshot accounts) =>
        directory.Inode != 0 && directory.LinkCount != 0 && directory.Uid == accounts.WorkerUid
        && directory.Gid == accounts.WorkerGid && directory.Mode == 0x41c0;

    /// <summary>Parses only complete joined streams and the exact selected worker failure, without I/O.</summary>
    /// <remarks>The original worker holder must establish physical joins before supplying its output receipt.</remarks>
    internal static byte[] EncodeJoinedOutput(string caseId, SupervisionOutputReceipt output)
    {
        try
        {
            if (caseId is not ("N04" or "N05" or "N06" or "N07" or "N08" or "N09") || output is null || !output.Successful
                || output.Stdout.Prefix.IsDefault || output.Stderr.Prefix.IsDefault
                || output.Stdout.ReceivedBytes != 0 || output.Stdout.Prefix.Length != 0
                || output.Stderr.ReceivedBytes is <= 0 or > MaximumWorkerBytes
                || output.Stderr.ReceivedBytes != output.Stderr.Prefix.Length)
                throw Rejected();
            var stderr = output.Stderr.Prefix.AsSpan();
            if (caseId == "N04") RequireBrokerOutput(stderr);
            else RequireAllocationOutput(caseId, stderr);

            var prefix = "issue779-" + caseId.ToLowerInvariant();
            var raw = JsonSerializer.SerializeToUtf8Bytes(new
            {
                schema = prefix + "-joined-worker-raw-v1",
                stdout_base64 = string.Empty,
                stderr_base64 = Convert.ToBase64String(stderr),
                stdout_bytes = 0,
                stderr_bytes = stderr.Length,
                native_authority = false
            });
            if (raw.Length > 4096) throw Rejected();
            return raw;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or ArgumentException
            or KeyNotFoundException or FormatException or OverflowException)
        { throw Rejected(); }
    }

    private static void RequireBrokerOutput(ReadOnlySpan<byte> stderr)
    {
        const string start = BrokerReady + BrokerPeerPrefix;
        const string end = "\nASEVDOBS:Cleanup:Admission\nASEVD402: The protected broker identity changed." + DiagnosticHelp;
        var frame = Encoding.ASCII.GetString(stderr);
        if (frame.Length <= start.Length + end.Length || !frame.StartsWith(start, StringComparison.Ordinal)
            || !frame.EndsWith(end, StringComparison.Ordinal)) throw Rejected();
        var pid = frame.AsSpan(start.Length, frame.Length - start.Length - end.Length);
        if (pid[0] == '0' || pid.ContainsAnyExceptInRange('0', '9')
            || !int.TryParse(pid, System.Globalization.CultureInfo.InvariantCulture, out _)) throw Rejected();
    }

    private static void RequireAllocationOutput(string caseId, ReadOnlySpan<byte> stderr)
    {
        var diagnostic = stderr;
        var terminal = WorkerTerminal;
        if (LinuxAllocationCancellation.Checkpoint(caseId) is not null)
        {
            var phase = LinuxAllocationCancellation.PhaseFrame(caseId);
            if (!stderr.StartsWith(phase)) throw Rejected();
            diagnostic = stderr[phase.Length..];
            terminal = $"ASEVDOBS:Allocate:Cancelled\n{LinuxAllocationCancellation.ClosedMarker(caseId)}\n" + AllocationRejected;
        }
        var newline = diagnostic.IndexOf((byte)'\n');
        if (newline is <= 0 or >= 1024 || stderr.Contains((byte)'\r')
            || !diagnostic[(newline + 1)..].SequenceEqual(Encoding.UTF8.GetBytes(terminal))) throw Rejected();
        RequireAllocationFailure(caseId, diagnostic[..newline]);
    }

    private static void RequireAllocationFailure(string caseId, ReadOnlySpan<byte> diagnostic)
    {
        using var document = JsonDocument.Parse(diagnostic.ToArray(), new JsonDocumentOptions { AllowDuplicateProperties = false });
        var allocation = document.RootElement;
        var checkpoint = LinuxAllocationCancellation.Checkpoint(caseId);
        var cancelled = checkpoint.HasValue;
        var phase = checkpoint?.Phase ?? EvidenceAllocationPhase.Allocation;
        var operation = checkpoint?.Operation ?? (caseId == "N07"
            ? EvidenceLinuxArtifactAllocationOperation.CheckParentIdentity
            : EvidenceLinuxArtifactAllocationOperation.CreateSlot);
        // The seven required fields below exhaust the object, in any order.
        if (allocation.ValueKind != JsonValueKind.Object || allocation.GetPropertyCount() != 7
            || allocation.GetProperty("schema").GetString() != "evidence-allocation-failure-v1"
            || allocation.GetProperty("phase").GetString() != phase.ToString()
            || allocation.GetProperty("operation").GetString() != operation.ToString()
            || allocation.GetProperty("stageOutcome").GetString() != (cancelled ? "Cancelled" : "Failed")
            || allocation.GetProperty("terminalCode").GetString() != (cancelled ? "CallerCancelled" : "StageFailed")
            || allocation.GetProperty("errorClass").GetString() != (cancelled ? "Cancelled" : "Io")) throw Rejected();
        var errno = allocation.GetProperty("nativeErrno");
        const int alreadyExists = 17; // Linux EEXIST
        if (operation == EvidenceLinuxArtifactAllocationOperation.CreateSlot
            ? errno.ValueKind != JsonValueKind.Number || !errno.TryGetInt32(out var number) || number != alreadyExists
            : errno.ValueKind != JsonValueKind.Null) throw Rejected();
    }

    private static object Identity(LinuxProtectedMetadata value) => new
    {
        device_major = value.DeviceMajor,
        device_minor = value.DeviceMinor,
        inode = value.Inode,
        uid = value.Uid,
        gid = value.Gid,
        mode = value.Mode,
        links = value.LinkCount,
        length = value.Length
    };
    private static bool Digest(string? value) => value is { Length: 64 }
        && value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static InvalidOperationException Rejected() => new("ASEVD410: Private slot observation rejected.");
}
