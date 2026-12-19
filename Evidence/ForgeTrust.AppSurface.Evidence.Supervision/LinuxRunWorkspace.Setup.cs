using ForgeTrust.AppSurface.Evidence.Contracts;
using Microsoft.Win32.SafeHandles;
using static ForgeTrust.AppSurface.Evidence.Contracts.EvidenceLinuxFileSystem;

namespace ForgeTrust.AppSurface.Evidence.Supervision;

internal sealed partial class LinuxRunWorkspace
{
    private SafeFileHandle? _setupSocket;
    private LinuxProtectedMetadata _setupSocketMetadata;
    private bool _setupRecovered;

    /// <summary>Pins the newly bound broker socket before assigning the generation's worker group.</summary>
    /// <remarks>Both the listener and the workspace retain the original inode. A failed bind must
    /// leave cleanup able to reclaim the exact socket without adopting a replacement by name.</remarks>
    internal void SealListenerSocket(LinuxOwnerActivation owner, LinuxRunAccounts accounts,
        LinuxProtectedMetadata created, CancellationToken token)
    {
        lock (_gate)
        {
            // Retain the just-created inode even if cancellation arrived during bind.
            RequireAccountOwner(accounts, owner);
            LinuxControlListenerPolicy.RequireCreated(created);
            if (_setupSocket is not null || _brokerDirectory is null || _setupRecovered || _custodyStarted)
                throw LinuxWorkspaceLayout.Invalid();
            _setupSocket = OpenAt2(Fd(_brokerDirectory.Handle), LinuxControlListenerPolicy.SocketName, PathFlags, 0, ChildResolution);
            _setupSocketMetadata = created;
            created.RequireSameObject(LinuxProtectedMetadata.From(StatFd(_setupSocket)), LinuxWorkspaceLayout.Invalid);
            RequireOwnedBy(owner, accounts, token);
            RequireSameNamed(_brokerDirectory.Handle, LinuxControlListenerPolicy.SocketName, created);
            SetSocketOwner(_setupSocket, _layout.WorkerGid, LinuxCustodyData.OriginalPermissions(LinuxCustodyNodeKind.Socket));
            var assigned = LinuxProtectedMetadata.From(StatFd(_setupSocket));
            LinuxControlListenerPolicy.RequireSealed(assigned, _layout.WorkerGid);
            _setupSocketMetadata = assigned;
        }
    }

    // Both operations address the retained O_PATH inode via AT_EMPTY_PATH. Never fall back to a pathname.
    private static void SetSocketOwner(SafeFileHandle socket, uint gid, uint mode)
    {
        LinuxWorkspaceLayout.RequireMutation(CustodyFchownAt(socket, string.Empty, 0, gid, 0x1000));
        LinuxWorkspaceLayout.RequireMutation(CustodyFchmodAt2(452, Fd(socket), string.Empty, mode, 0x1000));
    }

    /// <summary>Reclaims the original setup tree only during direct account close before worker reservation.</summary>
    /// <remarks>Account close blocks new reservations first. No descriptor, evidence slot or worker
    /// may exist. Preflight every retained name before mutation, then seal the outer directory first.
    /// This failed-run path cannot issue a root custody holder or a successful manifest.</remarks>
    internal void RecoverBeforeWorker(LinuxRunAccounts accounts, LinuxOwnerActivation owner, CancellationToken token)
    {
        lock (_gate)
        {
            RequireAccountOwner(accounts, owner);
            accounts.RequireUnstartedClose(this);
            if (_custodyStarted || _descriptorAttempted || _setupRecovered) throw LinuxWorkspaceLayout.Invalid();
            _lifetime.Quarantine();
            CheckSetupTree(SetupPhase.Interrupted, token);
            SetDirectoryOwnership(recover: true, token);
            if (_setupSocket is not null)
            {
                owner.RequireCleanup(token);
                RequireSameNamed(_brokerDirectory!.Handle, LinuxControlListenerPolicy.SocketName, _setupSocketMetadata);
                _setupSocketMetadata.RequireSameObject(LinuxProtectedMetadata.From(StatFd(_setupSocket)), LinuxWorkspaceLayout.Invalid);
                SetSocketOwner(_setupSocket, 0, LinuxCustodyData.TerminalPermissions(LinuxCustodyNodeKind.Socket));
                var after = LinuxProtectedMetadata.From(StatFd(_setupSocket));
                LinuxCustodyData.RequireTerminal(LinuxCustodyNodeKind.Socket, _setupSocketMetadata, after);
                _setupSocketMetadata = after;
            }
            CheckSetupTree(SetupPhase.Recovered, token);
            _setupRecovered = true;
        }
    }

    /// <summary>Rechecks sealed setup handles, their names and inventory throughout account deletion.</summary>
    internal void RequireRecoveredSetup(LinuxRunAccounts accounts, LinuxOwnerActivation owner, CancellationToken token)
    {
        lock (_gate)
        {
            RequireAccountOwner(accounts, owner);
            accounts.RequireUnstartedClose(this);
            if (!_setupRecovered) throw LinuxWorkspaceLayout.Invalid();
            CheckSetupTree(SetupPhase.Recovered, token);
        }
    }

    private void SetDirectoryOwnership(bool recover, CancellationToken token)
    {
        foreach (var node in _nodes)
        {
            if (node.Policy is not { } policy) continue;
            if (recover) _owner.RequireCleanup(token);
            else Check(token);
            RequireSameNamed(node.Parent!.Handle, node.Name, node.Metadata);
            node.Metadata.RequireSameObject(LinuxProtectedMetadata.From(StatFd(node.Handle)), LinuxWorkspaceLayout.Invalid);
            LinuxWorkspaceLayout.RequireMutation(Fchown(node.Handle, recover ? 0 : policy.Uid, recover ? 0 : policy.Gid));
            var permissions = recover ? LinuxCustodyData.TerminalPermissions(policy.Kind) : policy.Permissions;
            LinuxWorkspaceLayout.RequireMutation(Fchmod(node.Handle, permissions));
            var after = LinuxProtectedMetadata.From(StatFd(node.Handle));
            if (recover) LinuxCustodyData.RequireTerminal(policy.Kind, node.Metadata, after);
            else LinuxWorkspaceLayout.RequireDirectory(after, policy);
            RequireSameNamed(node.Parent.Handle, node.Name, after);
            node.Metadata = after;
        }
    }

    private enum SetupPhase { Created, Interrupted, Recovered }

    private void CheckSetupTree(SetupPhase phase, CancellationToken token)
    {
        void CheckOwner()
        {
            if (phase == SetupPhase.Created) Check(token);
            else _owner.RequireCleanup(token);
        }
        CheckOwner();
        foreach (var node in _nodes)
        {
            var current = LinuxProtectedMetadata.From(StatFd(node.Handle));
            if (node.Policy is null)
            {
                LinuxWorkspaceLayout.RequireAncestor(current);
                current.RequireSameObject(node.Metadata, LinuxWorkspaceLayout.Invalid, ancestor: true);
                using var named = OpenAt2(node.Parent is null ? -100 : Fd(node.Parent.Handle), node.Name,
                    PathFlags, 0, node.Parent is null ? 0 : ParentResolution);
                LinuxProtectedMetadata.From(StatFd(named)).RequireSameObject(current, LinuxWorkspaceLayout.Invalid, ancestor: true);
                continue;
            }
            if (phase == SetupPhase.Created)
            {
                LinuxWorkspaceLayout.RequireCreatedDirectory(current);
                current.RequireSameObject(node.Metadata, LinuxWorkspaceLayout.Invalid, ancestor: true);
            }
            else RequireSetupDirectoryMetadata(node.Metadata, current, node.Policy, _layout, phase == SetupPhase.Recovered);
            RequireSameNamed(node.Parent!.Handle, node.Name, current);
            using var directory = OpenAt2(Fd(node.Handle), ".", DirectoryFlags, 0, ChildResolution);
            var names = LinuxDirectoryData.ReadNames(new byte[4096], 3, buffer =>
            {
                CheckOwner();
                return ReadDirectory(directory, buffer);
            }, LinuxWorkspaceLayout.Invalid);
            var expected = _nodes.Where(child => ReferenceEquals(child.Parent, node)).Select(child => child.Name);
            if (ReferenceEquals(node, _brokerDirectory) && _setupSocket is not null)
                expected = expected.Append(LinuxControlListenerPolicy.SocketName);
            if (!CustodyInventoriesMatch(names, expected)) throw LinuxWorkspaceLayout.Invalid();
            current.RequireSameObject(LinuxProtectedMetadata.From(StatFd(node.Handle)), LinuxWorkspaceLayout.Invalid);
            node.Metadata = current;
        }
        if (_setupSocket is not null)
        {
            var socket = LinuxProtectedMetadata.From(StatFd(_setupSocket));
            RequireSetupSocketMetadata(_setupSocketMetadata, socket, _layout, phase == SetupPhase.Recovered);
            RequireSameNamed(_brokerDirectory!.Handle, LinuxControlListenerPolicy.SocketName, socket);
            _setupSocketMetadata = socket;
        }
        CheckOwner();
    }

    /// <summary>Checks a retained setup directory against its exact layout policy.</summary>
    /// <param name="pinned">The last retained sample of the original directory.</param>
    /// <param name="current">The new sample of the same directory handle.</param>
    /// <param name="directory">The exact policy instance from the supplied layout.</param>
    /// <param name="layout">The layout that owns the directory policy.</param>
    /// <param name="terminal">Requires the complete root-only recovery sample when true.</param>
    /// <remarks>
    /// Use this for setup directories, including interrupted ownership assignment. A missing or
    /// reconstructed policy rejects. Ancestors use the separate ancestor check, and sockets use
    /// <see cref="RequireSetupSocketMetadata"/>. These comparisons do not establish handle or name custody.
    /// </remarks>
    internal static void RequireSetupDirectoryMetadata(LinuxProtectedMetadata pinned, LinuxProtectedMetadata current,
        LinuxWorkspaceDirectoryPolicy directory, LinuxWorkspaceLayout layout, bool terminal)
    {
        if (directory is null || !layout.Directories.Any(policy => ReferenceEquals(policy, directory)))
            throw LinuxWorkspaceLayout.Invalid();
        RequireSetupMetadata(pinned, current, directory.Kind, uid: directory.Uid, gid: directory.Gid, terminal);
    }

    /// <summary>Checks the retained setup socket against the layout's worker group.</summary>
    /// <param name="pinned">The last retained sample of the original socket.</param>
    /// <param name="current">The new sample of the same socket handle.</param>
    /// <param name="layout">The layout that selects the worker group.</param>
    /// <param name="terminal">Requires the complete root-only recovery sample when true.</param>
    /// <remarks>Use this only for the original socket handle. Directory policies are checked separately by
    /// <see cref="RequireSetupDirectoryMetadata"/>. The caller must also verify the socket's retained name.</remarks>
    internal static void RequireSetupSocketMetadata(LinuxProtectedMetadata pinned, LinuxProtectedMetadata current,
        LinuxWorkspaceLayout layout, bool terminal) =>
        RequireSetupMetadata(pinned, current, LinuxCustodyNodeKind.Socket, uid: 0, gid: layout.WorkerGid, terminal);

    // Before recovery, accept only the pinned inode in its created, chowned or assigned state.
    // Terminal recovery requires the full retained root sample, including timestamps.
    private static void RequireSetupMetadata(LinuxProtectedMetadata pinned, LinuxProtectedMetadata current,
        LinuxCustodyNodeKind kind, uint uid, uint gid, bool terminal)
    {
        if (terminal)
        {
            LinuxCustodyData.RequireTerminal(kind, pinned, current);
            current.RequireSameObject(pinned, LinuxWorkspaceLayout.Invalid);
            return;
        }
        if (kind == LinuxCustodyNodeKind.Socket)
        {
            if (current.LinkCount != 1 || current.Length != 0 || (current.Mode & 0xf000) != 0xc000)
                throw LinuxWorkspaceLayout.Invalid();
        }
        else if ((current.Mode & 0xf000) != 0x4000 || current.LinkCount == 0) throw LinuxWorkspaceLayout.Invalid();
        var assigned = pinned with { Uid = uid, Gid = gid };
        var sealedMode = (ushort)((pinned.Mode & 0xf000) | LinuxCustodyData.OriginalPermissions(kind));
        if (!current.SameAncestorAs(pinned) && !current.SameAncestorAs(assigned)
            && !current.SameAncestorAs(assigned with { Mode = sealedMode })) throw LinuxWorkspaceLayout.Invalid();
    }
}
