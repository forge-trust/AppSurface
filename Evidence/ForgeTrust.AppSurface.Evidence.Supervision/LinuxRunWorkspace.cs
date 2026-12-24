using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.Evidence.Contracts;
using Microsoft.Win32.SafeHandles;
using static ForgeTrust.AppSurface.Evidence.Contracts.EvidenceLinuxFileSystem;
using static ForgeTrust.AppSurface.Evidence.Supervision.SupervisionCleanup;

namespace ForgeTrust.AppSurface.Evidence.Supervision;

/// <summary>One fixed directory policy, as data only.</summary>
/// <param name="Kind">The role shared by setup, recovery and native custody.</param>
/// <param name="Name">Fixed child name; empty selects the generation root.</param>
/// <param name="ParentName">Fixed parent policy name; null selects the retained /run ancestor.</param>
/// <param name="Uid">Required owner.</param>
/// <param name="Gid">Required group.</param>
internal sealed record LinuxWorkspaceDirectoryPolicy(LinuxCustodyNodeKind Kind, string Name, string? ParentName,
    uint Uid, uint Gid)
{
    /// <summary>Gets the assigned permission bits, including absence of extra special bits.</summary>
    internal ushort Permissions => LinuxCustodyData.OriginalPermissions(Kind);
}

/// <summary>Closed generation layout and metadata guards. None of these data APIs creates a workspace or account.</summary>
internal sealed class LinuxWorkspaceLayout
{
    /// <summary>Maximum descriptor bytes, counted before copying or native creation.</summary>
    internal const int MaximumDescriptorBytes = EvidenceWorkerDescriptorData.MaximumJsonBytes;
    /// <summary>Fixed descriptor filename.</summary>
    internal const string DescriptorName = "worker-control.json";
    /// <summary>Fixed worker-owned exclusive artifact allocation slot; workspace creation does not allocate it.</summary>
    internal const string ArtifactSlot = "evidence";

    private LinuxWorkspaceLayout(Guid id, LinuxRunAccountSnapshot accounts)
    {
        AccountData = accounts with { };
        Name = "appsurface-evidence-" + id.ToString("N");
        Root = PathUtils.PathUnder("/run", Name);
        GenerationDirectory = new(LinuxCustodyNodeKind.Generation, string.Empty, null, 0, accounts.WorkerGid);
        ControlDirectory = new(LinuxCustodyNodeKind.Control, "worker", string.Empty, 0, accounts.WorkerGid);
        BrokerDirectory = new(LinuxCustodyNodeKind.Broker, "broker", ControlDirectory.Name, 0, accounts.WorkerGid);
        OutputDirectory = new(LinuxCustodyNodeKind.Output, "output", string.Empty, accounts.WorkerUid, accounts.WorkerGid);
        RawResultsDirectory = new(LinuxCustodyNodeKind.RawResults, "raw-results", string.Empty, accounts.SubjectUid, accounts.ResultsGid);
        Directories = Array.AsReadOnly(new[]
        {
            GenerationDirectory, ControlDirectory, BrokerDirectory, OutputDirectory, RawResultsDirectory,
        });
        WorkerGid = accounts.WorkerGid;
        if (Encoding.UTF8.GetByteCount(ControlSocket) > 100) throw Invalid();
    }

    /// <summary>Gets the fixed generation component.</summary>
    internal string Name { get; }
    /// <summary>Gets the root-selected absolute generation path.</summary>
    internal string Root { get; }
    /// <summary>Gets the fixed control root, disjoint from the worker-owned output parent.</summary>
    internal string ControlRoot => PathUtils.PathUnder(Root, ControlDirectory.Name);
    /// <summary>Gets the bounded listener path; this does not bind a socket.</summary>
    internal string ControlSocket => PathUtils.PathUnder(ControlRoot, BrokerDirectory.Name, LinuxControlListenerPolicy.SocketName);
    /// <summary>Gets the fixed descriptor path.</summary>
    internal string DescriptorPath => PathUtils.PathUnder(ControlRoot, DescriptorName);
    /// <summary>Gets the worker's exclusively prepared 0700 artifact parent.</summary>
    internal string OutputParent => PathUtils.PathUnder(Root, OutputDirectory.Name);
    /// <summary>Gets the subject-owned results directory, not a claim of subject traversal through the outer root.</summary>
    internal string RawResultsRoot => PathUtils.PathUnder(Root, RawResultsDirectory.Name);
    /// <summary>Gets the copied selected worker group.</summary>
    internal uint WorkerGid { get; }
    /// <summary>Gets the complete copied account comparison data, including the subject's separate primary group.</summary>
    /// <remarks>Directory policies do not contain every group. This immutable value issues no actual account holder.</remarks>
    internal LinuxRunAccountSnapshot AccountData { get; }
    /// <summary>Gets the fixed generation policy beneath retained /run.</summary>
    internal LinuxWorkspaceDirectoryPolicy GenerationDirectory { get; }
    /// <summary>Gets the fixed root-owned worker control policy beneath the generation.</summary>
    internal LinuxWorkspaceDirectoryPolicy ControlDirectory { get; }
    /// <summary>Gets the fixed broker policy beneath worker control, not beneath output.</summary>
    internal LinuxWorkspaceDirectoryPolicy BrokerDirectory { get; }
    /// <summary>Gets the fixed worker-owned output policy beneath the generation.</summary>
    internal LinuxWorkspaceDirectoryPolicy OutputDirectory { get; }
    /// <summary>Gets the fixed subject-owned raw-result policy beneath the generation.</summary>
    internal LinuxWorkspaceDirectoryPolicy RawResultsDirectory { get; }
    /// <summary>Gets a detached read-only list of exact directory policies.</summary>
    internal ReadOnlyCollection<LinuxWorkspaceDirectoryPolicy> Directories { get; }

    /// <summary>Selects the retained directories required for authenticated control transport continuity.</summary>
    /// <remarks>
    /// Null denotes a retained root ancestor. Only the exact generation/control/broker policies belong to
    /// the control path; worker output and subject results remain mandatory for work inspection separately.
    /// An unknown or reconstructed policy rejects rather than silently skipping an unrecognized directory.
    /// This data comparison does not open a path, clear quarantine, or grant work or cleanup authority.
    /// </remarks>
    internal bool RequiresControlInspection(LinuxWorkspaceDirectoryPolicy? policy)
    {
        if (policy is null || ReferenceEquals(policy, GenerationDirectory)
            || ReferenceEquals(policy, ControlDirectory) || ReferenceEquals(policy, BrokerDirectory)) return true;
        if (ReferenceEquals(policy, OutputDirectory) || ReferenceEquals(policy, RawResultsDirectory)) return false;
        throw Invalid();
    }

    /// <summary>Validates distinct nonroot identity data and derives only the fixed /run layout.</summary>
    internal static LinuxWorkspaceLayout Create(Guid id, LinuxRunAccountSnapshot accounts)
    {
        if (id == Guid.Empty || accounts is null || !accounts.HasDistinctNonRootIdentities())
            throw Invalid();
        return new(id, accounts);
    }

    /// <summary>Requires an exact retained directory policy, ignoring child-list metadata only.</summary>
    internal static void RequireDirectory(LinuxProtectedMetadata value, LinuxWorkspaceDirectoryPolicy policy)
    {
        if (policy is null || value.Inode == 0 || value.Uid != policy.Uid || value.Gid != policy.Gid
            || value.Mode != (0x4000 | policy.Permissions)) throw Invalid();
    }

    /// <summary>Checks the fixed policy-parent relation as data only, without opening or selecting a path.</summary>
    internal static void RequireParent(LinuxWorkspaceDirectoryPolicy policy, LinuxWorkspaceDirectoryPolicy? parent)
    {
        if (policy is null || (policy.ParentName is null ? parent is not null : parent?.Name != policy.ParentName))
            throw Invalid();
    }

    /// <summary>Requires root-owned searchable / and /run ancestors without group/other write.</summary>
    internal static void RequireAncestor(LinuxProtectedMetadata value)
    {
        if (value.Uid != 0 || value.Gid != 0) throw Invalid();
        value.RequireAncestor(sharedTraversal: true);
    }

    /// <summary>Requires the sealed descriptor's root owner, worker read group, single link and exact size.</summary>
    internal static void RequireDescriptor(LinuxProtectedMetadata value, uint workerGid, int bytes)
    {
        if (bytes is < 1 or > MaximumDescriptorBytes || workerGid is 0 or uint.MaxValue
            || value.Inode == 0 || value.Uid != 0 || value.Gid != workerGid || value.Mode != 0x8120
            || value.LinkCount != 1 || value.Length != (ulong)bytes) throw Invalid(); // Regular 0440.
    }

    /// <summary>Checks a zero-on-success syscall immediately, before the next workspace mutation.</summary>
    /// <remarks>Includes the full-width return from the socket mode syscall.</remarks>
    internal static void RequireMutation(long status)
    {
        if (status != 0) throw Invalid();
    }

    /// <summary>Rejects an absent or changed retained digest before publishing any bytes.</summary>
    internal static void RequireDigest(string? actual, string? retained)
    {
        if (retained is null || actual != retained) throw Invalid();
    }

    /// <summary>Requires the literal generation parent beneath the retained filesystem root.</summary>
    /// <remarks>Directory names alone never authenticate the handles or their ownership.</remarks>
    internal static void RequireGenerationParent(string? root, string parent)
    {
        if (root != "/" || parent != "run") throw Invalid();
    }

    /// <summary>Requires a fresh root-owned, empty regular file with exactly one link before sealing.</summary>
    internal static void RequireCreatedDescriptor(LinuxProtectedMetadata value)
    {
        RequireCreatedRootNode(value, 0x8000);
        if (value.LinkCount != 1 || value.Length != 0) throw Invalid();
    }

    /// <summary>Requires a fresh root-owned directory with no bits beyond owner read, write, and search.</summary>
    internal static void RequireCreatedDirectory(LinuxProtectedMetadata value)
    {
        RequireCreatedRootNode(value, 0x4000);
        if ((value.Mode & 0x0fff & ~0x1c0) != 0) throw Invalid();
    }

    private static void RequireCreatedRootNode(LinuxProtectedMetadata value, int modeType)
    {
        if (value.Inode == 0 || value.Uid != 0 || value.Gid != 0 || (value.Mode & 0xf000) != modeType)
            throw Invalid();
    }

    /// <summary>Copies bounded root-selected bytes. JSON grammar and admission are separate caller obligations.</summary>
    internal static byte[] CopyDescriptor(byte[] bytes)
    {
        if (bytes is null || bytes.Length is < 1 or > MaximumDescriptorBytes) throw Invalid();
        return bytes.ToArray();
    }

    /// <summary>Creates a fixed failure with no selected path, account name, bytes or inner exception.</summary>
    internal static EvidenceAdmissionException Invalid() =>
        new("ASEVD402", "The protected run workspace is unavailable or changed.");
}

/// <summary>Fresh retained /run workspace owned by an actual armed owner and its actual accounts.</summary>
/// <remarks>
/// Never adopts an existing generation or child, and never removes worker artifacts. Creation/descriptor failure
/// preserves partial paths. A setup that never issued a worker must seal its original tree before account release. Creation
/// requires the account holder's actual RequireOwnedBy validation. No caller pathname selects a directory.
/// Descriptor publication is one attempt, even after failure. Publish after actual worker PID capture and before ready authentication.
/// The descriptor and broker are beneath the root-owned worker control directory, disjoint from output as
/// required by the existing worker descriptor grammar. Fixed parent policies select no caller-controlled path.
/// Readers, listeners and consumers must physically join before Dispose; closing FDs proves no account/group exit.
/// The subject cannot traverse the 0750 root with its separate groups. Future subject access to raw-results needs
/// genuine retained-descriptor/namespace composition, not relaxed modes or a new shared worker write permission.
/// Socket binding and root:worker 0660 sealing remain a separate owned-listener composition step.
/// </remarks>
internal sealed partial class LinuxRunWorkspace : IDisposable
{
    private const ulong DirectoryFlags = 0x10000 | 0x80000;
    private const ulong PathFlags = 0x200000 | 0x80000;
    private const ulong ParentResolution = 0x02 | 0x04 | 0x08;
    private const ulong ChildResolution = ParentResolution | 0x01;
    private readonly object _gate = new();
    private readonly LinuxOwnerActivation _owner;
    private readonly LinuxRunAccounts _accounts;
    private readonly LinuxWorkspaceLayout _layout;
    private readonly List<DirectoryNode> _nodes;
    private readonly SupervisionSingleAttempt _listenerCreation = new();
    private Task<RootCustody>? _custodyExecution;
    private EvidenceProtectedLaunchInput? _custodyInput;
    private LinuxWorkerProcess? _custodyWorker;
    private LinuxEmptyObservationControlServer? _custodyServer;
    private RootCustody? _activeCustody;
    private bool _custodyStarted;
    private DirectoryNode? _controlRoot;
    private DirectoryNode? _brokerDirectory;
    private DirectoryNode? _outputParent;
    private SafeFileHandle? _descriptor;
    private LinuxProtectedMetadata _descriptorMetadata;
    private string? _descriptorHash;
    private bool _descriptorAttempted;
    private readonly LinuxWorkspaceLifetime _lifetime = new();

    private LinuxRunWorkspace(LinuxOwnerActivation owner, LinuxRunAccounts accounts,
        LinuxWorkspaceLayout layout, List<DirectoryNode> nodes)
    { _owner = owner; _accounts = accounts; _layout = layout; _nodes = nodes; }

    /// <summary>Gets the fixed bounded UNIX socket path, without creating or adopting a listener.</summary>
    internal string ControlSocket => _layout.ControlSocket;
    /// <summary>Gets the actually prepared worker-owned 0700 artifact parent path.</summary>
    internal string OutputParent => _layout.OutputParent;
    /// <summary>Gets the prepared raw result path; no subject traversal is inferred.</summary>
    internal string RawResultsRoot => _layout.RawResultsRoot;
    /// <summary>Gets immutable layout comparison data; it cannot reconstruct native workspace ownership.</summary>
    internal LinuxWorkspaceLayout Layout => _layout;
    /// <summary>Gets the measured output-parent identity for the existing exclusive allocator.</summary>
    internal EvidenceLinuxArtifactIdentity OutputParentIdentity
    {
        get
        {
            var value = (_outputParent ?? throw LinuxWorkspaceLayout.Invalid()).Metadata;
            return new(value.DeviceMajor, value.DeviceMinor, value.Inode, value.Uid, value.Gid);
        }
    }
    /// <summary>Gets whether a single descriptor attempt completed all sealing and byte rechecks.</summary>
    internal bool DescriptorWritten { get { lock (_gate) return _lifetime.ControlAvailable && _descriptor is not null; } }
    /// <summary>Gets the actual sealed byte digest as data, or null before successful publication.</summary>
    internal string? DescriptorSha256 { get { lock (_gate) return _descriptorHash; } }

    /// <summary>Exclusively creates this generation, its three children and the nested broker under protected /run.</summary>
    /// <remarks>Builds root-only directories first. The account owner retains the actual handles before
    /// the first group assignment, including on failure. Earlier failures close only root-owned handles.</remarks>
    internal static LinuxRunWorkspace Create(LinuxOwnerActivation owner, LinuxRunAccounts accounts,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(accounts);
        var nodes = new List<DirectoryNode>();
        return LinuxWorkspaceLifetime.Acquire(CreateWorkspace,
            () => CloseInReverse(nodes.Select(static node => node.Handle)), LinuxWorkspaceLayout.Invalid);

        LinuxRunWorkspace CreateWorkspace()
        {
            LinuxProtectedDeployment.RequirePlatform();
            owner.RequireActive(token);
            accounts.RequireOwnedBy(owner, token);
            var layout = LinuxWorkspaceLayout.Create(owner.RunId, new(accounts.WorkerUid, accounts.WorkerGid,
                accounts.SubjectUid, accounts.SubjectGid, accounts.ResultsGid));
            var result = new LinuxRunWorkspace(owner, accounts, layout, nodes);
            var slash = result.AddAncestor(null, "/", token);
            var run = result.AddAncestor(slash, "run", token);
            var generation = result.CreateDirectory(run, layout.GenerationDirectory, token);
            var control = result.CreateDirectory(generation, layout.ControlDirectory, token);
            var broker = result.CreateDirectory(control, layout.BrokerDirectory, token);
            var output = result.CreateDirectory(generation, layout.OutputDirectory, token);
            result.CreateDirectory(generation, layout.RawResultsDirectory, token);
            result._controlRoot = control;
            result._brokerDirectory = broker;
            result._outputParent = output;
            lock (result._gate)
            {
                accounts.RetainWorkspaceForCustody(result, owner);
                nodes = []; // Even partial assignment now belongs to the original account close.
                result.CheckSetupTree(SetupPhase.Created, token);
                result.SetDirectoryOwnership(recover: false, token);
                result.Recheck(token);
            }
            return result;
        }
    }

    /// <summary>Checks only the private original references before accounts reserve this pending workspace.</summary>
    /// <remarks>No I/O, directory creation, custody transfer or account release is established by this check.</remarks>
    internal void RequireAccountOwner(LinuxRunAccounts accounts, LinuxOwnerActivation owner)
    {
        if (!ReferenceEquals(accounts, _accounts) || !ReferenceEquals(owner, _owner)) throw LinuxWorkspaceLayout.Invalid();
    }

    /// <summary>Claims the one listener attempt and opens its retained, fixed broker parent for the actual owner.</summary>
    /// <remarks>
    /// Claims before opening; failure prevents retry. Only the same authenticated owner and account holder may
    /// obtain this handle. The listener must own and close it after its actual accepts and connection closes join.
    /// This does not bind a socket, publish a descriptor, or admit the worker. A collision is never unlinked.
    /// </remarks>
    internal SafeFileHandle ClaimListenerParent(LinuxOwnerActivation owner, LinuxRunAccounts accounts,
        CancellationToken token)
    {
        lock (_gate)
        {
            SafeFileHandle? handle = null;
            try
            {
                RequireOwnedBy(owner, accounts, token);
                _listenerCreation.Claim();
                var parent = _controlRoot ?? throw LinuxWorkspaceLayout.Invalid();
                var broker = _brokerDirectory ?? throw LinuxWorkspaceLayout.Invalid();
                handle = OpenAt2(Fd(parent.Handle), broker.Name, DirectoryFlags, 0, ChildResolution);
                var current = LinuxProtectedMetadata.From(StatFd(handle));
                LinuxWorkspaceLayout.RequireDirectory(current, _layout.BrokerDirectory);
                current.RequireSameObject(broker.Metadata, LinuxWorkspaceLayout.Invalid, ancestor: true);
                RequireOwnedBy(owner, accounts, token);
                var result = handle; handle = null;
                return result;
            }
            catch { _lifetime.Quarantine(); throw; }
            finally { handle?.Dispose(); }
        }
    }

    /// <summary>Rechecks this actual workspace and its original owner/accounts; data cannot reconstruct this binding.</summary>
    /// <remarks>Use before and after listener binding and every worker-sensitive operation; cleanup custody is separate.</remarks>
    internal void RequireOwnedBy(LinuxOwnerActivation owner, LinuxRunAccounts accounts, CancellationToken token)
    {
        lock (_gate)
        {
            RequireAccountOwner(accounts, owner);
            Recheck(token);
        }
    }

    /// <summary>Rechecks the same native workspace for transport continuity after work admission closes.</summary>
    /// <remarks>
    /// Does not clear quarantine, alter permissions, release custody or publish a descriptor. An I/O
    /// cancellation supplies no successful check; native checks use the original owner's deadline.
    /// The retained root/generation/control/broker path and sealed descriptor are inspected independently
    /// of worker output and subject results, whose substitution must not prevent authenticated stop/wait.
    /// </remarks>
    internal void RequireControlOwnedBy(LinuxOwnerActivation owner, LinuxRunAccounts accounts, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (_gate)
        {
            RequireAccountOwner(accounts, owner);
            _lifetime.RecheckControl(() => RecheckCore(default, InspectionPurpose.Control));
        }
        token.ThrowIfCancellationRequested();
    }

    /// <summary>Exclusively writes root-selected descriptor bytes as 0640, fsyncs, seals 0440 and retains a reader.</summary>
    /// <remarks>The attempt is latched before native dispatch. Failure quarantines and forbids retry/worker launch.</remarks>
    internal void WriteDescriptor(byte[] bytes, CancellationToken token)
    {
        lock (_gate)
        {
            SafeFileHandle? writer = null;
            SafeFileHandle? reader = null;
            _descriptorHash = LinuxWorkspaceLifetime.Acquire(Seal, CloseRemaining, LinuxWorkspaceLayout.Invalid,
                _lifetime.Quarantine);

            string Seal()
            {
                Check(token);
                var snapshot = LinuxWorkspaceLayout.CopyDescriptor(bytes);
                if (_descriptorAttempted) throw LinuxWorkspaceLayout.Invalid();
                _descriptorAttempted = true;
                RecheckDirectories(token);
                var parent = _controlRoot ?? throw LinuxWorkspaceLayout.Invalid();
                writer = OpenAt2(Fd(parent.Handle), LinuxWorkspaceLayout.DescriptorName,
                    0x01 | 0x40 | 0x80 | 0x800 | 0x20000 | 0x80000, 0x1a0, ChildResolution);
                var created = LinuxProtectedMetadata.From(StatFd(writer));
                LinuxWorkspaceLayout.RequireCreatedDescriptor(created);
                RequireSameNamed(parent.Handle, LinuxWorkspaceLayout.DescriptorName, created);
                Check(token);
                LinuxWorkspaceLayout.RequireMutation(Fchown(writer, 0, _layout.WorkerGid));
                LinuxWorkspaceLayout.RequireMutation(Fchmod(writer, 0x1a0));
                WriteDescriptorBytes(writer, snapshot, () => Check(token));
                LinuxWorkspaceLayout.RequireMutation(Fsync(writer));
                Check(token);
                LinuxWorkspaceLayout.RequireMutation(Fchmod(writer, 0x120));
                var sealedMetadata = LinuxProtectedMetadata.From(StatFd(writer));
                LinuxWorkspaceLayout.RequireDescriptor(sealedMetadata, _layout.WorkerGid, snapshot.Length);
                RequireSameNamed(parent.Handle, LinuxWorkspaceLayout.DescriptorName, sealedMetadata);
                reader = OpenAt2(Fd(parent.Handle), LinuxWorkspaceLayout.DescriptorName,
                    0x80000 | 0x800, 0, ChildResolution);
                LinuxProtectedMetadata.From(StatFd(reader)).RequireSameObject(sealedMetadata, LinuxWorkspaceLayout.Invalid);
                var hash = HashDescriptor(reader, sealedMetadata, token);
                LinuxWorkspaceLayout.RequireDigest(hash, Convert.ToHexStringLower(SHA256.HashData(snapshot)));
                writer.Dispose(); writer = null;
                RecheckDirectories(token);
                RequireSameNamed(parent.Handle, LinuxWorkspaceLayout.DescriptorName, sealedMetadata);
                Check(token);
                _descriptorMetadata = sealedMetadata;
                _descriptor = reader;
                reader = null;
                return hash;
            }

            void CloseRemaining()
            {
                var closed = CloseInReverse(new[] { writer, reader }.OfType<SafeFileHandle>());
                if (!closed) _lifetime.Quarantine();
            }
        }
    }

    /// <summary>Rechecks actual directory/name policy and sealed descriptor bytes against the original owner deadline.</summary>
    internal void Recheck(CancellationToken token)
    {
        lock (_gate)
            _lifetime.RecheckWork(() => RecheckCore(token, InspectionPurpose.Work), token, _owner.CloseWorkAdmission);
    }

    private void RecheckCore(CancellationToken token, InspectionPurpose purpose)
    {
        Check(token, purpose);
        RecheckDirectories(token, purpose);
        if (_descriptor is not null)
        {
            LinuxWorkspaceLayout.RequireDescriptor(_descriptorMetadata, _layout.WorkerGid,
                checked((int)_descriptorMetadata.Length));
            var parent = _controlRoot ?? throw LinuxWorkspaceLayout.Invalid();
            RequireSameNamed(parent.Handle, LinuxWorkspaceLayout.DescriptorName, _descriptorMetadata);
            LinuxWorkspaceLayout.RequireDigest(HashDescriptor(_descriptor, _descriptorMetadata, token, purpose), _descriptorHash);
            RequireSameNamed(parent.Handle, LinuxWorkspaceLayout.DescriptorName, _descriptorMetadata);
        }
        RecheckDirectories(token, purpose);
        Check(token, purpose);
    }

    /// <summary>Irreversibly closes workspace use without deleting any directory, descriptor or artifact.</summary>
    internal void Quarantine() { lock (_gate) _lifetime.Quarantine(); }

    /// <summary>Closes all retained FDs after users join; keeps paths and artifacts for root custody.</summary>
    public void Dispose()
    {
        lock (_gate) _lifetime.CloseWorkspace(_custodyStarted, _custodyExecution, CloseOriginalHandles);
    }

    private void CloseOriginalForCustody(RootCustody custody)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(custody, _activeCustody)) throw LinuxWorkspaceLayout.Invalid();
            // Only the active root holder may close the originals during its own pending transfer.
            _lifetime.Close(null, CloseOriginalHandles);
        }
    }

#if EVIDENCE_PRIVATE_SLOT
    private static IReadOnlyList<string> ReadSlotNames(SafeFileHandle directory)
    {
        using var inventory = OpenAt2(Fd(directory), ".", DirectoryFlags, 0, 0);
        return LinuxDirectoryData.ReadNames(new byte[4096], 1,
            buffer => ReadDirectory(inventory, buffer), LinuxWorkspaceLayout.Invalid);
    }
#endif

    private bool CloseOriginalHandles()
    {
        var handles = _nodes.Select(static node => node.Handle).ToList();
        if (_setupSocket is not null) handles.Add(_setupSocket);
#if EVIDENCE_PRIVATE_N05 || EVIDENCE_PRIVATE_N06
        var fixture = _slotNegativeFixture;
        if (fixture is not null)
        {
            handles.Add(fixture.Occupied);
            handles.Add(fixture.Sentinel);
        }
#endif
#if EVIDENCE_PRIVATE_N07 || EVIDENCE_PRIVATE_N09
        if (_allocationDirectory is not null) handles.Add(_allocationDirectory);
#endif
        var closed = CloseRetainedWorkspaceHandles(handles, _descriptor);
#if EVIDENCE_PRIVATE_N05 || EVIDENCE_PRIVATE_N06
        if (fixture is not null && fixture.Occupied.IsClosed && fixture.Sentinel.IsClosed)
            _slotNegativeFixture = null;
#endif
        return closed;
    }

    /// <summary>Closes the original sealed descriptor and retained directories.</summary>
    /// <param name="directories">The caller's ordered directory handle snapshot. Appends the descriptor when present.</param>
    /// <param name="descriptor">The original read handle, when the descriptor was sealed.</param>
    /// <returns>Whether every close succeeded. The caller still owns quarantine and custody decisions.</returns>
    internal static bool CloseRetainedWorkspaceHandles(List<SafeFileHandle> directories, SafeFileHandle? descriptor)
    {
        if (descriptor is not null) directories.Add(descriptor);
        return CloseInReverse(directories);
    }

    private DirectoryNode AddAncestor(DirectoryNode? parent, string name, CancellationToken token)
    {
        Check(token);
        var handle = OpenAt2(parent is null ? -100 : Fd(parent.Handle), name,
            DirectoryFlags, 0, parent is null ? 0 : ParentResolution);
        var node = new DirectoryNode(handle, parent, name, null);
        _nodes.Add(node); // Retain before stat or policy failure.
        node.Metadata = LinuxProtectedMetadata.From(StatFd(handle));
        LinuxWorkspaceLayout.RequireAncestor(node.Metadata);
        Check(token);
        return node;
    }

    private DirectoryNode CreateDirectory(DirectoryNode parent, LinuxWorkspaceDirectoryPolicy policy,
        CancellationToken token)
    {
        Check(token); RecheckDirectories(token, InspectionPurpose.Staging);
        LinuxWorkspaceLayout.RequireParent(policy, parent.Policy);
        if (policy.ParentName is null) LinuxWorkspaceLayout.RequireGenerationParent(parent.Parent?.Name, parent.Name);
        var name = policy.ParentName is null ? _layout.Name : policy.Name;
        LinuxWorkspaceLayout.RequireMutation(MkdirAt(Fd(parent.Handle), name, 0x1c0));
        Check(token);
        var handle = OpenAt2(Fd(parent.Handle), name, DirectoryFlags, 0, ChildResolution);
        var node = new DirectoryNode(handle, parent, name, policy);
        _nodes.Add(node);
        node.Metadata = LinuxProtectedMetadata.From(StatFd(handle));
        LinuxWorkspaceLayout.RequireCreatedDirectory(node.Metadata);
        RequireSameNamed(parent.Handle, name, node.Metadata);
        Check(token);
        return node;
    }

    private void RecheckDirectories(CancellationToken token, InspectionPurpose purpose = InspectionPurpose.Work)
    {
        foreach (var node in _nodes)
        {
            Check(token, purpose);
            if (purpose == InspectionPurpose.Staging || _layout.RequiresControlInspection(node.Policy)) InspectDirectory(node);
            else if (purpose == InspectionPurpose.Work) _lifetime.InspectOutput(() => InspectDirectory(node));
            Check(token, purpose);
        }

        void InspectDirectory(DirectoryNode node)
        {
            var current = LinuxProtectedMetadata.From(StatFd(node.Handle));
            if (node.Policy is null) LinuxWorkspaceLayout.RequireAncestor(current);
            else if (purpose == InspectionPurpose.Staging) LinuxWorkspaceLayout.RequireCreatedDirectory(current);
            else LinuxWorkspaceLayout.RequireDirectory(current, node.Policy);
            current.RequireSameObject(node.Metadata, LinuxWorkspaceLayout.Invalid, ancestor: true);
            if (node.Parent is null)
            {
                using var named = OpenAt2(-100, "/", PathFlags, 0, 0);
                LinuxProtectedMetadata.From(StatFd(named)).RequireSameObject(node.Metadata, LinuxWorkspaceLayout.Invalid, ancestor: true);
            }
            else RequireSameNamed(node.Parent.Handle, node.Name, node.Metadata, node.Policy is null);
        }
    }

    private static void RequireSameNamed(SafeFileHandle parent, string name,
        LinuxProtectedMetadata expected, bool allowMount = false)
    {
        using var named = OpenAt2(Fd(parent), name, PathFlags, 0, allowMount ? ParentResolution : ChildResolution);
        var current = LinuxProtectedMetadata.From(StatFd(named));
        current.RequireSameObject(expected, LinuxWorkspaceLayout.Invalid, ancestor: (expected.Mode & 0xf000) == 0x4000);
    }

    private string HashDescriptor(SafeFileHandle file, LinuxProtectedMetadata expected, CancellationToken token,
        InspectionPurpose purpose = InspectionPurpose.Work)
    {
        Check(token, purpose);
        LinuxProtectedMetadata.From(StatFd(file)).RequireSameObject(expected, LinuxWorkspaceLayout.Invalid);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void CheckRead() => Check(token, purpose);
        ReadDescriptorExtent(file, expected.Length, hash, CheckRead);
        LinuxProtectedMetadata.From(StatFd(file)).RequireSameObject(expected, LinuxWorkspaceLayout.Invalid);
        Check(token, purpose);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>Writes the copied descriptor through the original retained writer without changing its position.</summary>
    /// <param name="writer">The already validated writable handle.</param>
    /// <param name="bytes">The original bounded byte snapshot.</param>
    /// <param name="check">The original owner check before and after each positional write.</param>
    /// <remarks>The caller owns file creation, permission changes, flushing and read-back verification.</remarks>
    internal static void WriteDescriptorBytes(SafeFileHandle writer, ReadOnlySpan<byte> bytes, Action check)
    {
        const int chunkSize = 4096;
        for (var offset = 0; offset < bytes.Length; offset += chunkSize)
        {
            check();
            RandomAccess.Write(writer, bytes.Slice(offset, Math.Min(chunkSize, bytes.Length - offset)), offset);
            check();
        }
    }

    /// <summary>Reads the exact retained extent and rejects trailing bytes before the caller's final metadata check.</summary>
    /// <param name="file">The original sealed descriptor read handle.</param>
    /// <param name="length">The length recorded for that handle.</param>
    /// <param name="hash">The caller's digest accumulator.</param>
    /// <param name="check">The existing owner check around each counted read.</param>
    internal static void ReadDescriptorExtent(SafeFileHandle file, ulong length, IncrementalHash hash, Action check)
    {
        var offset = AppendCountedHash(file, length, hash, check, check);
        RequireEndOfFile(file, offset, LinuxWorkspaceLayout.Invalid);
    }

    /// <summary>Hashes the counted extent of an already retained file in fixed positional chunks.</summary>
    /// <param name="file">The original retained read handle.</param>
    /// <param name="length">The expected size from the caller's retained metadata.</param>
    /// <param name="hash">The caller's digest accumulator.</param>
    /// <param name="beforeRead">The existing check and diagnostics immediately before each chunk.</param>
    /// <param name="afterRead">The existing per-chunk check after hashing, when required.</param>
    /// <returns>The offset at which the caller must separately verify EOF and retained metadata.</returns>
    /// <remarks>The caller retains handle ownership, initial and final identity checks, and the original deadline.</remarks>
    internal static long AppendCountedHash(SafeFileHandle file, ulong length, IncrementalHash hash,
        Action beforeRead, Action? afterRead = null) =>
        ReadCountedChunks(file, length, new byte[4096], beforeRead, chunk =>
        {
            hash.AppendData(chunk.Span);
            afterRead?.Invoke();
        }, LinuxWorkspaceLayout.Invalid);

    private void Check(CancellationToken token, InspectionPurpose purpose = InspectionPurpose.Work)
    {
        if (_custodyStarted || !_lifetime.ControlAvailable) throw LinuxWorkspaceLayout.Invalid();
        token.ThrowIfCancellationRequested();
        if (purpose != InspectionPurpose.Control)
        {
            _lifetime.RequireOpen();
            _owner.RequireActive(token);
            _accounts.RequireOwnedBy(_owner, token);
        }
        else
        {
            _owner.RequireControlIdentity(token);
            _accounts.RequireControlOwnedBy(_owner, token);
        }
        token.ThrowIfCancellationRequested();
    }

    private enum InspectionPurpose { Staging, Work, Control }

    private sealed class DirectoryNode(SafeFileHandle handle, DirectoryNode? parent, string name,
        LinuxWorkspaceDirectoryPolicy? policy)
    {
        internal SafeFileHandle Handle { get; } = handle;
        internal DirectoryNode? Parent { get; } = parent;
        internal string Name { get; } = name;
        internal LinuxWorkspaceDirectoryPolicy? Policy { get; } = policy;
        internal LinuxProtectedMetadata Metadata { get; set; }
    }
    [DllImport("libc", EntryPoint = "fchown", SetLastError = true)]
    private static extern int Fchown(SafeFileHandle handle, uint uid, uint gid);
    [DllImport("libc", EntryPoint = "fchmod", SetLastError = true)]
    private static extern int Fchmod(SafeFileHandle handle, uint permissions);
    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static extern int Fsync(SafeFileHandle handle);
}
