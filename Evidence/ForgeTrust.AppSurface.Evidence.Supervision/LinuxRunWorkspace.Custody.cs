using System.Runtime.InteropServices;
using System.Security.Cryptography;
using ForgeTrust.AppSurface.Evidence.Contracts;
using Microsoft.Win32.SafeHandles;
using static ForgeTrust.AppSurface.Evidence.Contracts.EvidenceLinuxFileSystem;
using static ForgeTrust.AppSurface.Evidence.Supervision.SupervisionCleanup;

namespace ForgeTrust.AppSurface.Evidence.Supervision;

internal sealed partial class LinuxRunWorkspace
{
    /// <summary>Gets closed data from this workspace's original private custody attempt, including a failed holder.</summary>
    /// <remarks>No reference to the native holder escapes; absence is not successful custody or account-release authority.</remarks>
    internal LinuxCustodyFailure? FirstCustodyFailure
    {
        get { lock (_gate) return _activeCustody?.FirstFailure; }
    }

    /// <summary>Maps one fixed artifact filename to its closed custody role; the result grants no filesystem authority.</summary>
    internal static LinuxCustodyNodeKind KindForEvidenceName(string? name) => name switch
    {
        "evidence-plan.json" => LinuxCustodyNodeKind.Plan,
        "evidence-manifest.json" => LinuxCustodyNodeKind.Manifest,
        "evidence-summary.json" => LinuxCustodyNodeKind.Summary,
        _ => throw LinuxWorkspaceLayout.Invalid(),
    };

    /// <summary>Compares detached inventory lists independent of enumeration order while preserving duplicate counts.</summary>
    internal static bool CustodyInventoriesMatch(IEnumerable<string> observed, IEnumerable<string> retained) =>
        observed.Order(StringComparer.Ordinal)
            .SequenceEqual(retained.Order(StringComparer.Ordinal), StringComparer.Ordinal);

    /// <summary>Claims and joins one native root transfer after actual server and worker settlement.</summary>
    /// <remarks>
    /// No pathname, Boolean, JSON receipt or callback supplies custody authority. Repeated callers observe
    /// the original transfer task and token, including failure. Beginning transfer irreversibly closes
    /// live workspace use. Partial transfer preserves paths and accounts for root quarantine.
    /// </remarks>
    internal Task<RootCustody> TakeRootCustodyAsync(EvidenceProtectedLaunchInput input, LinuxOwnerActivation owner,
        LinuxRunAccounts accounts, LinuxWorkerProcess worker, LinuxEmptyObservationControlServer server,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(input); ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(accounts); ArgumentNullException.ThrowIfNull(worker);
        ArgumentNullException.ThrowIfNull(server);
        var dispatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<RootCustody> execution;
        lock (_gate)
        {
            RequireAccountOwner(accounts, owner);
            if (_custodyExecution is not null)
            {
                if (!ReferenceEquals(input, _custodyInput) || !ReferenceEquals(worker, _custodyWorker)
                    || !ReferenceEquals(server, _custodyServer)) throw LinuxWorkspaceLayout.Invalid();
                return _custodyExecution;
            }
            if (_closed || _quarantined) throw LinuxWorkspaceLayout.Invalid();
            _custodyStarted = true;
            _custodyInput = input; _custodyWorker = worker; _custodyServer = server;
            execution = RootCustody.TakeActualAsync(this, input, owner, accounts, worker, server, token, dispatch.Task);
            _custodyExecution = execution;
        }
        dispatch.SetResult();
        return execution;
    }

    /// <summary>Privately issued retained root custody; data parsing and portable procedures cannot construct it.</summary>
    /// <remarks>
    /// All account-associated workspace nodes become root:root under a separate terminal policy, after
    /// whole-tree preflight and physical server/worker joins. Files and names are rechecked before each
    /// read or account release. This holder grants no successful-run claim, admission or accepted proof.
    /// Original owners close before issuance; root handles remain retained for final structural verification.
    /// </remarks>
    internal sealed class RootCustody : IDisposable
    {
        private readonly LinuxRunWorkspace _workspace;
        private readonly EvidenceProtectedLaunchInput _input;
        private readonly LinuxOwnerActivation _owner;
        private readonly LinuxRunAccounts _accounts;
        private readonly LinuxWorkerProcess _worker;
        private readonly LinuxEmptyObservationControlServer _server;
        private readonly List<CustodyNode> _nodes = [];
        private readonly object _sync = new();
        private readonly SupervisionCustodyTransfer _transfer = new();
        private int _issued;
        private bool _closed;
        private bool _failed;
        private Task? _accountClose;

        /// <summary>Gets immutable original transfer-fault data only, never the privately issued holder.</summary>
        internal LinuxCustodyFailure? FirstFailure => _transfer.Diagnostics.Reported;
        private readonly AsyncLocal<bool> _insideAccountClose = new();

        private RootCustody(LinuxRunWorkspace workspace, EvidenceProtectedLaunchInput input,
            LinuxOwnerActivation owner, LinuxRunAccounts accounts, LinuxWorkerProcess worker,
            LinuxEmptyObservationControlServer server)
        { _workspace = workspace; _input = input; _owner = owner; _accounts = accounts; _worker = worker; _server = server; }

        internal static async Task<RootCustody> TakeActualAsync(LinuxRunWorkspace workspace, EvidenceProtectedLaunchInput input,
            LinuxOwnerActivation owner, LinuxRunAccounts accounts, LinuxWorkerProcess worker,
            LinuxEmptyObservationControlServer server, CancellationToken token, Task dispatch)
        {
            await dispatch.ConfigureAwait(false);
            var custody = new RootCustody(workspace, input, owner, accounts, worker, server);
            lock (workspace._gate) workspace._activeCustody = custody;
            try
            {
                custody.At(LinuxCustodyOperation.Platform, null);
                LinuxProtectedDeployment.RequirePlatform();
                // The callbacks are fixed native methods on this privately constructed owner. No public
                // producer, configure hook or supplied procedure is imported into root transfer.
                await custody._transfer.RunAsync(custody.ValidateSettlementAsync,
                    () => custody.PreflightAsync(token), () => custody.MutateAsync(token),
                    custody.CloseOriginalOwnersAsync, () => custody.FinalRecheckAsync(token), token).ConfigureAwait(false);
                custody.Check(token);
                Interlocked.Exchange(ref custody._issued, 1);
                return custody;
            }
            catch (Exception error) when (Recoverable(error))
            {
                custody._transfer.Diagnostics.Report(custody._transfer.FirstFailure, error);
                custody._failed = true;
                workspace.Quarantine();
                try { custody.Dispose(); }
                catch (Exception closeError) when (Recoverable(closeError)) { /* Every retained handle was attempted. */ }
                throw LinuxWorkspaceLayout.Invalid();
            }
        }

        private Task ValidateSettlementAsync()
        {
            At(LinuxCustodyOperation.Settlement, null);
            _worker.RequireCustodyOwner(_input, _owner, _accounts, _workspace, _server, default);
            At(LinuxCustodyOperation.AccountOwner, null);
            _accounts.RequireControlOwnedBy(_owner, default);
            return Task.CompletedTask;
        }

        private Task PreflightAsync(CancellationToken token)
        {
            Check(token);
            At(LinuxCustodyOperation.NodeSelection, null);
            var ancestors = _workspace._nodes.Where(static node => node.Policy is null).ToArray();
            if (ancestors.Length != 2) throw LinuxWorkspaceLayout.Invalid();
            LinuxWorkspaceLayout.RequireGenerationParent(ancestors[0].Name, ancestors[1].Name);
            var slash = Add(null, "/", null, ancestors[0].Metadata, DirectoryFlags, 0, token);
            var run = Add(slash, "run", null, ancestors[1].Metadata, DirectoryFlags, ParentResolution, token);
            var generation = AddDirectory(run, _workspace._layout.Name, LinuxCustodyNodeKind.Generation, token);
            var control = AddDirectory(generation, "worker", LinuxCustodyNodeKind.Control, token);
            var broker = AddDirectory(control, "broker", LinuxCustodyNodeKind.Broker, token);
            var output = AddDirectory(generation, "output", LinuxCustodyNodeKind.Output, token);
            var raw = AddDirectory(generation, "raw-results", LinuxCustodyNodeKind.RawResults, token);
            _ = raw;
            var descriptor = Add(control, LinuxWorkspaceLayout.DescriptorName, LinuxCustodyNodeKind.Descriptor,
                _workspace._descriptorMetadata, 0x800 | 0x80000, ChildResolution, token);
            descriptor.Hash = Hash(descriptor, token);
            At(LinuxCustodyOperation.HashComparison, LinuxCustodyNodeKind.Descriptor);
            LinuxWorkspaceLayout.RequireDigest(descriptor.Hash, _workspace._descriptorHash);
            At(LinuxCustodyOperation.Settlement, LinuxCustodyNodeKind.Socket);
            Add(broker, LinuxControlListenerPolicy.SocketName, LinuxCustodyNodeKind.Socket,
                _server.RequireCustodySocket(token), PathFlags, ChildResolution, token);
            var outputNames = Names(output, token);
            At(LinuxCustodyOperation.InventoryPolicy, LinuxCustodyNodeKind.Output);
            LinuxCustodyData.RequireInventory(LinuxCustodyNodeKind.Output, outputNames);
            if (outputNames.Count != 0)
            {
                var slot = Add(output, LinuxWorkspaceLayout.ArtifactSlot, LinuxCustodyNodeKind.Slot,
                    null, DirectoryFlags, ChildResolution, token);
                var files = Names(slot, token);
                At(LinuxCustodyOperation.InventoryPolicy, LinuxCustodyNodeKind.Slot);
                LinuxCustodyData.RequireInventory(LinuxCustodyNodeKind.Slot, files);
                foreach (var name in files)
                {
                    var kind = LinuxRunWorkspace.KindForEvidenceName(name);
                    // Inspect through O_PATH before content open, so special files cannot stall a read.
                    At(LinuxCustodyOperation.Open, kind);
                    using var probe = OpenAt2(Fd(slot.Handle), name, PathFlags, 0, ChildResolution);
                    var expected = LinuxProtectedMetadata.From(Inspect(probe, kind));
                    At(LinuxCustodyOperation.OriginalPolicy, kind);
                    LinuxCustodyData.RequireOriginal(kind, expected, _workspace._layout.AccountData);
                    var file = Add(slot, name, kind, expected, 0x800 | 0x80000, ChildResolution, token);
                    file.Hash = Hash(file, token);
                }
            }
            RecheckTree(terminal: false, token);
            Check(token);
            return Task.CompletedTask;
        }

        private CustodyNode AddDirectory(CustodyNode parent, string name, LinuxCustodyNodeKind kind, CancellationToken token)
        {
            At(LinuxCustodyOperation.NodeSelection, kind);
            var original = _workspace._nodes.Single(node => node.Policy is not null
                && (kind == LinuxCustodyNodeKind.Generation ? node.Policy.ParentName is null : node.Name == name));
            return Add(parent, name, kind, original.Metadata, DirectoryFlags, ChildResolution, token);
        }

        private CustodyNode Add(CustodyNode? parent, string name, LinuxCustodyNodeKind? kind,
            LinuxProtectedMetadata? expected, ulong flags, ulong resolution, CancellationToken token)
        {
            Check(token);
            At(LinuxCustodyOperation.Open, kind);
            var handle = OpenAt2(parent is null ? -100 : Fd(parent.Handle), name, flags, 0, resolution);
            var node = new CustodyNode(handle, parent, name, kind);
            _nodes.Add(node); // Own before stat, policy, name or hash failure.
            node.Original = LinuxProtectedMetadata.From(Inspect(handle, kind));
            if (kind is null)
            {
                At(LinuxCustodyOperation.AncestorPolicy, null);
                LinuxWorkspaceLayout.RequireAncestor(node.Original);
            }
            else
            {
                At(LinuxCustodyOperation.OriginalPolicy, kind);
                LinuxCustodyData.RequireOriginal(kind.Value, node.Original, _workspace._layout.AccountData);
            }
            At(LinuxCustodyOperation.BaselineComparison, kind);
            if (expected is { } baseline)
                node.Original.RequireSameObject(baseline, LinuxWorkspaceLayout.Invalid, ancestor: IsDirectory(node.Original));
            RequireNamed(node, node.Original);
            Check(token);
            return node;
        }

        private Task MutateAsync(CancellationToken token)
        {
            RecheckTree(terminal: false, token);
            foreach (var node in _nodes.Where(static node => node.Kind.HasValue))
            {
                Check(token);
                RequireNamed(node, node.Original);
                LinuxProtectedMetadata.From(Inspect(node.Handle, node.Kind)).RequireSameObject(node.Original, LinuxWorkspaceLayout.Invalid);
                var permissions = IsDirectory(node.Original) ? 0x1c0u : node.Kind == LinuxCustodyNodeKind.Socket ? 0x180u : 0x100u;
                if (node.Kind == LinuxCustodyNodeKind.Socket)
                {
                    LinuxWorkspaceLayout.RequireMutation(ChangeSocketOwner(node));
                    LinuxWorkspaceLayout.RequireMutation(ChangeSocketMode(node, permissions));
                }
                else
                {
                    LinuxWorkspaceLayout.RequireMutation(ChangeOwner(node));
                    LinuxWorkspaceLayout.RequireMutation(ChangeMode(node, permissions));
                }
                node.Terminal = LinuxProtectedMetadata.From(Inspect(node.Handle, node.Kind));
                At(LinuxCustodyOperation.TerminalPolicy, node.Kind);
                LinuxCustodyData.RequireTerminal(node.Kind!.Value, node.Original, node.Terminal.Value);
                RequireNamed(node, node.Terminal.Value);
                Check(token);
            }
            RecheckTree(terminal: true, token);
            return Task.CompletedTask;
        }

        private Task CloseOriginalOwnersAsync() =>
            CloseOriginalOwnersAsync(_worker, () => _workspace.CloseOriginalForCustody(this), _transfer.Diagnostics);

        /// <summary>Joins the original worker disposal before closing the original workspace handles.</summary>
        /// <remarks>Always attempts both recoverable closes. A failure preserves the first diagnostic and
        /// rejects the transfer. This procedure cannot issue custody or grant account release.</remarks>
        internal static async Task CloseOriginalOwnersAsync(IAsyncDisposable worker, Action closeWorkspace,
            LinuxCustodyFailureLatch failures)
        {
            var failed = false;
            failures.At(LinuxCustodyOperation.OriginalOwnerClose, null);
            try { await worker.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) when (Recoverable(error))
            { failures.CaptureCurrent(SupervisionCustodyFailure.LocalCloseFailed, error); failed = true; }
            failures.At(LinuxCustodyOperation.OriginalOwnerClose, null);
            try { closeWorkspace(); }
            catch (Exception error) when (Recoverable(error))
            { failures.CaptureCurrent(SupervisionCustodyFailure.LocalCloseFailed, error); failed = true; }
            if (failed) throw LinuxWorkspaceLayout.Invalid();
        }

        private Task FinalRecheckAsync(CancellationToken token)
        {
            At(LinuxCustodyOperation.Settlement, null);
            _worker.RequireCustodyOwner(_input, _owner, _accounts, _workspace, _server, token);
            RecheckTree(terminal: true, token);
            Check(token);
            return Task.CompletedTask;
        }

        /// <summary>Rechecks this actual issued holder before the exact account reservation may be released.</summary>
        /// <remarks>Private native issuance, original references and complete root ownership remain required.</remarks>
        internal void RequireAccountRelease(LinuxRunAccounts accounts, LinuxOwnerActivation owner,
            LinuxWorkerProcess worker, CancellationToken token)
        {
            lock (_sync)
            {
                if (!ReferenceEquals(accounts, _accounts) || !ReferenceEquals(owner, _owner)
                    || !ReferenceEquals(worker, _worker) || Volatile.Read(ref _issued) == 0
                    || !_transfer.SuccessfulCompleted) throw LinuxWorkspaceLayout.Invalid();
                try
                {
                    _accounts.RequireWorkspaceCustody(_workspace);
                    _worker.RequireCustodyOwner(_input, _owner, _accounts, _workspace, _server, token);
                    RecheckTree(terminal: true, token);
                    Check(token);
                }
                catch (Exception error) when (Recoverable(error))
                { throw QuarantineAfterFailure(error); }
            }
        }

        /// <summary>Retains this actual root tree throughout strict account deletion and final native reinspection.</summary>
        /// <remarks>
        /// The original task is reserved before account I/O. Disposal cannot close root handles while it is
        /// pending. Repeated callers join the first token and task; failed cleanup cannot become successful.
        /// Account deletion does not itself grant a manifest claim or accepted consumer proof.
        /// </remarks>
        internal Task CloseAccountsAsync(CancellationToken token) =>
            StartCloseOnce(_sync, ref _accountClose, dispatch =>
            {
                Check(token);
                return CloseAccountsCoreAsync(dispatch, token);
            });

        private async Task CloseAccountsCoreAsync(Task dispatch, CancellationToken token)
        {
            await dispatch.ConfigureAwait(false);
            if (!await CloseAndRecheckAccountsAsync(() => RequireAccountRelease(_accounts, _owner, _worker, token),
                CloseOriginalAccountsAsync, RecordFailure).ConfigureAwait(false))
            {
                lock (_sync) _failed = true;
                _workspace.Quarantine();
                throw LinuxWorkspaceLayout.Invalid();
            }

            async Task CloseOriginalAccountsAsync()
            {
                try
                {
                    _insideAccountClose.Value = true;
                    At(LinuxCustodyOperation.AccountRelease, null);
                    await _accounts.CloseUnderCustodyAsync(this, token).ConfigureAwait(false);
                }
                finally { _insideAccountClose.Value = false; }
            }

            void RecordFailure(Exception error) => _transfer.Diagnostics.ReportAfterTransfer(_transfer.FirstFailure, error);
        }

        /// <summary>Checks the original custody, joins account closure, and rechecks the retained tree.</summary>
        /// <param name="requireRelease">The original owner, tree, and account checks for this release.</param>
        /// <param name="closeAccounts">The original custody-owned account close operation.</param>
        /// <param name="recordFailure">Retains each recoverable failure without replacing the first diagnostic.</param>
        /// <returns>Whether all three operations succeeded.</returns>
        /// <remarks>A failed initial check skips account closure. A recoverable error still allows the original final recheck.</remarks>
        internal static async Task<bool> CloseAndRecheckAccountsAsync(Action requireRelease, Func<Task> closeAccounts,
            Action<Exception> recordFailure)
        {
            var failed = false;
            try
            {
                requireRelease();
                await closeAccounts().ConfigureAwait(false);
            }
            catch (Exception error) when (Recoverable(error))
            { recordFailure(error); failed = true; }
            try { requireRelease(); }
            catch (Exception error) when (Recoverable(error))
            { recordFailure(error); failed = true; }
            return !failed;
        }

        /// <summary>Requires the private native account-close procedure's retained dispatch, not possession of metadata.</summary>
        /// <remarks>No injected callback receives this execution context; only the fixed account owner may use it.</remarks>
        internal void RequireAccountCleanupDispatch(LinuxRunAccounts accounts, CancellationToken token)
        {
            lock (_sync)
                if (!ReferenceEquals(accounts, _accounts) || !_insideAccountClose.Value
                    || _accountClose is not { IsCompleted: false }) throw LinuxWorkspaceLayout.Invalid();
            RequireAccountRelease(accounts, _owner, _worker, token);
        }

        /// <summary>Reads only a fixed retained root evidence file; bytes and JSON grant no authority.</summary>
        internal byte[] ReadFile(LinuxCustodyNodeKind kind, CancellationToken token)
        {
            lock (_sync)
            {
                var maximum = EvidenceFileLimit(kind);
                if (Volatile.Read(ref _issued) == 0) throw LinuxWorkspaceLayout.Invalid();
                try
                {
                    RecheckTree(terminal: true, token);
                    At(LinuxCustodyOperation.NodeSelection, kind);
                    var node = _nodes.SingleOrDefault(node => node.Kind == kind) ?? throw LinuxWorkspaceLayout.Invalid();
                    var expected = node.Terminal ?? throw LinuxWorkspaceLayout.Invalid();
                    var bytes = ReadVerifiedExtent(node.Handle, expected.Length, maximum, node.Hash,
                        () => Check(token), operation => At(operation, kind));
                    RecheckTree(terminal: true, token);
                    return bytes;
                }
                catch (Exception error) when (Recoverable(error))
                { throw QuarantineAfterFailure(error); }
            }
        }

        /// <summary>Selects the fixed count limit for the three readable evidence roles only.</summary>
        internal static int EvidenceFileLimit(LinuxCustodyNodeKind kind) => kind switch
        {
            LinuxCustodyNodeKind.Plan or LinuxCustodyNodeKind.Manifest => EvidenceCanonicalJson.MaximumInputBytes,
            LinuxCustodyNodeKind.Summary => EvidenceEmptyObservationFiles.MaximumSummaryBytes,
            _ => throw LinuxWorkspaceLayout.Invalid(),
        };

        /// <summary>Reads and verifies the exact measured extent without advancing the retained handle.</summary>
        /// <remarks>The holder selects the role-specific limit and rechecks the original terminal tree
        /// before and after reading. Each chunk uses the original deadline. This returns only detached bytes.</remarks>
        internal static byte[] ReadVerifiedExtent(SafeFileHandle handle, ulong length, int maximum, string? digest,
            Action check, Action<LinuxCustodyOperation> at)
        {
            if (maximum is <= 0 or > EvidenceCanonicalJson.MaximumInputBytes || length == 0 || length > (ulong)maximum)
                throw LinuxWorkspaceLayout.Invalid();
            var bytes = new byte[checked((int)length)];
            var offset = 0;
            while (offset < bytes.Length)
            {
                check();
                at(LinuxCustodyOperation.FileRead);
                offset += ReadRequiredChunk(handle, bytes.AsSpan(offset, Math.Min(4096, bytes.Length - offset)),
                    offset, LinuxWorkspaceLayout.Invalid);
            }
            at(LinuxCustodyOperation.HashEof);
            RequireEndOfFile(handle, offset, LinuxWorkspaceLayout.Invalid);
            LinuxWorkspaceLayout.RequireDigest(Convert.ToHexStringLower(SHA256.HashData(bytes)), digest);
            return bytes;
        }

        /// <summary>Verifies all three final files only after genuine protocol completion and normal physical worker exit.</summary>
        /// <remarks>
        /// The expected plan is resolved again from the original retained protected inputs. Pure file verification
        /// grants no admission or proof. Account deletion, every retained close and a final deadline check still
        /// must succeed before the run owner may return this detached manifest.
        /// </remarks>
        internal EvidenceManifest VerifyObservationFiles(CancellationToken token)
        {
            lock (_sync)
            {
                try
                {
                    if (Volatile.Read(ref _issued) == 0 || !_transfer.SuccessfulCompleted) throw LinuxWorkspaceLayout.Invalid();
                    _server.RequireSuccessfulCompletion(token);
                    _worker.RequireSuccessfulCompletion();
                    At(LinuxCustodyOperation.FileVerification, null);
                    var expected = EvidenceEmptyObservationPlan.FromInput(_input, token);
                    var manifest = EvidenceEmptyObservationFiles.Verify(expected,
                        ReadFile(LinuxCustodyNodeKind.Plan, token), ReadFile(LinuxCustodyNodeKind.Manifest, token),
                        ReadFile(LinuxCustodyNodeKind.Summary, token), token);
                    _server.RequireSuccessfulCompletion(token);
                    _worker.RequireSuccessfulCompletion();
                    RecheckTree(terminal: true, token);
                    Check(token);
                    return manifest;
                }
                catch (Exception error) when (Recoverable(error))
                { throw QuarantineAfterFailure(error); }
            }
        }

        private void RecheckTree(bool terminal, CancellationToken token)
        {
            Check(token);
            foreach (var node in _nodes)
            {
                var expected = terminal && node.Kind.HasValue
                    ? node.Terminal ?? throw LinuxWorkspaceLayout.Invalid() : node.Original;
                var value = LinuxProtectedMetadata.From(Inspect(node.Handle, node.Kind));
                value.RequireSameObject(expected, LinuxWorkspaceLayout.Invalid, ancestor: node.Kind is null);
                RequireNamed(node, expected);
                if (node.Kind.HasValue && IsDirectory(expected))
                {
                    var names = Names(node, token);
                    At(LinuxCustodyOperation.InventoryPolicy, node.Kind);
                    LinuxCustodyData.RequireInventory(node.Kind.Value, names);
                    At(LinuxCustodyOperation.InventoryComparison, node.Kind);
                    if (!LinuxRunWorkspace.CustodyInventoriesMatch(names, _nodes.Where(child => ReferenceEquals(child.Parent, node))
                        .Select(static child => child.Name))) throw LinuxWorkspaceLayout.Invalid();
                }
                else if (node.Hash is not null)
                {
                    var actualHash = Hash(node, token);
                    At(LinuxCustodyOperation.HashComparison, node.Kind);
                    LinuxWorkspaceLayout.RequireDigest(actualHash, node.Hash);
                }
                Check(token);
            }
        }

        private IReadOnlyList<string> Names(CustodyNode node, CancellationToken token)
        {
            // A new open-file description has an independent getdents cursor for each complete pass.
            At(LinuxCustodyOperation.Open, node.Kind);
            using var directory = OpenAt2(Fd(node.Handle), ".", DirectoryFlags, 0, ChildResolution);
            var expected = node.Terminal ?? node.Original;
            LinuxProtectedMetadata.From(Inspect(directory, node.Kind)).RequireSameObject(expected, LinuxWorkspaceLayout.Invalid);
            var names = LinuxDirectoryData.ReadNames(new byte[4096], maximumNames: 3, buffer =>
            {
                Check(token);
                At(LinuxCustodyOperation.InventoryRead, node.Kind);
                var count = ReadDirectory(directory, buffer);
                if (count != 0) At(LinuxCustodyOperation.InventoryDecode, node.Kind);
                return count;
            }, LinuxWorkspaceLayout.Invalid);
            LinuxProtectedMetadata.From(Inspect(directory, node.Kind)).RequireSameObject(expected, LinuxWorkspaceLayout.Invalid);
            RequireNamed(node, expected);
            Check(token);
            return names;
        }

        private string Hash(CustodyNode node, CancellationToken token)
        {
            var expected = node.Terminal ?? node.Original;
            LinuxProtectedMetadata.From(Inspect(node.Handle, node.Kind)).RequireSameObject(expected, LinuxWorkspaceLayout.Invalid);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var offset = LinuxRunWorkspace.AppendCountedHash(node.Handle, expected.Length, hash, () =>
            {
                Check(token);
                At(LinuxCustodyOperation.HashRead, node.Kind);
            });
            At(LinuxCustodyOperation.HashEof, node.Kind);
            RequireEndOfFile(node.Handle, offset, LinuxWorkspaceLayout.Invalid);
            LinuxProtectedMetadata.From(Inspect(node.Handle, node.Kind)).RequireSameObject(expected, LinuxWorkspaceLayout.Invalid);
            RequireNamed(node, expected); Check(token);
            At(LinuxCustodyOperation.HashFinalize, node.Kind);
            return Convert.ToHexStringLower(hash.GetHashAndReset());
        }

        private void Check(CancellationToken token)
        {
            At(LinuxCustodyOperation.Cancellation, _transfer.Diagnostics.CurrentNode);
            token.ThrowIfCancellationRequested();
            At(LinuxCustodyOperation.HolderState, _transfer.Diagnostics.CurrentNode);
            if (_closed || _failed) throw LinuxWorkspaceLayout.Invalid();
            At(LinuxCustodyOperation.OwnerIdentity, _transfer.Diagnostics.CurrentNode);
            _owner.RequireControlIdentity(token);
        }

        private static bool IsDirectory(LinuxProtectedMetadata value) => (value.Mode & 0xf000) == 0x4000;

        private void RequireNamed(CustodyNode node, LinuxProtectedMetadata expected)
        {
            At(LinuxCustodyOperation.NamedOpen, node.Kind);
            using var named = OpenAt2(node.Parent is null ? -100 : Fd(node.Parent.Handle), node.Name,
                PathFlags, 0, node.Parent is null ? 0 : node.Kind is null ? ParentResolution : ChildResolution);
            At(LinuxCustodyOperation.NamedStat, node.Kind);
            var value = LinuxProtectedMetadata.From(StatFd(named));
            At(LinuxCustodyOperation.NamedComparison, node.Kind);
            value.RequireSameObject(expected, LinuxWorkspaceLayout.Invalid, ancestor: node.Kind is null);
        }

        /// <summary>Closes every root-retained handle independently; never deletes paths or releases account ownership.</summary>
        public void Dispose()
        {
            lock (_sync)
            {
                if (_closed) return;
                if (_accountClose is { IsCompleted: false }) throw LinuxWorkspaceLayout.Invalid();
                _closed = true;
                if (!CloseInReverse(_nodes.Select(static node => node.Handle)))
                { _failed = true; _workspace.Quarantine(); throw LinuxWorkspaceLayout.Invalid(); }
            }
        }

        // These fixed native adapters add context only: arguments, return values and call counts stay identical.
        private Statx Inspect(SafeFileHandle handle, LinuxCustodyNodeKind? kind)
        { At(LinuxCustodyOperation.RetainedStat, kind); return StatFd(handle); }
        private int ChangeOwner(CustodyNode node)
        { At(LinuxCustodyOperation.Chown, node.Kind); return Fchown(node.Handle, 0, 0); }
        private int ChangeMode(CustodyNode node, uint permissions)
        { At(LinuxCustodyOperation.Chmod, node.Kind); return Fchmod(node.Handle, permissions); }
        private int ChangeSocketOwner(CustodyNode node)
        { At(LinuxCustodyOperation.Chown, node.Kind); return CustodyFchownAt(node.Handle, string.Empty, 0, 0, 0x1000); }
        private long ChangeSocketMode(CustodyNode node, uint permissions)
        { At(LinuxCustodyOperation.Chmod, node.Kind); return CustodyFchmodAt2(452, Fd(node.Handle), string.Empty, permissions, 0x1000); }

        private void At(LinuxCustodyOperation operation, LinuxCustodyNodeKind? node) =>
            _transfer.Diagnostics.At(operation, node);

        private EvidenceAdmissionException QuarantineAfterFailure(Exception error)
        {
            _transfer.Diagnostics.ReportAfterTransfer(_transfer.FirstFailure, error);
            _failed = true;
            _workspace.Quarantine();
            return LinuxWorkspaceLayout.Invalid();
        }

        private sealed class CustodyNode(SafeFileHandle handle, CustodyNode? parent, string name, LinuxCustodyNodeKind? kind)
        {
            internal SafeFileHandle Handle { get; } = handle;
            internal CustodyNode? Parent { get; } = parent;
            internal string Name { get; } = name;
            internal LinuxCustodyNodeKind? Kind { get; } = kind;
            internal LinuxProtectedMetadata Original { get; set; }
            internal LinuxProtectedMetadata? Terminal { get; set; }
            internal string? Hash { get; set; }
        }

        [DllImport("libc", EntryPoint = "fchownat", SetLastError = true)]
        private static extern int CustodyFchownAt(SafeFileHandle directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
            uint uid, uint gid, int flags);
        [DllImport("libc", EntryPoint = "syscall", SetLastError = true)]
        private static extern long CustodyFchmodAt2(long number, int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
            uint mode, int flags);
    }
}
