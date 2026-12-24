#if EVIDENCE_PRIVATE_N05 && EVIDENCE_PRIVATE_N06
#error Only one protected-slot fixture may be compiled at a time.
#endif

#if EVIDENCE_PRIVATE_N05 || EVIDENCE_PRIVATE_N06
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using ForgeTrust.AppSurface.Evidence.Contracts;
using Microsoft.Win32.SafeHandles;
using static ForgeTrust.AppSurface.Evidence.Contracts.EvidenceLinuxFileSystem;
using static ForgeTrust.AppSurface.Evidence.Supervision.SupervisionCleanup;

namespace ForgeTrust.AppSurface.Evidence.Supervision;

internal sealed partial class LinuxRunWorkspace
{
    private const string SlotSentinelName = "allocation-sentinel";
#if EVIDENCE_PRIVATE_N06
    /// <summary>Identifies the symlink collision compiled into this private supervisor.</summary>
    internal const string SlotCollisionCase = "N06";
    private const string SlotSymlinkTarget = "../raw-results";
#else
    /// <summary>Identifies the occupied directory compiled into this private supervisor.</summary>
    internal const string SlotCollisionCase = "N05";
#endif
    private static ReadOnlySpan<byte> SlotSentinelBytes => "issue779-owned-slot-sentinel\n"u8;
    private SlotNegativeFixture? _slotNegativeFixture;
    private bool _slotNegativeFixtureCloseAttempted;

    /// <summary>Exclusively seeds the protected worker slot in the compile-selected N05 or N06 image.</summary>
    /// <remarks>No existing node is adopted or removed. The original allocator and custody checks remain authoritative.</remarks>
    internal byte[] PrepareSlotNegativeFixture(LinuxOwnerActivation owner, LinuxRunAccounts accounts, CancellationToken token)
    {
        lock (_gate)
        {
            SafeFileHandle? occupied = null;
            SafeFileHandle? sentinel = null;
            try
            {
                RequireOwnedBy(owner, accounts, token);
                if (_slotNegativeFixture is not null || _outputParent is null)
                    throw LinuxWorkspaceLayout.Invalid();
                var parent = _outputParent;
#if EVIDENCE_PRIVATE_N06
                var target = _nodes.Single(node => ReferenceEquals(node.Policy, _layout.RawResultsDirectory));
                sentinel = CreateSlotSentinel(target.Handle, 0, 0, token);
                if (SymlinkAt(SlotSymlinkTarget, Fd(parent.Handle), LinuxWorkspaceLayout.ArtifactSlot) != 0)
                    throw LinuxWorkspaceLayout.Invalid();
                occupied = OpenSlotLink(parent.Handle);
#else
                DirectoryNode? target = null;
                if (MkdirAt(Fd(parent.Handle), LinuxWorkspaceLayout.ArtifactSlot, 0x1c0) != 0)
                    throw LinuxWorkspaceLayout.Invalid();
                occupied = OpenAt2(Fd(parent.Handle), LinuxWorkspaceLayout.ArtifactSlot,
                    DirectoryFlags, 0, ChildResolution);
                if (Fchown(occupied, accounts.WorkerUid, accounts.WorkerGid) != 0 || Fchmod(occupied, 0x1c0) != 0)
                    throw LinuxWorkspaceLayout.Invalid();
                sentinel = CreateSlotSentinel(occupied, accounts.WorkerUid, accounts.WorkerGid, token);
#endif
                var occupiedMetadata = LinuxProtectedMetadata.From(StatFd(occupied));
                var sentinelMetadata = LinuxProtectedMetadata.From(StatFd(sentinel));
                var fixture = new SlotNegativeFixture(occupied, sentinel, target, occupiedMetadata, sentinelMetadata);
                // Retain both native handles before validation or emission can fail.
                _slotNegativeFixture = fixture;
                occupied = sentinel = null;
                var bytes = VerifySlotNegativeFixture(fixture, "setup", token, InspectionPurpose.Work);
                fixture.SetupVerified = true;
                return bytes;
            }
            catch
            {
                _lifetime.Quarantine();
                throw;
            }
            finally
            {
                occupied?.Dispose();
                sentinel?.Dispose();
            }
        }
    }

    /// <summary>Rechecks the fixture after the original worker joins, then closes its retained inspection handles.</summary>
    /// <remarks>Call only after authenticating and joining the original native worker. This does not transfer custody.</remarks>
    internal byte[] CloseAndCaptureSlotNegativeFixture(CancellationToken token)
    {
        lock (_gate)
        {
            var fixture = _slotNegativeFixture ?? throw LinuxWorkspaceLayout.Invalid();
            if (_slotNegativeFixtureCloseAttempted) throw LinuxWorkspaceLayout.Invalid();
            _slotNegativeFixtureCloseAttempted = true;
            byte[]? result = null;
            Exception? failure = null;
            try
            {
                if (!fixture.SetupVerified) throw LinuxWorkspaceLayout.Invalid();
                result = VerifySlotNegativeFixture(fixture, "post_join", token, InspectionPurpose.Control);
            }
            catch (Exception error) when (Recoverable(error))
            {
                failure = error;
                _lifetime.Quarantine();
            }
            finally
            {
                var closed = CloseInReverse([fixture.Sentinel, fixture.Occupied]);
                var handlesClosed = fixture.Sentinel.IsClosed && fixture.Occupied.IsClosed;
                if (handlesClosed) _slotNegativeFixture = null;
                if (!closed || !handlesClosed)
                {
                    _lifetime.Quarantine();
                    failure ??= LinuxWorkspaceLayout.Invalid();
                }
            }
            if (failure is not null || result is null) throw LinuxWorkspaceLayout.Invalid();
            return result;
        }
    }

    private SafeFileHandle CreateSlotSentinel(SafeFileHandle parent, uint uid, uint gid, CancellationToken token)
    {
        Check(token);
        var file = OpenAt2(Fd(parent), SlotSentinelName, 0x02 | 0x40 | 0x80 | 0x20000 | 0x80000, 0x180, ChildResolution);
        try
        {
            var initial = LinuxProtectedMetadata.From(StatFd(file));
            if (initial.Uid != 0 || initial.Inode == 0 || (initial.Mode & 0xf000) != 0x8000
                || initial.LinkCount != 1 || initial.Length != 0)
                throw LinuxWorkspaceLayout.Invalid();
            if (Fchown(file, uid, gid) != 0 || Fchmod(file, 0x180) != 0)
                throw LinuxWorkspaceLayout.Invalid();
            RandomAccess.Write(file, SlotSentinelBytes, 0);
            if (Fsync(file) != 0) throw LinuxWorkspaceLayout.Invalid();
            Check(token);
            var sealedMetadata = LinuxProtectedMetadata.From(StatFd(file));
            if (sealedMetadata.Inode == 0 || sealedMetadata.Uid != uid || sealedMetadata.Gid != gid
                || sealedMetadata.Mode != 0x8180 || sealedMetadata.LinkCount != 1
                || sealedMetadata.Length != (ulong)SlotSentinelBytes.Length)
                throw LinuxWorkspaceLayout.Invalid();
            return file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    private byte[] VerifySlotNegativeFixture(SlotNegativeFixture fixture, string phase,
        CancellationToken token, InspectionPurpose purpose)
    {
        Check(token, purpose);
        RecheckDirectories(token, purpose);
        var parent = _outputParent ?? throw LinuxWorkspaceLayout.Invalid();
        RequireSlotDirectory(parent, _layout.OutputDirectory);
        var parentMetadata = LinuxProtectedMetadata.From(StatFd(parent.Handle));
#if EVIDENCE_PRIVATE_N06
        var targetNode = fixture.Target ?? throw LinuxWorkspaceLayout.Invalid();
        RequireSlotLink(parent.Handle, fixture.OccupiedMetadata);
#else
        RequireSameNamed(parent.Handle, LinuxWorkspaceLayout.ArtifactSlot, fixture.OccupiedMetadata);
#endif
        var occupiedMetadata = LinuxProtectedMetadata.From(StatFd(fixture.Occupied));
#if EVIDENCE_PRIVATE_N06
        if (occupiedMetadata != fixture.OccupiedMetadata) throw LinuxWorkspaceLayout.Invalid();
        var sentinelParent = targetNode.Handle;
#else
        LinuxProtectedMetadata? target = null;
        if (!occupiedMetadata.SameAncestorAs(fixture.OccupiedMetadata)) throw LinuxWorkspaceLayout.Invalid();
        var sentinelParent = fixture.Occupied;
#endif
        RequireSlotSentinel(sentinelParent, fixture);
        var bytes = new byte[SlotSentinelBytes.Length + 1];
        if (RandomAccess.Read(fixture.Sentinel, bytes, 0) != SlotSentinelBytes.Length
            || !bytes.AsSpan(0, SlotSentinelBytes.Length).SequenceEqual(SlotSentinelBytes)
            || LinuxProtectedMetadata.From(StatFd(fixture.Sentinel)) != fixture.SentinelMetadata)
            throw LinuxWorkspaceLayout.Invalid();
        if (!ReadSlotNames(parent.Handle).SequenceEqual([LinuxWorkspaceLayout.ArtifactSlot], StringComparer.Ordinal)
            || !ReadSlotNames(sentinelParent).SequenceEqual([SlotSentinelName], StringComparer.Ordinal))
            throw LinuxWorkspaceLayout.Invalid();
#if EVIDENCE_PRIVATE_N06
        var target = LinuxProtectedMetadata.From(StatFd(targetNode.Handle));
        if (!target.SameAncestorAs(targetNode.Metadata)) throw LinuxWorkspaceLayout.Invalid();
        RequireSlotDirectory(targetNode, _layout.RawResultsDirectory);
        var linkBytes = new byte[64];
        var count = ReadLinkAt(Fd(parent.Handle), LinuxWorkspaceLayout.ArtifactSlot,
            linkBytes, (nuint)linkBytes.Length);
        var expectedLinkBytes = Encoding.UTF8.GetBytes(SlotSymlinkTarget);
        if (count != expectedLinkBytes.Length || !linkBytes.AsSpan(0, expectedLinkBytes.Length).SequenceEqual(expectedLinkBytes))
            throw LinuxWorkspaceLayout.Invalid();
        RequireSlotLink(parent.Handle, fixture.OccupiedMetadata);
#endif
        RequireSlotSentinel(sentinelParent, fixture);
        RequireSlotDirectory(parent, _layout.OutputDirectory);
#if EVIDENCE_PRIVATE_N06
        RequireSlotDirectory(targetNode, _layout.RawResultsDirectory);
#else
        RequireSameNamed(parent.Handle, LinuxWorkspaceLayout.ArtifactSlot, fixture.OccupiedMetadata);
#endif
        Check(token, purpose);
        return LinuxSlotNegativeObservation.EncodeInspection(SlotCollisionCase, phase, parentMetadata,
            occupiedMetadata, fixture.SentinelMetadata,
            Convert.ToHexStringLower(SHA256.HashData(SlotSentinelBytes)), target);
    }

    private static void RequireSlotSentinel(SafeFileHandle parent, SlotNegativeFixture fixture)
    {
        RequireSameNamed(parent, SlotSentinelName, fixture.SentinelMetadata);
        if (LinuxProtectedMetadata.From(StatFd(fixture.Sentinel)) != fixture.SentinelMetadata)
            throw LinuxWorkspaceLayout.Invalid();
    }

#if EVIDENCE_PRIVATE_N06
    private static SafeFileHandle OpenSlotLink(SafeFileHandle parent)
    {
        const ulong noFollow = 0x20000;
        return OpenAt2(Fd(parent), LinuxWorkspaceLayout.ArtifactSlot, PathFlags | noFollow, 0, ChildResolution);
    }

    private static void RequireSlotLink(SafeFileHandle parent, LinuxProtectedMetadata expected)
    {
        using var namedLink = OpenSlotLink(parent);
        if (LinuxProtectedMetadata.From(StatFd(namedLink)) != expected)
            throw LinuxWorkspaceLayout.Invalid();
    }
#endif

    private static void RequireSlotDirectory(DirectoryNode node, LinuxWorkspaceDirectoryPolicy policy)
    {
        if (!ReferenceEquals(node.Policy, policy) || node.Parent is null)
            throw LinuxWorkspaceLayout.Invalid();
        var current = LinuxProtectedMetadata.From(StatFd(node.Handle));
        LinuxWorkspaceLayout.RequireDirectory(current, policy);
        current.RequireSameObject(node.Metadata, LinuxWorkspaceLayout.Invalid, ancestor: true);
        RequireSameNamed(node.Parent.Handle, node.Name, node.Metadata);
    }

    private static IReadOnlyList<string> ReadSlotNames(SafeFileHandle directory)
    {
        using var inventory = OpenAt2(Fd(directory), ".", DirectoryFlags, 0, 0);
        return LinuxDirectoryData.ReadNames(new byte[4096], 1,
            buffer => ReadDirectory(inventory, buffer), LinuxWorkspaceLayout.Invalid);
    }

    private sealed class SlotNegativeFixture(SafeFileHandle occupied, SafeFileHandle sentinel, DirectoryNode? target,
        LinuxProtectedMetadata occupiedMetadata, LinuxProtectedMetadata sentinelMetadata)
    {
        internal SafeFileHandle Occupied { get; } = occupied;
        internal SafeFileHandle Sentinel { get; } = sentinel;
        internal DirectoryNode? Target { get; } = target;
        internal LinuxProtectedMetadata OccupiedMetadata { get; } = occupiedMetadata;
        internal LinuxProtectedMetadata SentinelMetadata { get; } = sentinelMetadata;
        internal bool SetupVerified { get; set; }
    }

#if EVIDENCE_PRIVATE_N06
    [DllImport("libc", EntryPoint = "symlinkat", SetLastError = true)]
    private static extern int SymlinkAt([MarshalAs(UnmanagedType.LPUTF8Str)] string target, int directory,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport("libc", EntryPoint = "readlinkat", SetLastError = true)]
    private static extern long ReadLinkAt(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        [Out] byte[] buffer, nuint length);
#endif
}
#endif
