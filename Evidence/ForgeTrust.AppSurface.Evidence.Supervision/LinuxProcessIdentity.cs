using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using ForgeTrust.AppSurface.Evidence.Contracts;
using Microsoft.Win32.SafeHandles;
using static ForgeTrust.AppSurface.Evidence.Contracts.EvidenceLinuxFileSystem;
using static ForgeTrust.AppSurface.Evidence.Supervision.SupervisionCleanup;

namespace ForgeTrust.AppSurface.Evidence.Supervision;

/// <summary>Closed sampling roles; selecting a role is data, not owner activation.</summary>
internal enum LinuxProcessSamplingRole
{
    /// <summary>The generated nonroot worker service.</summary>
    Worker,
    /// <summary>The generated root owner service, selected explicitly.</summary>
    Owner,
}

/// <summary>Four sampled Linux IDs. This value cannot authenticate a process.</summary>
/// <param name="Real">Real ID.</param>
/// <param name="Effective">Effective ID.</param>
/// <param name="Saved">Saved-set ID.</param>
/// <param name="FileSystem">Filesystem ID.</param>
internal readonly record struct LinuxProcessIds(uint Real, uint Effective, uint Saved, uint FileSystem)
{
    /// <summary>Requires all four sampled IDs to equal the independently selected ID.</summary>
    internal bool AllEqual(uint expected) =>
        Real == expected && Effective == expected && Saved == expected && FileSystem == expected;
}

/// <summary>Decoded stat facts only, including the kernel start-time tick count.</summary>
/// <param name="Pid">Decoded PID.</param>
/// <param name="StartTimeTicks">Field 22, not a wall-clock timestamp.</param>
/// <param name="State">Field 3; zombie/dead states cannot satisfy a live identity.</param>
internal readonly record struct LinuxProcessStat(uint Pid, ulong StartTimeTicks, char State);

/// <summary>Detached proc data. Constructing or parsing it grants no live identity or admission.</summary>
/// <param name="Stat">Sampled stat facts.</param>
/// <param name="Uids">Complete UID tuple.</param>
/// <param name="Gids">Complete GID tuple.</param>
/// <param name="ControlGroup">One unified cgroup path; it does not establish group emptiness.</param>
internal sealed record LinuxProcessSample(
    LinuxProcessStat Stat, LinuxProcessIds Uids, LinuxProcessIds Gids, string ControlGroup);

/// <summary>
/// Bounded, intentionally portable proc grammar and identity comparison; no native factory is exposed here.
/// </summary>
internal static class LinuxProcessData
{
    /// <summary>Maximum status bytes, charged before decoding.</summary>
    internal const int MaximumStatusBytes = 64 * 1024;
    /// <summary>Maximum stat bytes, including the ignored comm field.</summary>
    internal const int MaximumStatBytes = 16 * 1024;
    /// <summary>Maximum cgroup bytes.</summary>
    internal const int MaximumCgroupBytes = 4096;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    /// <summary>Reads canonical Uid and Gid rows without decoding unrelated process-name bytes.</summary>
    internal static (LinuxProcessIds Uids, LinuxProcessIds Gids) ParseStatus(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty || bytes.Length > MaximumStatusBytes || bytes[^1] != (byte)'\n')
            throw LinuxProcessIdentity.Rejected();

        LinuxProcessIds? uids = null;
        LinuxProcessIds? gids = null;
        var content = bytes[..^1];
        var rowCount = 1;
        foreach (var value in content) if (value == (byte)'\n') rowCount++;
        if (rowCount > 512) throw LinuxProcessIdentity.Rejected();

        var offset = 0;
        while (offset <= content.Length)
        {
            var remaining = content[offset..];
            var newline = remaining.IndexOf((byte)'\n');
            var row = newline < 0 ? remaining : remaining[..newline];
            var colon = row.IndexOf((byte)':');
            if (colon < 1 || row.Length > 8192) throw LinuxProcessIdentity.Rejected();
            var name = row[..colon];
            if (!name.SequenceEqual("Name"u8)) RequireStatusRowEncoding(row);
            if (AsciiEqualsIgnoreCase(name, "uid"u8))
            {
                if (!name.SequenceEqual("Uid"u8) || uids is not null) throw LinuxProcessIdentity.Rejected();
                uids = ParseIds(row[(colon + 1)..]);
            }
            else if (AsciiEqualsIgnoreCase(name, "gid"u8))
            {
                if (!name.SequenceEqual("Gid"u8) || gids is not null) throw LinuxProcessIdentity.Rejected();
                gids = ParseIds(row[(colon + 1)..]);
            }

            if (newline < 0) break;
            offset += newline + 1;
        }
        return (uids ?? throw LinuxProcessIdentity.Rejected(), gids ?? throw LinuxProcessIdentity.Rejected());
    }

    /// <summary>Decodes field 22 after the final ')' without interpreting or decoding comm bytes.</summary>
    /// <remarks>Requires the complete 52-field Linux stat shape; signed unrelated fields remain valid.</remarks>
    internal static LinuxProcessStat ParseStat(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty || bytes.Length > MaximumStatBytes || bytes[^1] != (byte)'\n')
            throw LinuxProcessIdentity.Rejected();
        var firstSpace = bytes.IndexOf((byte)' ');
        var closing = bytes.LastIndexOf((byte)')');
        // The comm field is deliberately opaque; only the PID and fields after its final ')' are decoded.
        if (firstSpace < 1 || firstSpace + 1 >= bytes.Length || bytes[firstSpace + 1] != (byte)'('
            || closing <= firstSpace + 1 || closing + 2 >= bytes.Length || bytes[closing + 1] != (byte)' ')
            throw LinuxProcessIdentity.Rejected();
        var pid = Unsigned(bytes[..firstSpace]);
        if (pid is 0 or > int.MaxValue) throw LinuxProcessIdentity.Rejected();
        var fields = Encoding.ASCII.GetString(bytes[(closing + 2)..^1]).Split(' ');
        if (fields.Length != 50 || fields[0].Length != 1 || !"RSDZTtXxKWPI".Contains(fields[0][0]))
            throw LinuxProcessIdentity.Rejected();
        for (var i = 1; i < fields.Length; i++)
        {
            var value = fields[i];
            if (value.StartsWith('-'))
            {
                if (!Digits(value.AsSpan(1)) || !long.TryParse(value, NumberStyles.AllowLeadingSign,
                    CultureInfo.InvariantCulture, out _)) throw LinuxProcessIdentity.Rejected();
            }
            else if (!Digits(value) || !ulong.TryParse(value, NumberStyles.None,
                CultureInfo.InvariantCulture, out _)) throw LinuxProcessIdentity.Rejected();
        }
        if (!ulong.TryParse(fields[19], NumberStyles.None, CultureInfo.InvariantCulture, out var start) || start == 0)
            throw LinuxProcessIdentity.Rejected();
        return new(pid, start, fields[0][0]);
    }

    /// <summary>Decodes exactly one unified 0:: row, rejecting hybrid, extra and noncanonical paths.</summary>
    internal static string ParseCgroup(ReadOnlySpan<byte> bytes)
    {
        var text = Decode(bytes, MaximumCgroupBytes);
        if (!text.StartsWith("0::/", StringComparison.Ordinal) || text[..^1].Contains('\n'))
            throw LinuxProcessIdentity.Rejected();
        var path = text[3..^1];
        if (path.Any(static c => char.IsControl(c) || c is '\\' or ':')
            || path[1..].Split('/').Any(static part => part is "" or "." or ".."))
            throw LinuxProcessIdentity.Rejected();
        return path;
    }

    /// <summary>Checks selected tuple/unit data without constructing a live object.</summary>
    internal static void RequireSelection(uint pid, uint uid, uint gid, LinuxUnitName unit,
        LinuxProcessSamplingRole role)
    {
        var unitRole = role switch
        {
            LinuxProcessSamplingRole.Worker => LinuxUnitRole.Worker,
            LinuxProcessSamplingRole.Owner => LinuxUnitRole.Owner,
            _ => throw LinuxProcessIdentity.Rejected(),
        };
        if (unit is null || pid is 0 or > int.MaxValue || uid == uint.MaxValue || gid == uint.MaxValue
            || unit.Role != unitRole
            || (role == LinuxProcessSamplingRole.Owner ? uid != 0 || gid != 0 : uid == 0 || gid == 0))
            throw LinuxProcessIdentity.Rejected();
    }

    /// <summary>Checks all four IDs, live state, PID and exact generated unified cgroup.</summary>
    internal static void RequireExpected(LinuxProcessSample sample, uint pid, uint uid, uint gid,
        LinuxUnitName unit, LinuxProcessSamplingRole role)
    {
        var stage = LinuxControlFailureStage.Unknown;
        RequireExpected(sample, pid, uid, gid, unit, role, ref stage);
    }

    /// <summary>Runs the same expected-sample guards while recording their closed checkpoint.</summary>
    /// <remarks>Detached sample data and checkpoints cannot create a retained process identity.</remarks>
    internal static void RequireExpected(LinuxProcessSample sample, uint pid, uint uid, uint gid,
        LinuxUnitName unit, LinuxProcessSamplingRole role, ref LinuxControlFailureStage stage)
    {
        stage = LinuxControlFailureStage.ProcessSelection;
        RequireSelection(pid, uid, gid, unit, role);
        stage = LinuxControlFailureStage.ProcessExpectedSample;
        if (sample is null) throw LinuxProcessIdentity.Rejected();
        stage = LinuxControlFailureStage.ProcessExpectedPid;
        if (sample.Stat.Pid != pid) throw LinuxProcessIdentity.Rejected();
        stage = LinuxControlFailureStage.ProcessExpectedStartTime;
        if (sample.Stat.StartTimeTicks == 0) throw LinuxProcessIdentity.Rejected();
        stage = LinuxControlFailureStage.ProcessExpectedLiveState;
        if (!"RSDTtKWPI".Contains(sample.Stat.State)) throw LinuxProcessIdentity.Rejected();
        stage = LinuxControlFailureStage.ProcessExpectedUid;
        if (!sample.Uids.AllEqual(uid)) throw LinuxProcessIdentity.Rejected();
        stage = LinuxControlFailureStage.ProcessExpectedGid;
        if (!sample.Gids.AllEqual(gid)) throw LinuxProcessIdentity.Rejected();
        stage = LinuxControlFailureStage.ProcessExpectedCgroup;
        if (sample.ControlGroup != "/system.slice/" + unit.Value) throw LinuxProcessIdentity.Rejected();
    }

    /// <summary>Requires identity continuity, allowing ordinary running/sleeping state transitions only.</summary>
    internal static void RequireSameIdentity(LinuxProcessSample before, LinuxProcessSample after)
    {
        if (before.Stat.Pid != after.Stat.Pid || before.Stat.StartTimeTicks != after.Stat.StartTimeTicks
            || before.Uids != after.Uids || before.Gids != after.Gids || before.ControlGroup != after.ControlGroup)
            throw LinuxProcessIdentity.Rejected();
    }

    /// <summary>Requires the first and last stat reads in one sample round to retain PID and start time.</summary>
    /// <remarks>These detached facts reject PID reuse during sampling and establish no retained process identity.</remarks>
    internal static void RequireStatReadContinuity(LinuxProcessStat first, LinuxProcessStat last)
    {
        if (first.Pid != last.Pid || first.StartTimeTicks != last.StartTimeTicks)
            throw LinuxProcessIdentity.Rejected();
    }

    /// <summary>Checks detached fstatfs result/type data with the original proc filesystem predicates.</summary>
    /// <remarks>No descriptor, live process or authority is constructed from these values.</remarks>
    internal static void RequireProcFileSystem(int result, long type, ref LinuxControlFailureStage stage)
    {
        stage = LinuxControlFailureStage.ProcessFileSystemInspect;
        if (result != 0) throw LinuxProcessIdentity.Rejected();
        stage = LinuxControlFailureStage.ProcessFileSystemType;
        if (type != 0x9fa0) throw LinuxProcessIdentity.Rejected();
    }

    /// <summary>Checks detached statx inode/mode fields for the retained PID directory.</summary>
    /// <remarks>The native caller still uses the unchanged StatFd required-mask check.</remarks>
    internal static void RequireProcessDirectory(ulong inode, ushort mode, ref LinuxControlFailureStage stage)
    {
        stage = LinuxControlFailureStage.ProcessDirectoryInode;
        if (inode == 0) throw LinuxProcessIdentity.Rejected();
        stage = LinuxControlFailureStage.ProcessDirectoryType;
        RequireProcNodeType(mode, directory: true);
    }

    /// <summary>Checks the detached sampled type of a regular file or directory in proc.</summary>
    /// <remarks>This predicate creates no descriptor, retained identity, or process authority.</remarks>
    internal static void RequireProcNodeType(ushort mode, bool directory)
    {
        if ((mode & 0xf000) != (directory ? 0x4000 : 0x8000)) throw LinuxProcessIdentity.Rejected();
    }

    /// <summary>Requires a nonzero proc inode before retaining detached node metadata.</summary>
    /// <remarks>The value check creates no descriptor or live process identity.</remarks>
    internal static void RequireProcInode(ulong inode)
    {
        if (inode == 0) throw LinuxProcessIdentity.Rejected();
    }

    /// <summary>Reports the first unequal field and retains the original complete metadata equality guard.</summary>
    /// <remarks>Both records are detached data; no sampled values appear in the diagnostic.</remarks>
    internal static void RequireRetainedProcessMetadata(LinuxProcessIdentity.ProcNodeMetadata actual,
        LinuxProcessIdentity.ProcNodeMetadata expected, ref LinuxControlFailureStage stage)
    {
        stage = actual.Major != expected.Major ? LinuxControlFailureStage.ProcessRetainedProcessDeviceMajor
            : actual.Minor != expected.Minor ? LinuxControlFailureStage.ProcessRetainedProcessDeviceMinor
            : actual.Inode != expected.Inode ? LinuxControlFailureStage.ProcessRetainedProcessInode
            : actual.Uid != expected.Uid ? LinuxControlFailureStage.ProcessRetainedProcessUid
            : actual.Gid != expected.Gid ? LinuxControlFailureStage.ProcessRetainedProcessGid
            : actual.Mode != expected.Mode ? LinuxControlFailureStage.ProcessRetainedProcessMode
            : LinuxControlFailureStage.ProcessRetainedProcessMetadata;
        if (actual != expected) throw LinuxProcessIdentity.Rejected();
    }

    private static LinuxProcessIds ParseIds(ReadOnlySpan<byte> row)
    {
        Span<uint> values = stackalloc uint[4];
        var count = 0;
        var offset = 0;
        while (offset < row.Length)
        {
            while (offset < row.Length && (row[offset] == (byte)' ' || row[offset] == (byte)'\t')) offset++;
            if (offset == row.Length) break;
            var end = offset;
            while (end < row.Length && row[end] != (byte)' ' && row[end] != (byte)'\t') end++;
            if (count == values.Length) throw LinuxProcessIdentity.Rejected();
            values[count++] = Unsigned(row[offset..end]);
            offset = end;
        }
        if (count != values.Length) throw LinuxProcessIdentity.Rejected();
        return new(values[0], values[1], values[2], values[3]);
    }

    private static uint Unsigned(ReadOnlySpan<byte> value)
    {
        if (value.IsEmpty) throw LinuxProcessIdentity.Rejected();
        uint number = 0;
        foreach (var digit in value)
        {
            if (digit is < (byte)'0' or > (byte)'9') throw LinuxProcessIdentity.Rejected();
            var valueDigit = (uint)(digit - (byte)'0');
            if (number > (uint.MaxValue - valueDigit) / 10) throw LinuxProcessIdentity.Rejected();
            number = number * 10 + valueDigit;
        }
        return number;
    }

    private static bool AsciiEqualsIgnoreCase(ReadOnlySpan<byte> value, ReadOnlySpan<byte> lowercase)
    {
        if (value.Length != lowercase.Length) return false;
        for (var index = 0; index < value.Length; index++)
        {
            var actual = value[index];
            if (actual is >= (byte)'A' and <= (byte)'Z') actual = (byte)(actual + ('a' - 'A'));
            if (actual != lowercase[index]) return false;
        }
        return true;
    }

    private static void RequireStatusRowEncoding(ReadOnlySpan<byte> row)
    {
        try
        {
            var text = Utf8.GetString(row);
            if (text.Contains('\0') || text.Contains('\r')) throw LinuxProcessIdentity.Rejected();
        }
        catch (DecoderFallbackException) { throw LinuxProcessIdentity.Rejected(); }
    }

    private static bool Digits(ReadOnlySpan<char> value)
    {
        if (value.IsEmpty) return false;
        foreach (var character in value) if (character is < '0' or > '9') return false;
        return true;
    }

    private static string Decode(ReadOnlySpan<byte> bytes, int maximum)
    {
        if (bytes.IsEmpty || bytes.Length > maximum || bytes[^1] != (byte)'\n')
            throw LinuxProcessIdentity.Rejected();
        try
        {
            var text = Utf8.GetString(bytes);
            if (text.Contains('\0') || text.Contains('\r')) throw LinuxProcessIdentity.Rejected();
            return text;
        }
        catch (DecoderFallbackException) { throw LinuxProcessIdentity.Rejected(); }
    }
}

/// <summary>Retained real proc handles for one root-selected live process; not admission or group-exit proof.</summary>
/// <remarks>
/// Only root Linux x64 factories construct this object. Proc virtual-file length/timestamps are not regular-file
/// snapshot bounds: reads count actual bytes and repeated kernel facts. The owner supplies its original deadline
/// token; cancellation is checked between synchronous bounded reads, not a promise to preempt a kernel syscall.
/// Readers and disposal are serialized. A failed/cancelled recheck permanently rejects reuse. Cached facts are
/// sampled data only; call Recheck immediately before identity-sensitive operations. Cgroup emptiness, retained
/// cgroup ownership, owner activation and protected bootstrap are separate prerequisites.
/// </remarks>
internal sealed class LinuxProcessIdentity : IDisposable
{
    private const ulong DirectoryFlags = 0x10000 | 0x80000;
    private const ulong ReadFlags = 0x80000 | 0x800;
    private const ulong NamedFlags = 0x200000 | 0x80000;
    private const ulong ChildResolution = 0x01 | 0x02 | 0x04 | 0x08;
    private readonly object _sync = new();
    private readonly SafeFileHandle[] _handles;
    private readonly LinuxProcessSample _initial;
    private readonly ProcNodeMetadata[] _metadata;
    private readonly InspectionLifetime _lifetime = new();

    private LinuxProcessIdentity(SafeFileHandle[] handles, ProcNodeMetadata[] metadata, LinuxProcessSample initial,
        uint uid, uint gid, LinuxUnitName unit, LinuxProcessSamplingRole role)
    {
        _handles = handles; _metadata = metadata; _initial = initial;
        Uid = uid; Gid = gid; Unit = unit; Role = role;
    }

    /// <summary>Gets the originally selected PID; this value alone does not prove it remains live.</summary>
    internal uint Pid => _initial.Stat.Pid;
#if EVIDENCE_PRIVATE_SLOT || EVIDENCE_PRIVATE_SHUTDOWN || EVIDENCE_PRIVATE_OWNER
    /// <summary>Gets the retained original proc sample as detached observation data.</summary>
    /// <remarks>This snapshot is usable only after the original owner and joined-worker guards.</remarks>
    internal LinuxProcessSample SampledFacts => _initial;
#endif
    /// <summary>Gets the independently selected complete UID tuple value.</summary>
    internal uint Uid { get; }
    /// <summary>Gets the independently selected complete GID tuple value.</summary>
    internal uint Gid { get; }
    /// <summary>Gets the root-selected generated unit name.</summary>
    internal LinuxUnitName Unit { get; }
    /// <summary>Gets the closed selected sampling role.</summary>
    internal LinuxProcessSamplingRole Role { get; }
    /// <summary>Gets first closed recheck-fault data; null establishes no successful inspection.</summary>
    /// <remarks>Caller cancellation remains unlatched; no exception or sampled kernel tuple is retained.</remarks>
    internal LinuxControlFailure? FirstFailure => _lifetime.FirstFailure;

    /// <summary>Captures a generated worker and requires its exact nonroot UID and GID.</summary>
    internal static LinuxProcessIdentity CaptureWorker(uint pid, uint uid, uint gid, LinuxUnitName unit,
        CancellationToken token) => CaptureCore(pid, uid, gid, unit, LinuxProcessSamplingRole.Worker, token);

    /// <summary>Explicitly captures a root generated owner, never a root worker.</summary>
    internal static LinuxProcessIdentity CaptureOwner(uint pid, LinuxUnitName unit, CancellationToken token) =>
        CaptureCore(pid, 0, 0, unit, LinuxProcessSamplingRole.Owner, token);

    private static LinuxProcessIdentity CaptureCore(uint pid, uint uid, uint gid, LinuxUnitName unit,
        LinuxProcessSamplingRole role, CancellationToken token)
    {
        var handles = new List<SafeFileHandle>();
        try
        {
            token.ThrowIfCancellationRequested();
            LinuxProcessData.RequireSelection(pid, uid, gid, unit, role);
            if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64
                || RuntimeInformation.OSArchitecture != Architecture.X64 || GetUid() != 0 || GetEffectiveUid() != 0)
                throw Rejected();
            handles.Add(OpenAt2(-100, "/proc", DirectoryFlags, 0, 0x02 | 0x04));
            RequireProc(handles[0]);
            token.ThrowIfCancellationRequested();
            handles.Add(OpenAt2(Fd(handles[0]), pid.ToString(CultureInfo.InvariantCulture),
                DirectoryFlags, 0, ChildResolution));
            foreach (var name in new[] { "status", "stat", "cgroup" })
            {
                token.ThrowIfCancellationRequested();
                handles.Add(OpenAt2(Fd(handles[1]), name, ReadFlags, 0, ChildResolution));
            }
            var retained = handles.ToArray();
            var metadata = retained.Select((handle, index) => Inspect(handle, index < 2)).ToArray();
            var initial = ReadRound(retained, token);
            LinuxProcessData.RequireExpected(initial, pid, uid, gid, unit, role);
            var result = new LinuxProcessIdentity(retained, metadata, initial, uid, gid, unit, role);
            result.Recheck(token);
            handles.Clear(); // Native ownership transfers only after repeated live facts and named bindings.
            return result;
        }
        catch (OperationCanceledException) { CloseInReverse(handles); throw; }
        catch (Exception error) when (Recoverable(error)) { CloseInReverse(handles); throw Rejected(); }
    }

    /// <summary>Rereads proc facts and named bindings; absence, mutation or reuse rejects permanently.</summary>
    /// <remarks>
    /// Caller cancellation returns no successful inspection but does not turn the retained kernel
    /// identity into an integrity failure. A later cleanup inspection must repeat every native check.
    /// A native rejection stays latched even when cancellation happens concurrently.
    /// </remarks>
    internal void Recheck(CancellationToken token)
    {
        lock (_sync) _lifetime.Recheck(token, InspectBindings);

        void InspectBindings(ref LinuxControlFailureStage stage)
        {
            CheckBindings(token, ref stage);
            var before = ReadRound(_handles, token, ref stage);
            LinuxProcessData.RequireExpected(before, Pid, Uid, Gid, Unit, Role, ref stage);
            stage = LinuxControlFailureStage.ProcessInitialContinuity;
            LinuxProcessData.RequireSameIdentity(_initial, before);
            var after = ReadRound(_handles, token, ref stage);
            LinuxProcessData.RequireExpected(after, Pid, Uid, Gid, Unit, Role, ref stage);
            stage = LinuxControlFailureStage.ProcessRepeatedContinuity;
            LinuxProcessData.RequireSameIdentity(before, after);
            CheckBindings(token, ref stage);
        }
    }

    /// <summary>Closes every retained descriptor under the reader lock, attempting all closes after failure.</summary>
    public void Dispose()
    {
        lock (_sync) _lifetime.Close(_handles);
    }

    /// <summary>Records irreversible inspection failure and disposal under the process owner's lock.</summary>
    /// <remarks>This state holds no PID or native capability. The owner repeats all live checks on each use.</remarks>
    internal sealed class InspectionLifetime
    {
        private readonly LinuxControlFailureLatch _failures = new();
        private bool _closed;
        private bool _rejected;

        /// <summary>A retained inspection updates the current diagnostic stage as each operation begins.</summary>
        internal delegate void Inspection(ref LinuxControlFailureStage stage);

        /// <summary>Gets the original closed diagnostic after a failed inspection.</summary>
        internal LinuxControlFailure? FirstFailure => _failures.First;

        /// <summary>Preserves caller cancellation but permanently rejects a failed native inspection.</summary>
        internal void Recheck(CancellationToken token, Inspection inspect)
        {
            var stage = LinuxControlFailureStage.ProcessState;
            try
            {
                token.ThrowIfCancellationRequested();
                if (_closed || _rejected) throw Rejected();
                inspect(ref stage);
                token.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception error) when (Recoverable(error))
            {
                _failures.Capture(stage, null, error);
                _rejected = true;
                throw Rejected();
            }
        }

        /// <summary>Closes retained descriptors once, even when an earlier inspection failed.</summary>
        internal void Close(IEnumerable<IDisposable> handles)
        {
            if (_closed) return;
            _closed = true;
            if (!CloseInReverse(handles)) throw Rejected();
        }
    }

    private void CheckBindings(CancellationToken token, ref LinuxControlFailureStage stage)
    {
        for (var i = 0; i < _handles.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            stage = i switch
            {
                0 => LinuxControlFailureStage.ProcessRetainedProcRoot,
                1 => LinuxControlFailureStage.ProcessRetainedProcess,
                2 => LinuxControlFailureStage.ProcessRetainedStatus,
                3 => LinuxControlFailureStage.ProcessRetainedStat,
                _ => LinuxControlFailureStage.ProcessRetainedCgroup,
            };
            if (i == 1)
            {
                var actual = InspectRetainedProcess(_handles[i], ref stage);
                LinuxProcessData.RequireRetainedProcessMetadata(actual, _metadata[i], ref stage);
            }
            else if (Inspect(_handles[i], i < 2) != _metadata[i]) throw Rejected();
            var parent = i == 0 ? -100 : Fd(_handles[i == 1 ? 0 : 1]);
            var name = i switch
            {
                0 => "/proc",
                1 => Pid.ToString(CultureInfo.InvariantCulture),
                2 => "status",
                3 => "stat",
                _ => "cgroup"
            };
            stage = i switch
            {
                0 => LinuxControlFailureStage.ProcessNamedProcRoot,
                1 => LinuxControlFailureStage.ProcessNamedProcess,
                2 => LinuxControlFailureStage.ProcessNamedStatus,
                3 => LinuxControlFailureStage.ProcessNamedStat,
                _ => LinuxControlFailureStage.ProcessNamedCgroup,
            };
            using var named = OpenAt2(parent, name, NamedFlags, 0, i == 0 ? 0x02 | 0x04 : ChildResolution);
            if (Inspect(named, i < 2) != _metadata[i]) throw Rejected();
            token.ThrowIfCancellationRequested();
        }
    }

    private static LinuxProcessSample ReadRound(SafeFileHandle[] handles, CancellationToken token)
    {
        var stage = LinuxControlFailureStage.Unknown;
        return ReadRound(handles, token, ref stage);
    }

    /// <summary>Samples one stat/status/cgroup round from caller-owned proc descriptors.</summary>
    /// <param name="handles">The five retained descriptors in proc root, process, status, stat, cgroup order.</param>
    /// <param name="token">The caller's sampling or cleanup token.</param>
    /// <param name="stage">The last completed closed checkpoint, updated before each read and parse.</param>
    /// <returns>Detached facts after the first and last stat samples agree.</returns>
    /// <remarks>The caller authenticates descriptors and separately binds this data to a retained process identity.</remarks>
    internal static LinuxProcessSample ReadRound(SafeFileHandle[] handles, CancellationToken token,
        ref LinuxControlFailureStage stage)
    {
        stage = LinuxControlFailureStage.ProcessFirstStatRead;
        var firstBytes = ReadBounded(handles[3], LinuxProcessData.MaximumStatBytes, token);
        stage = LinuxControlFailureStage.ProcessFirstStatParse;
        var first = LinuxProcessData.ParseStat(firstBytes);
        stage = LinuxControlFailureStage.ProcessStatusRead;
        var statusBytes = ReadBounded(handles[2], LinuxProcessData.MaximumStatusBytes, token);
        stage = LinuxControlFailureStage.ProcessStatusParse;
        var ids = LinuxProcessData.ParseStatus(statusBytes);
        stage = LinuxControlFailureStage.ProcessCgroupRead;
        var cgroupBytes = ReadBounded(handles[4], LinuxProcessData.MaximumCgroupBytes, token);
        stage = LinuxControlFailureStage.ProcessCgroupParse;
        var group = LinuxProcessData.ParseCgroup(cgroupBytes);
        stage = LinuxControlFailureStage.ProcessLastStatRead;
        var lastBytes = ReadBounded(handles[3], LinuxProcessData.MaximumStatBytes, token);
        stage = LinuxControlFailureStage.ProcessLastStatParse;
        var last = LinuxProcessData.ParseStat(lastBytes);
        stage = LinuxControlFailureStage.ProcessReadContinuity;
        LinuxProcessData.RequireStatReadContinuity(first, last);
        return new(last, ids.Uids, ids.Gids, group);
    }

    /// <summary>Reads a positional snapshot with a one-byte overflow probe from a caller-owned descriptor.</summary>
    /// <param name="handle">The open descriptor to sample without transferring its ownership.</param>
    /// <param name="maximum">The fixed byte limit for the selected proc record, from 1 to <see cref="LinuxProcessData.MaximumStatusBytes"/>.</param>
    /// <param name="token">The original sampling cancellation token.</param>
    /// <returns>The bytes read through EOF within the limit.</returns>
    /// <remarks>The caller authenticates the proc descriptor. This read alone grants no live process identity.</remarks>
    internal static byte[] ReadBounded(SafeFileHandle handle, int maximum, CancellationToken token) =>
        EvidenceLinuxFileSystem.ReadBounded(handle, maximum, Rejected, token);

    private static ProcNodeMetadata InspectRetainedProcess(SafeFileHandle handle, ref LinuxControlFailureStage stage)
    {
        stage = LinuxControlFailureStage.ProcessFileSystemInspect;
        var result = FstatFs(handle, out var data);
        LinuxProcessData.RequireProcFileSystem(result, data.Type, ref stage);
        stage = LinuxControlFailureStage.ProcessDirectoryStat;
        var stat = StatFd(handle);
        LinuxProcessData.RequireProcessDirectory(stat.Inode, stat.Mode, ref stage);
        return new(stat.DeviceMajor, stat.DeviceMinor, stat.Inode, stat.Uid, stat.Gid, stat.Mode);
    }

    private static ProcNodeMetadata Inspect(SafeFileHandle handle, bool directory)
    {
        RequireProc(handle);
        var stat = StatFd(handle);
        LinuxProcessData.RequireProcInode(stat.Inode);
        LinuxProcessData.RequireProcNodeType(stat.Mode, directory);
        return new(stat.DeviceMajor, stat.DeviceMinor, stat.Inode, stat.Uid, stat.Gid, stat.Mode);
    }

    private static void RequireProc(SafeFileHandle handle)
    {
        var stage = LinuxControlFailureStage.Unknown;
        var result = FstatFs(handle, out var data);
        LinuxProcessData.RequireProcFileSystem(result, data.Type, ref stage);
    }

    /// <summary>Creates a fixed rejection without comm, proc bytes, native details or inner exception.</summary>
    internal static EvidenceAdmissionException Rejected() =>
        new("ASEVD402", "The selected Linux process identity is unavailable or changed.");

    /// <summary>Detached proc node fields; construction grants no descriptor or live process identity.</summary>
    /// <param name="Major">Sampled device major number.</param>
    /// <param name="Minor">Sampled device minor number.</param>
    /// <param name="Inode">Sampled inode number.</param>
    /// <param name="Uid">Sampled owner ID.</param>
    /// <param name="Gid">Sampled group ID.</param>
    /// <param name="Mode">Sampled complete type and permission bits.</param>
    internal readonly record struct ProcNodeMetadata(
        uint Major, uint Minor, ulong Inode, uint Uid, uint Gid, ushort Mode);
    [StructLayout(LayoutKind.Explicit, Size = 120)]
    private struct ProcFileSystem { [FieldOffset(0)] internal long Type; }
    [DllImport("libc", EntryPoint = "fstatfs", SetLastError = true)]
    private static extern int FstatFs(SafeFileHandle handle, out ProcFileSystem value);
#if EVIDENCE_PRIVATE_N12
    /// <summary>Requires the output holder to run with a non-root, unchanged real and effective user.</summary>
    internal static bool IsUnprivilegedHolder => GetUid() is > 0 and < uint.MaxValue && GetUid() == GetEffectiveUid();
#endif
    [DllImport("libc", EntryPoint = "getuid")] private static extern uint GetUid();
    [DllImport("libc", EntryPoint = "geteuid")] private static extern uint GetEffectiveUid();
}
