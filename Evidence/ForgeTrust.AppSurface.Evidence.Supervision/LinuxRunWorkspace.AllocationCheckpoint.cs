#if EVIDENCE_PRIVATE_N07 || EVIDENCE_PRIVATE_N08 || EVIDENCE_PRIVATE_N09
#if EVIDENCE_PRIVATE_N05 || EVIDENCE_PRIVATE_N06
#error Allocation checkpoints cannot be combined with slot collisions.
#endif
#if (EVIDENCE_PRIVATE_N07 && (EVIDENCE_PRIVATE_N08 || EVIDENCE_PRIVATE_N09)) || (EVIDENCE_PRIVATE_N08 && EVIDENCE_PRIVATE_N09)
#error Only one allocation checkpoint may be compiled at a time.
#endif

using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using static ForgeTrust.AppSurface.Evidence.Contracts.EvidenceLinuxFileSystem;

namespace ForgeTrust.AppSurface.Evidence.Supervision;

internal sealed partial class LinuxRunWorkspace
{
#if EVIDENCE_PRIVATE_N07
    /// <summary>Parent substitution after descriptor sealing.</summary>
    internal const string SlotCase = "N07";
    private const string OriginalName = "output-original";
#elif EVIDENCE_PRIVATE_N08
    /// <summary>Original caller cancellation before allocation.</summary>
    internal const string SlotCase = "N08";
#else
    /// <summary>Original caller cancellation before activation.</summary>
    internal const string SlotCase = "N09";
#endif
    private LinuxProtectedMetadata? _checkpointParent;
#if EVIDENCE_PRIVATE_N07 || EVIDENCE_PRIVATE_N09
    private SafeFileHandle? _allocationDirectory;
    private LinuxProtectedMetadata _checkpointDirectory;
#endif

    /// <summary>Retains the original named objects before READY delivery or before the sole SIGINT.</summary>
    /// <remarks>The caller owns the authenticated READY handler. The worker cannot proceed past
    /// the chosen allocation boundary until this operation completes.</remarks>
    internal byte[] CaptureAllocationCheckpoint(LinuxOwnerActivation owner, LinuxRunAccounts accounts,
        CancellationToken token)
    {
        lock (_gate)
        {
            RequireOwnedBy(owner, accounts, token);
            var parent = _outputParent ?? throw LinuxWorkspaceLayout.Invalid();
            if (_checkpointParent is not null || !DescriptorWritten) throw LinuxWorkspaceLayout.Invalid();
#if EVIDENCE_PRIVATE_N07
            var generation = parent.Parent ?? throw LinuxWorkspaceLayout.Invalid();
            var directory = Fd(generation.Handle);
            if (ReadSlotNames(parent.Handle).Count != 0 || MkdirAt(directory, OriginalName, 0x1c0) != 0)
                throw LinuxWorkspaceLayout.Invalid();
            _allocationDirectory = OpenAt2(directory, OriginalName, DirectoryFlags, 0, ChildResolution);
            LinuxWorkspaceLayout.RequireCreatedDirectory(LinuxProtectedMetadata.From(StatFd(_allocationDirectory)));
            if (Fchown(_allocationDirectory, accounts.WorkerUid, accounts.WorkerGid) != 0
                || Fchmod(_allocationDirectory, 0x1c0) != 0) throw LinuxWorkspaceLayout.Invalid();
            RequireOwnedBy(owner, accounts, token);
            const uint exchange = 2;
            if (ExchangeDirectories(directory, parent.Name, directory, OriginalName, exchange) != 0)
                throw LinuxWorkspaceLayout.Invalid();
#elif EVIDENCE_PRIVATE_N09
            _allocationDirectory = OpenAt2(Fd(parent.Handle), LinuxWorkspaceLayout.ArtifactSlot,
                DirectoryFlags, 0, ChildResolution);
#endif
#if EVIDENCE_PRIVATE_N07 || EVIDENCE_PRIVATE_N09
            _checkpointDirectory = LinuxProtectedMetadata.From(StatFd(_allocationDirectory));
#endif
            _checkpointParent = LinuxProtectedMetadata.From(StatFd(parent.Handle));
            return InspectAllocationCheckpoint("setup", 0, token);
        }
    }

    /// <summary>Checks both retained and named objects after the worker and pipes join, before custody.</summary>
    internal byte[] CloseAllocationCheckpoint(int signal, CancellationToken token)
    {
        lock (_gate)
        {
            var bytes = InspectAllocationCheckpoint("post_join", signal, token);
#if EVIDENCE_PRIVATE_N07 || EVIDENCE_PRIVATE_N09
            // Any earlier failure leaves the handle registered for CloseOriginalHandles.
            _allocationDirectory!.Dispose();
            _allocationDirectory = null;
#endif
            _checkpointParent = null;
            return bytes;
        }
    }

    private byte[] InspectAllocationCheckpoint(string phase, int signal, CancellationToken token)
    {
        RequireControlOwnedBy(_owner, _accounts, token);
        var parent = _outputParent ?? throw LinuxWorkspaceLayout.Invalid();
        var generation = parent.Parent ?? throw LinuxWorkspaceLayout.Invalid();
        var original = _checkpointParent ?? throw LinuxWorkspaceLayout.Invalid();
        original.RequireSameObject(parent.Metadata, LinuxWorkspaceLayout.Invalid, ancestor: true);
#if EVIDENCE_PRIVATE_N07
        RequireCheckpointDirectory(generation, OriginalName, parent.Handle, original);
        RequireCheckpointDirectory(generation, parent.Name, _allocationDirectory!, _checkpointDirectory);
#elif EVIDENCE_PRIVATE_N09
        RequireCheckpointDirectory(generation, parent.Name, parent.Handle, original, containsSlot: true);
        RequireCheckpointDirectory(parent, LinuxWorkspaceLayout.ArtifactSlot, _allocationDirectory!, _checkpointDirectory);
#else
        // Before allocation, even the original output parent's change times must be intact.
        original.RequireSameObject(parent.Metadata, LinuxWorkspaceLayout.Invalid);
        RequireCheckpointDirectory(generation, parent.Name, parent.Handle, original);
#endif
        Check(token, InspectionPurpose.Control);
        return LinuxSlotNegativeObservation.EncodeCheckpoint(SlotCase, phase, _layout.AccountData, original,
#if EVIDENCE_PRIVATE_N08
            null, signal);
#else
            _checkpointDirectory, signal);
#endif
    }

    private static void RequireCheckpointDirectory(DirectoryNode parent, string name, SafeFileHandle directory,
        LinuxProtectedMetadata expected, bool containsSlot = false)
    {
        RequireSameNamed(parent.Handle, name, expected);
        var names = ReadSlotNames(directory);
        if (containsSlot ? !names.SequenceEqual([LinuxWorkspaceLayout.ArtifactSlot], StringComparer.Ordinal) : names.Count != 0)
            throw LinuxWorkspaceLayout.Invalid();
        // Include mtime and ctime to reject even a create/delete between the two samples.
        LinuxProtectedMetadata.From(StatFd(directory)).RequireSameObject(expected, LinuxWorkspaceLayout.Invalid);
        RequireSameNamed(parent.Handle, name, expected);
    }

#if EVIDENCE_PRIVATE_N07
    [DllImport("libc", EntryPoint = "renameat2", SetLastError = true)]
    private static extern int ExchangeDirectories(int left, [MarshalAs(UnmanagedType.LPUTF8Str)] string leftName,
        int right, [MarshalAs(UnmanagedType.LPUTF8Str)] string rightName, uint flags);
#endif
}
#endif
