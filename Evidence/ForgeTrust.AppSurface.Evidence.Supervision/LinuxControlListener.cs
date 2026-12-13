using System.Net.Sockets;
using System.Runtime.InteropServices;
using ForgeTrust.AppSurface.Evidence.Contracts;
using Microsoft.Win32.SafeHandles;
using static ForgeTrust.AppSurface.Evidence.Contracts.EvidenceLinuxFileSystem;
using static ForgeTrust.AppSurface.Evidence.Supervision.SupervisionCleanup;

namespace ForgeTrust.AppSurface.Evidence.Supervision;

/// <summary>Validates listener metadata and normalizes the original socket accept outcome.</summary>
internal static class LinuxControlListenerPolicy
{
    /// <summary>Fixed filename beneath the actual retained broker parent.</summary>
    internal const string SocketName = "control.sock";
    /// <summary>Maximum retained accepted connections and native pending connection backlog.</summary>
    internal const int MaximumConnections = 32;

    /// <summary>Requires a fresh root-created single-link socket inode, before descriptor-relative sealing.</summary>
    internal static void RequireCreated(LinuxProtectedMetadata value)
    {
        if (value.Inode == 0 || value.Uid != 0 || value.Gid != 0 || value.LinkCount != 1 || value.Length != 0
            || (value.Mode & 0xf000) != 0xc000 || (value.Mode & 0x0e00) != 0) throw Invalid();
    }

    /// <summary>Requires the exact root:worker 0660 socket policy, without extra permission or special bits.</summary>
    internal static void RequireSealed(LinuxProtectedMetadata value, uint workerGid)
    {
        if (workerGid is 0 or uint.MaxValue || value.Inode == 0 || value.Uid != 0 || value.Gid != workerGid
            || value.Mode != 0xc1b0 || value.LinkCount != 1 || value.Length != 0) throw Invalid();
    }

    /// <summary>Rejects identity, ownership, size, permission or timestamp substitution of the retained socket.</summary>
    internal static void RequireSameSocket(LinuxProtectedMetadata value, LinuxProtectedMetadata expected, uint workerGid)
    {
        RequireSealed(value, workerGid);
        RequireSealed(expected, workerGid);
        if (value != expected) throw Invalid();
    }

    /// <summary>Requires a bound Unix endpoint with the caller's exact retained socket pathname.</summary>
    /// <remarks>The caller holds its listener gate and independently checks the retained name, metadata and owner.</remarks>
    internal static void RequireBoundSocketPath(Socket socket, string expectedPath)
    {
        if (!socket.IsBound || socket.LocalEndPoint is not UnixDomainSocketEndPoint endpoint
            || endpoint.ToString() != expectedPath) throw Invalid();
    }

    /// <summary>Recognizes the socket errors that can denote an interrupted accept after the owner closes its listener.</summary>
    /// <remarks>The caller must separately observe the original close before treating the error as expected.</remarks>
    internal static bool IsInterruptedAccept(SocketError error) =>
        error is SocketError.OperationAborted or SocketError.Interrupted;

    /// <summary>Awaits the original socket accept and distinguishes owner shutdown from unrelated failures.</summary>
    /// <param name="socket">The socket already bound and retained by the listener.</param>
    /// <param name="ownerClosedListener">Reads the listener owner's irreversible socket-close latch.</param>
    /// <param name="token">The pending accept's original cancellation token.</param>
    /// <returns>The original accepted socket, still requiring retained-owner and peer validation.</returns>
    /// <exception cref="SupervisionAcceptShutdownException">Original cancellation or an interrupted accept after the owner's close.</exception>
    internal static Task<Socket> AcceptSocketAsync(Socket socket, Func<bool> ownerClosedListener, CancellationToken token) =>
        AcceptSocketAsync(acceptToken => socket.AcceptAsync(acceptToken), ownerClosedListener, token);

    /// <summary>Applies the listener shutdown policy to the original accept operation.</summary>
    /// <param name="accept">The one original socket accept operation, invoked with its retained cancellation token.</param>
    /// <param name="ownerClosedListener">Reads whether the listener owner actually closed its socket.</param>
    /// <param name="token">The pending accept's original cancellation token.</param>
    /// <returns>The exact socket returned by the original accept operation.</returns>
    /// <remarks>This narrow operation seam lets portable tests supply native accept outcomes without constructing a privileged listener.</remarks>
    internal static async Task<Socket> AcceptSocketAsync(Func<CancellationToken, ValueTask<Socket>> accept,
        Func<bool> ownerClosedListener, CancellationToken token)
    {
        try { return await accept(token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        { throw new SupervisionAcceptShutdownException(); }
        catch (ObjectDisposedException) when (ownerClosedListener())
        { throw new SupervisionAcceptShutdownException(); }
        catch (SocketException error) when (ownerClosedListener() && IsInterruptedAccept(error.SocketErrorCode))
        { throw new SupervisionAcceptShutdownException(); }
    }

    /// <summary>Checks selected worker data against this owner's generation and independently selected account IDs.</summary>
    /// <remarks>Only the private native factory's retained process object establishes actual kernel continuity.</remarks>
    internal static void RequireWorkerSelection(Guid generation, uint pid, uint uid, uint gid,
        LinuxUnitName unit, LinuxProcessSamplingRole role, uint workerUid, uint workerGid)
    {
        RequireWorkerGeneration(generation, unit, role);
        if (workerUid is 0 or uint.MaxValue || workerGid is 0 or uint.MaxValue
            || uid != workerUid || gid != workerGid) throw Invalid();
        LinuxProcessData.RequireSelection(pid, uid, gid, unit, role);
    }

    /// <summary>Compares worker role/name data with the exact owner generation; it grants no native identity.</summary>
    internal static void RequireWorkerGeneration(Guid generation, LinuxUnitName unit, LinuxProcessSamplingRole role)
    {
        if (generation == Guid.Empty || role != LinuxProcessSamplingRole.Worker || unit is null
            || unit.Value != LinuxUnitName.Create(LinuxUnitRole.Worker, generation).Value) throw Invalid();
    }

    /// <summary>Creates a fixed rejection without native exception text, selected paths or peer IDs.</summary>
    internal static EvidenceAdmissionException Invalid() =>
        new("ASEVD402", "The protected control listener is unavailable or changed.");
}

/// <summary>Actual root-owned UNIX listener bound beneath one retained, single-use run workspace.</summary>
/// <remarks>
/// The private factory requires actual owner/accounts/workspace objects. It never adopts or unlinks a collision.
/// A retained O_PATH socket inode is sealed using fchownat/fchmodat2 with AT_EMPTY_PATH, without pathname chmod
/// fallback. The socket is listening only after all root:worker 0660 and retained-name checks succeed. Linux x64
/// openat2/statx/fchmodat2 support is mandatory. The initial root socket may have restrictive umask permissions;
/// creation grants no listening access before sealing. Worker permissions and unit grants are unchanged.
/// <see cref="LinuxOwnedUnixEndPoint"/> preserves workspace ownership of the named socket across Socket disposal;
/// standard UNIX serialization remains unchanged, and custody still reopens and compares the retained inode.
///
/// Bind before worker launch; capture the actual worker PID/kernel tuple, publish the descriptor, then accept.
/// The same retained worker identity is pinned for every connection; process continuity and actual SO_PEERCRED
/// are checked again at each network read/write. Accept ownership precedes I/O and successful connections remain
/// retained until ReleaseAsync or disposal actually closes them. These checks establish transport ownership,
/// never worker admission, procedure selection, workload exit or artifact custody.
///
/// The server retains the registered accept task before dispatch and joins handler I/O separately.
/// CloseAcceptAdmissionAsync is the pre-EXIT-ACK barrier: it closes only listening admission, joins the
/// pending accept/late close and keeps published connections plus named handles alive. The server must join
/// its EXIT and other handlers before full disposal on this orderly path. An actually returned late socket
/// still passes retained workspace/name/process/peer checks, even on cancellation. Its listening endpoint
/// was checked before dispatch and cannot be queried after this owner's actual close; it grants no exemption
/// from accepted-peer authentication. Unexpected checks fail even during closure.
/// Dispose closes the listening socket, joins the original pending accept and every retained connection close,
/// then closes native path handles. An accept ignoring cancellation remains owned until it really finishes or
/// the independent OS owner lifetime terminates root. Closing the listener does not delete its pathname, output,
/// descriptor or accounts. Custody and account teardown must follow all handlers, workers and pumps joining.
/// </remarks>
internal sealed partial class LinuxControlListener : IAsyncDisposable
{
    private const ulong PathFlags = 0x200000 | 0x80000; // O_PATH | O_CLOEXEC.
    private const ulong ChildResolution = 0x01 | 0x02 | 0x04 | 0x08;
    private const int EmptyPath = 0x1000;
    private readonly object _gate = new();
    private readonly LinuxOwnerActivation _owner;
    private readonly LinuxRunAccounts _accounts;
    private readonly LinuxRunWorkspace _workspace;
    private readonly Socket _socket;
    private readonly SafeFileHandle _parent;
    private readonly SafeFileHandle _namedSocket;
    private readonly LinuxProtectedMetadata _parentMetadata;
    private readonly LinuxProtectedMetadata _socketMetadata;
    private readonly SupervisionAcceptOwnership<LinuxControlConnection> _accepts;
    private readonly LinuxControlFailureLatch _failures = new();
    private LinuxProcessIdentity? _worker;
    private TaskCompletionSource? _disposeCompletion;
    private int _socketClosed;
    private bool _failed;
    private bool _closing;
    private bool _admissionClosing;
    private Task? _admissionClose;

    private LinuxControlListener(LinuxOwnerActivation owner, LinuxRunAccounts accounts, LinuxRunWorkspace workspace,
        Socket socket, SafeFileHandle parent, SafeFileHandle namedSocket,
        LinuxProtectedMetadata parentMetadata, LinuxProtectedMetadata socketMetadata)
    {
        _owner = owner; _accounts = accounts; _workspace = workspace;
        _socket = socket; _parent = parent; _namedSocket = namedSocket;
        _parentMetadata = parentMetadata; _socketMetadata = socketMetadata;
        _accepts = new(AcceptActualAsync, CloseSocket, CloseAcceptedAsync);
    }

    /// <summary>Gets the fixed bound path as data; it cannot create another listener or authenticate a peer.</summary>
    internal string SocketPath => _workspace.ControlSocket;

    /// <summary>Gets the first closed accept checkpoint; absence is not connection or native success.</summary>
    /// <remarks>Contains no peer, pathname, raw exception or capability; only the actual server reads this data after failure.</remarks>
    internal LinuxControlFailure? FirstFailure => _failures.First;

    /// <summary>Returns original socket comparison metadata only after this actual listener's successful native drain.</summary>
    /// <remarks>These fields grant no custody; the native transfer must reopen and compare the same named inode.</remarks>
    internal LinuxProtectedMetadata RequireCustodySocket(LinuxOwnerActivation owner, LinuxRunAccounts accounts,
        LinuxRunWorkspace workspace, CancellationToken token)
    {
        owner.RequireControlIdentity(token);
        lock (_gate)
        {
            if (!ReferenceEquals(owner, _owner) || !ReferenceEquals(accounts, _accounts)
                || !ReferenceEquals(workspace, _workspace) || _disposeCompletion?.Task.IsCompletedSuccessfully != true
                || !_closing || _failed || _accepts.Failed || Volatile.Read(ref _socketClosed) == 0)
                throw LinuxControlListenerPolicy.Invalid();
            return _socketMetadata;
        }
    }

    /// <summary>Requires this retained listener to belong to the same actual owner, accounts and workspace.</summary>
    /// <remarks>Use before worker dispatch; matching pathname data alone is insufficient.</remarks>
    internal void RequireOwnedBy(LinuxOwnerActivation owner, LinuxRunAccounts accounts,
        LinuxRunWorkspace workspace, CancellationToken token)
    {
        lock (_gate)
        {
            try
            {
                if (!ReferenceEquals(owner, _owner) || !ReferenceEquals(accounts, _accounts)
                    || !ReferenceEquals(workspace, _workspace)) throw LinuxControlListenerPolicy.Invalid();
                owner.RequireActive(token);
                accounts.RequireOwnedBy(owner, token);
                Check(token);
            }
            catch { Fail(); throw; }
        }
    }

    /// <summary>Claims and binds the workspace's only listener, sealing the actual retained socket before Listen.</summary>
    /// <remarks>Failure closes every obtained handle, quarantines the workspace and preserves any collision/path.</remarks>
    internal static LinuxControlListener Bind(LinuxOwnerActivation owner, LinuxRunAccounts accounts,
        LinuxRunWorkspace workspace, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(accounts);
        ArgumentNullException.ThrowIfNull(workspace);
        SafeFileHandle? parent = null;
        SafeFileHandle? named = null;
        Socket? socket = null;
        return LinuxWorkspaceLifetime.Acquire(BindListener, () => CloseUntransferredHandles(socket, named, parent),
            LinuxControlListenerPolicy.Invalid, workspace.Quarantine);

        LinuxControlListener BindListener()
        {
            LinuxProtectedDeployment.RequirePlatform();
            parent = workspace.ClaimListenerParent(owner, accounts, token);
            var parentMetadata = LinuxProtectedMetadata.From(StatFd(parent));
            LinuxWorkspaceLayout.RequireDirectory(parentMetadata,
                new("broker", "worker", 0, accounts.WorkerGid, 0x1c8));
            socket = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            workspace.RequireOwnedBy(owner, accounts, token);
            socket.Bind(new LinuxOwnedUnixEndPoint(workspace.ControlSocket));
            named = OpenAt2(Fd(parent), LinuxControlListenerPolicy.SocketName, PathFlags, 0, ChildResolution);
            var created = LinuxProtectedMetadata.From(StatFd(named));
            LinuxControlListenerPolicy.RequireCreated(created);
            RequireNamed(parent, created);
            workspace.RequireOwnedBy(owner, accounts, token);
            // Linux 6.5+ fchmodat2 supports the actual O_PATH inode via AT_EMPTY_PATH. No path-based fallback.
            if (FchownAt(named, string.Empty, 0, accounts.WorkerGid, EmptyPath) != 0
                || FchmodAt2(452, Fd(named), string.Empty, 0x1b0, EmptyPath) != 0)
                throw LinuxControlListenerPolicy.Invalid();
            var sealedSocket = LinuxProtectedMetadata.From(StatFd(named));
            LinuxControlListenerPolicy.RequireSealed(sealedSocket, accounts.WorkerGid);
            RequireNamed(parent, sealedSocket);
            workspace.RequireOwnedBy(owner, accounts, token);
            socket.Listen(LinuxControlListenerPolicy.MaximumConnections);
            LinuxProtectedMetadata.From(StatFd(parent)).RequireSameObject(parentMetadata,
                LinuxControlListenerPolicy.Invalid, ancestor: true);
            RequireNamed(parent, sealedSocket);
            workspace.RequireOwnedBy(owner, accounts, token);
            var result = new LinuxControlListener(owner, accounts, workspace, socket, parent, named,
                parentMetadata, sealedSocket);
            socket = null; parent = null; named = null;
            return result;
        }
    }

    /// <summary>Closes only handles still owned by a failed bind, preserving the original cleanup order.</summary>
    /// <param name="socket">The original listener socket, if it has not transferred to a constructed listener.</param>
    /// <param name="named">The retained named-socket descriptor, if acquired and not transferred.</param>
    /// <param name="parent">The retained parent descriptor, if acquired and not transferred.</param>
    /// <remarks>Socket, named descriptor and parent are each attempted in that order. Nested finally blocks preserve
    /// later cleanup after a close fault; if several closes throw, the last exception follows normal finally semantics.</remarks>
    internal static void CloseUntransferredHandles(IDisposable? socket, IDisposable? named, IDisposable? parent)
    {
        try { socket?.Dispose(); }
        finally { try { named?.Dispose(); } finally { parent?.Dispose(); } }
    }

    /// <summary>Atomically checks the worker and reserves its accept, without dispatching under caller locks.</summary>
    /// <remarks>
    /// The server releases its execution gate before dispatch. One accept can be pending after sealed descriptor
    /// publication, with at most 32 retained connections. Cancellation closes the listener and joins the actual
    /// accept before rejecting. The server retains the worker identity through all connection and handler joins.
    /// </remarks>
    internal SupervisionAcceptOwnership<LinuxControlConnection>.RegisteredAccept RegisterAccept(
        LinuxProcessIdentity worker, CancellationToken token)
    {
        var stage = LinuxControlFailureStage.ListenerState;
        lock (_gate)
        {
            try
            {
                Check(token, ref stage);
                stage = LinuxControlFailureStage.ListenerWorkerSelection;
                ArgumentNullException.ThrowIfNull(worker);
                RequireWorker(worker, token, ref stage);
                stage = LinuxControlFailureStage.ListenerDescriptor;
                if (!_workspace.DescriptorWritten || (_worker is not null && !ReferenceEquals(_worker, worker)))
                    throw LinuxControlListenerPolicy.Invalid();
                _worker = worker;
                // Original prechecks and pending registration share the same native admission gate.
                return _accepts.RegisterAccept(token);
            }
            catch (Exception error)
            { _failures.Capture(stage, null, error); Fail(); throw; }
        }
    }

    /// <summary>Closes only new accept admission and joins the actual pending accept before EXIT response bytes.</summary>
    /// <remarks>
    /// The same original task is shared, including failure. Published connections and named/parent handles
    /// remain retained through their handlers' ACK/write/close joins. Full DisposeAsync is still mandatory.
    /// No new clock, token, worker grant, peer exemption or custody authority is introduced.
    /// </remarks>
    internal Task CloseAcceptAdmissionAsync()
    {
        var dispatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SupervisionAcceptOwnership<LinuxControlConnection>.RegisteredAdmissionClose registered;
        Task close;
        lock (_gate)
        {
            registered = _accepts.RegisterAdmissionClose(); // Reject callback self-join even when already shared.
            if (_admissionClose is not null) return _admissionClose;
            _admissionClosing = true;
            close = CloseAcceptAdmissionActualAsync(dispatch.Task, registered.Task, _gate, _failures,
                Fail, () => _failed || _accepts.Failed);
            _admissionClose = close;
        }
        dispatch.SetResult();
        registered.Dispatch();
        return close;
    }

    /// <summary>Joins the single registered drain after dispatch and publishes any failure under the listener lock.</summary>
    /// <remarks>A failed drain quarantines the workspace. A completed drain must still check prior failures.</remarks>
    internal static async Task CloseAcceptAdmissionActualAsync(Task dispatch, Task drain, object gate,
        LinuxControlFailureLatch failures, Action fail, Func<bool> hasEarlierFailure)
    {
        await dispatch.ConfigureAwait(false);
        try { await drain.ConfigureAwait(false); }
        catch (Exception error) when (Recoverable(error))
        {
            lock (gate) RecordAcceptFailure(failures, LinuxControlFailureStage.ListenerAdmissionDrain, error, fail);
            throw LinuxControlListenerPolicy.Invalid();
        }
        lock (gate) if (hasEarlierFailure()) throw LinuxControlListenerPolicy.Invalid();
    }

    /// <summary>Joins one retained connection close; the handler must still join its original read/write tasks.</summary>
    internal Task ReleaseAsync(LinuxControlConnection connection) => _accepts.ReleaseAsync(connection);

    /// <summary>Closes admission and shares the actual accept/result/native-handle drain across all callers.</summary>
    /// <remarks>Does not unlink the socket or establish worker/cgroup exit, workspace custody or account cleanup.</remarks>
    public ValueTask DisposeAsync()
    {
        // Reject same-owner callback reentrancy before mutating native closure state. The returned
        // drain always refers to the registered actual accept/close task, including a failed drain.
        var drain = _accepts.DisposeAsync();
        TaskCompletionSource completion;
        lock (_gate)
        {
            if (_disposeCompletion is not null) return new(_disposeCompletion.Task);
            _closing = true;
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _disposeCompletion = completion;
        }
        _ = DisposeActualAsync(drain, completion);
        return new(completion.Task);
    }

    private Task<LinuxControlConnection> AcceptActualAsync(CancellationToken token)
    {
        var stage = LinuxControlFailureStage.ListenerState;
        return RunAcceptWithFailureHandlingAsync(async () =>
        {
            lock (_gate)
            {
                if (_admissionClosing || _closing || Volatile.Read(ref _socketClosed) != 0) throw new SupervisionAcceptShutdownException();
                // The accept token owns network interruption only. Native identity checks remain
                // bounded by the actual owner, including cancellation racing this precheck.
                Check(default, ref stage);
            }
            using var cancellation = token.UnsafeRegister(static state => ((LinuxControlListener)state!).CloseSocket(), this);
            stage = LinuxControlFailureStage.ListenerNativeAccept;
            var accept = LinuxControlListenerPolicy.AcceptSocketAsync(_socket,
                () => Volatile.Read(ref _socketClosed) != 0, token);
            return await SupervisionAcceptedResource.CompleteAsync(accept, (accepted, checkToken) =>
            {
                lock (_gate)
                {
                    stage = LinuxControlFailureStage.ListenerState;
                    // Every returned socket receives uncancelled native identity checks under the
                    // original owner deadline, even if network cancellation arrives during them.
                    Check(checkToken, ref stage, allowClosedListener: true);
                    stage = LinuxControlFailureStage.ListenerWorkerSelection;
                    var worker = _worker ?? throw LinuxControlListenerPolicy.Invalid();
                    RequireWorker(worker, checkToken, ref stage);
                    stage = LinuxControlFailureStage.ListenerAcceptedPeer;
                    return LinuxControlConnection.Accept(accepted, _owner, worker);
                }
            }, static accepted => accepted.Dispose()).ConfigureAwait(false);
        }, () => stage, (failureStage, error) =>
        {
            lock (_gate) RecordAcceptFailure(_failures, failureStage, error, Fail);
        });
    }

    /// <summary>Runs one original accept pipeline with the listener's cancellation and failure policy.</summary>
    /// <param name="accept">The retained accept and peer-validation operation.</param>
    /// <param name="activeStage">Reads the checkpoint reached by that original operation.</param>
    /// <param name="recordFailure">Records and quarantines a caught failure under the owner's state lock.</param>
    /// <returns>The original validated connection, or the original cancellation / fixed unexpected rejection.</returns>
    /// <remarks>Expected owner-close shutdown passes through without failure capture. Other cancellation is latched then rethrown.</remarks>
    internal static async Task<TResult> RunAcceptWithFailureHandlingAsync<TResult>(Func<Task<TResult>> accept,
        Func<LinuxControlFailureStage> activeStage, Action<LinuxControlFailureStage, Exception> recordFailure)
    {
        ArgumentNullException.ThrowIfNull(accept);
        ArgumentNullException.ThrowIfNull(activeStage);
        ArgumentNullException.ThrowIfNull(recordFailure);
        try { return await accept().ConfigureAwait(false); }
        catch (SupervisionAcceptShutdownException) { throw; }
        catch (OperationCanceledException error)
        {
            recordFailure(activeStage(), error);
            throw;
        }
        catch (Exception error) when (Recoverable(error))
        {
            recordFailure(activeStage(), error);
            throw LinuxControlListenerPolicy.Invalid();
        }
    }

    /// <summary>Captures an unexpected accept failure and quarantines the listener's workspace.</summary>
    /// <param name="failures">The listener's first-failure latch.</param>
    /// <param name="stage">The active accept checkpoint when the original exception was caught.</param>
    /// <param name="error">The original caught exception, projected to closed diagnostic data.</param>
    /// <param name="quarantine">The owning listener's failure action.</param>
    /// <remarks>Native accept socket errors are projected to a finite diagnostic stage. The listener invokes this
    /// under its state lock. Expected owner-close shutdown bypasses this method.</remarks>
    internal static void RecordAcceptFailure(LinuxControlFailureLatch failures,
        LinuxControlFailureStage stage, Exception error, Action quarantine)
    {
        ArgumentNullException.ThrowIfNull(failures);
        ArgumentNullException.ThrowIfNull(error);
        ArgumentNullException.ThrowIfNull(quarantine);
        if (stage == LinuxControlFailureStage.ListenerNativeAccept && error is SocketException socketError)
            stage = LinuxControlFailure.NativeAcceptStage(socketError.SocketErrorCode);
        failures.Capture(stage, null, error);
        quarantine();
    }

    private void Check(CancellationToken token)
    {
        var stage = LinuxControlFailureStage.Unknown;
        Check(token, ref stage);
    }

    // A ref checkpoint records ordering only. It cannot skip a native check, alter rejection,
    // authenticate a worker or construct a successful listener/connection.
    private void Check(CancellationToken token, ref LinuxControlFailureStage stage, bool allowClosedListener = false)
    {
        stage = LinuxControlFailureStage.ListenerState;
        if (_failed || (!allowClosedListener && (_admissionClosing || _closing || Volatile.Read(ref _socketClosed) != 0))) throw LinuxControlListenerPolicy.Invalid();
        stage = LinuxControlFailureStage.ListenerCancellation;
        token.ThrowIfCancellationRequested();
        stage = LinuxControlFailureStage.ListenerWorkspace;
        _workspace.RequireControlOwnedBy(_owner, _accounts, token);
        stage = LinuxControlFailureStage.ListenerParent;
        var parent = LinuxProtectedMetadata.From(StatFd(_parent));
        parent.RequireSameObject(_parentMetadata, LinuxControlListenerPolicy.Invalid, ancestor: true);
        stage = LinuxControlFailureStage.ListenerSocketMetadata;
        LinuxControlListenerPolicy.RequireSameSocket(LinuxProtectedMetadata.From(StatFd(_namedSocket)),
            _socketMetadata, _workspace.Layout.WorkerGid);
        stage = LinuxControlFailureStage.ListenerSocketName;
        RequireNamed(_parent, _socketMetadata);
        stage = LinuxControlFailureStage.ListenerEndpoint;
        // All callers hold _gate, which also guards CloseSocket. Only a check that permits
        // an already-closed listener can reach this endpoint check after the socket closes.
        if (Volatile.Read(ref _socketClosed) == 0)
            LinuxControlListenerPolicy.RequireBoundSocketPath(_socket, SocketPath);
        stage = LinuxControlFailureStage.ListenerCancellation;
        token.ThrowIfCancellationRequested();
    }

    private void RequireWorker(LinuxProcessIdentity worker, CancellationToken token, ref LinuxControlFailureStage stage)
    {
        stage = LinuxControlFailureStage.ListenerWorkerSelection;
        LinuxControlListenerPolicy.RequireWorkerSelection(_owner.RunId, worker.Pid, worker.Uid, worker.Gid,
            worker.Unit, worker.Role, _workspace.Layout.AccountData.WorkerUid, _workspace.Layout.WorkerGid);
        stage = LinuxControlFailureStage.ListenerCancellation;
        token.ThrowIfCancellationRequested();
        stage = LinuxControlFailureStage.ListenerOwnerIdentity;
        _owner.RequireControlIdentity(default);
        stage = LinuxControlFailureStage.ListenerWorkerIdentity;
        try { worker.Recheck(default); }
        catch (Exception error) when (Recoverable(error))
        { _failures.Capture(stage, null, error, worker.FirstFailure); throw; }
        stage = LinuxControlFailureStage.ListenerOwnerIdentity;
        _owner.RequireControlIdentity(default);
        stage = LinuxControlFailureStage.ListenerCancellation;
        token.ThrowIfCancellationRequested();
    }

    private Task DisposeActualAsync(ValueTask drain, TaskCompletionSource completion) =>
        DrainAndCloseOwnedResourcesAsync(drain, _namedSocket, _parent, _failures,
            () => { lock (_gate) return _failed || _accepts.Failed; },
            () => { lock (_gate) Fail(); }, completion);

    /// <summary>Joins the original drain, closes both retained path handles, and settles shared disposal completion.</summary>
    /// <param name="drain">The one registered original accept and connection-close drain.</param>
    /// <param name="namedSocket">The retained descriptor for the named control socket.</param>
    /// <param name="parent">The retained descriptor for its protected parent directory.</param>
    /// <param name="failures">The listener's sticky diagnostic latch.</param>
    /// <param name="hasEarlierFailure">Checks listener or accept-owner failure after every close was attempted.</param>
    /// <param name="quarantine">The owning listener's failure action, invoked before rejecting.</param>
    /// <param name="completion">The shared task observed by every DisposeAsync caller.</param>
    /// <returns>A worker task that always settles <paramref name="completion"/>.</returns>
    /// <remarks>Named socket and parent disposal are each attempted after the drain, even when an earlier step fails.</remarks>
    internal static async Task DrainAndCloseOwnedResourcesAsync(ValueTask drain, IDisposable namedSocket,
        IDisposable parent, LinuxControlFailureLatch failures, Func<bool> hasEarlierFailure, Action quarantine,
        TaskCompletionSource completion)
    {
        ArgumentNullException.ThrowIfNull(completion);
        Exception? fatal = null;
        var failed = false;
        void Record(Exception error, LinuxControlFailureStage stage)
        {
            failed = true;
            if (Recoverable(error)) failures.Capture(stage, null, error);
            else fatal ??= error;
        }

        try { await drain.ConfigureAwait(false); }
        catch (Exception error) { Record(error, LinuxControlFailureStage.ListenerAdmissionDrain); }
        try { namedSocket.Dispose(); }
        catch (Exception error) { Record(error, LinuxControlFailureStage.ListenerNamedSocketClose); }
        try { parent.Dispose(); }
        catch (Exception error) { Record(error, LinuxControlFailureStage.ListenerParentClose); }
        try { failed |= hasEarlierFailure(); }
        catch (Exception error) { Record(error, LinuxControlFailureStage.ListenerState); }

        if (!failed)
        {
            completion.TrySetResult();
            return;
        }

        // All original closes and quarantine precede publication, including on a process-level fault.
        try { quarantine(); }
        catch (Exception error) { Record(error, LinuxControlFailureStage.ListenerState); }
        completion.TrySetException(fatal ?? LinuxControlListenerPolicy.Invalid());
    }

    private void CloseSocket()
    {
        // Endpoint checks already hold this same gate. Close cannot dispose the socket
        // between their closed-state sample and endpoint read. No callback runs under
        // the accept ownership gate; cancellation dispatch remains outside that gate.
        SupervisionAcceptedResource.CloseUnderGate(_gate, ref _socketClosed,
            () => CloseListeningSocket(_socket, _failures, Fail));
    }

    /// <summary>Closes the listener under its gate, latching a recoverable fault before rejection.</summary>
    internal static void CloseListeningSocket(IDisposable socket, LinuxControlFailureLatch failures, Action fail)
    {
        try { socket.Dispose(); }
        catch (Exception error) when (Recoverable(error))
        {
            RecordAcceptFailure(failures, LinuxControlFailureStage.ListenerSocketClose, error, fail);
            throw LinuxControlListenerPolicy.Invalid();
        }
    }

    /// <summary>Joins the original accepted-connection close and records its first failure before rethrowing.</summary>
    /// <param name="connection">Actual connection already retained by the accept owner.</param>
    /// <returns>The original close's joined outcome, without an extra dispatch or cancellation token.</returns>
    /// <remarks>The portable owner still registers this callback before invocation and owns sticky close failure.</remarks>
    private ValueTask CloseAcceptedAsync(LinuxControlConnection connection) =>
        CloseAcceptedAndCaptureFailureAsync(connection.DisposeAsync, _failures);

    /// <summary>Joins one original accepted-connection close and latches a recoverable close failure before rethrowing it.</summary>
    /// <param name="close">The accepted connection's original disposal operation.</param>
    /// <param name="failures">The listener's sticky failure latch.</param>
    /// <returns>A join of the original close operation.</returns>
    /// <exception cref="Exception">The original recoverable close exception, after its closed diagnostic is latched.</exception>
    /// <remarks>Successful closes add no failure; an earlier latch entry remains first.</remarks>
    internal static async ValueTask CloseAcceptedAndCaptureFailureAsync(Func<ValueTask> close,
        LinuxControlFailureLatch failures)
    {
        ArgumentNullException.ThrowIfNull(close);
        ArgumentNullException.ThrowIfNull(failures);
        try { await close().ConfigureAwait(false); }
        catch (Exception error) when (Recoverable(error))
        {
            failures.Capture(LinuxControlFailureStage.ListenerAcceptedClose, null, error);
            throw;
        }
    }

    private void Fail() { _failed = true; _workspace.Quarantine(); }

    private static void RequireNamed(SafeFileHandle parent, LinuxProtectedMetadata expected)
    {
        using var named = OpenAt2(Fd(parent), LinuxControlListenerPolicy.SocketName, PathFlags, 0, ChildResolution);
        LinuxProtectedMetadata.From(StatFd(named)).RequireSameObject(expected, LinuxControlListenerPolicy.Invalid);
    }

    [DllImport("libc", EntryPoint = "fchownat", SetLastError = true)]
    private static extern int FchownAt(SafeFileHandle directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        uint uid, uint gid, int flags);
    [DllImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static extern long FchmodAt2(long number, int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        uint mode, int flags);
}
