using System.Net.Sockets;
using System.Text.Json;

namespace ForgeTrust.AppSurface.Evidence.Contracts;

internal sealed partial class EvidenceLinuxWorkerSupervisor
{
    private readonly string _socketPath;
    private readonly int _brokerPid;
    private readonly long _started;
    private readonly TimeSpan _allowance;
    private int _closed;
    private EvidenceLinuxWorkerSupervisor(string socketPath, int brokerPid, EvidenceLinuxWorkerDescriptor descriptor,
        long handshakeStarted, TimeSpan jobAllowance)
    {
        _socketPath = socketPath;
        _brokerPid = brokerPid;
        Descriptor = descriptor;
        _started = handshakeStarted;
        _allowance = jobAllowance;
    }

    /// <summary>Gets the exact protected descriptor captured at handshake, with no environment-derived authority.</summary>
    internal EvidenceLinuxWorkerDescriptor Descriptor { get; }
    /// <inheritdoc />
    public string RunId => Descriptor.RunId;
    /// <summary>Gets the conservative broker-frozen monotonic allowance, including time spent in the handshake.</summary>
    internal TimeSpan JobRemaining
    {
        get
        {
            var remaining = _allowance - TimeProvider.System.GetElapsedTime(_started);
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }
    }
    /// <summary>Gets the original monotonic timestamp and allowance for downstream budget accounting.</summary>
    internal (long SampledAt, TimeSpan Allowance) JobAllowance => (_started, _allowance);

    /// <inheritdoc />
    public bool IsArmed => JobRemaining > TimeSpan.Zero
        && Environment.ProcessId == Descriptor.WorkerPid && GetUid() == Descriptor.WorkerUid;

    /// <inheritdoc />
    public void CloseAdmission() => Interlocked.Exchange(ref _closed, 1);

    /// <inheritdoc />
    public async ValueTask RequestStopAsync(CancellationToken stoppingToken)
    {
        CloseAdmission();
        await RequestAsync(new { op = "stop" }, stoppingToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask WaitForOwnedExitAsync(CancellationToken stoppingToken)
    {
        var response = await RequestAsync(new { op = "wait" }, stoppingToken).ConfigureAwait(false);
        if (!response.GetProperty("owned_exit").GetBoolean())
            throw new EvidenceAdmissionException("ASEVD410", "Restricted child or output pump exit was not confirmed.");
    }

#if EVIDENCE_PRIVATE_ACCEPTED_WORK
    /// <summary>Waits on the original accepted-work request until the authenticated root owner is terminated.</summary>
    /// <param name="operationToken">The existing operation/deadline token; this method creates no timer or stop path.</param>
    /// <remarks>
    /// This N13/N14-only compile-time path waits for the real acceptance frame and then keeps the original
    /// authenticated request pending. It sends no STOP, WAIT or EXIT and never fabricates a body completion.
    /// The independent owner unit lifetime must terminate both endpoints; any orderly return is rejected.
    /// </remarks>
    internal async Task RunAcceptedBlockedWorkUntilOwnerLossAsync(CancellationToken operationToken)
    {
        if (!EvidenceNativeQualification.OwnerDeathAcceptedWorkEnabled)
            throw new EvidenceAdmissionException("ASEVD410", "The private owner-death operation is unavailable.");
        var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<JsonElement> original = RequestAsync(new { op = "n16-accepted-work" }, operationToken, accepted);
        var first = await Task.WhenAny(accepted.Task, original).ConfigureAwait(false);
        if (ReferenceEquals(first, original))
        {
            await original.ConfigureAwait(false);
            throw InvalidWorkerDescriptor();
        }
        await accepted.Task.ConfigureAwait(false);
        if (original.IsCompleted) throw InvalidWorkerDescriptor();
        await original.ConfigureAwait(false);
        throw InvalidWorkerDescriptor();
    }

    /// <summary>Runs the fixed private N16 operation, then sends concurrent fresh stop/wait requests.</summary>
    /// <remarks>
    /// The original request remains pending after its authenticated intermediate acceptance frame.
    /// STOP and WAIT use separate connections and their supplied cleanup tokens, then the original
    /// request is joined before return. Failure closes and joins every started request; a phase frame
    /// grants no admission, lease, producer registration or native completion authority.
    /// </remarks>
    internal async Task RunAcceptedBlockedWorkStopWaitAsync(CancellationToken operationToken,
        CancellationToken stopToken, CancellationToken waitToken)
    {
        if (!EvidenceNativeQualification.N16StopWaitEnabled)
            throw new EvidenceAdmissionException("ASEVD410", "The private N16 stop/wait procedure is unavailable.");
        using var operationLifetime = CancellationTokenSource.CreateLinkedTokenSource(operationToken);
        using var stopLifetime = CancellationTokenSource.CreateLinkedTokenSource(stopToken);
        using var waitLifetime = CancellationTokenSource.CreateLinkedTokenSource(waitToken);
        var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
#if EVIDENCE_PRIVATE_N16
        WriteN16ClientProgress(N16ClientProgress.OriginalRequestStarted);
#endif
        Task<JsonElement> operation = RequestAsync(new { op = "n16-accepted-work" }, operationLifetime.Token, accepted);
        Task? stop = null;
        Task? wait = null;
        Task? completion = null;
        try
        {
            var first = await Task.WhenAny(accepted.Task, operation).ConfigureAwait(false);
            if (ReferenceEquals(first, operation))
            {
                await operation.ConfigureAwait(false);
                throw InvalidWorkerDescriptor();
            }
            await accepted.Task.ConfigureAwait(false);
            if (operation.IsCompleted) throw InvalidWorkerDescriptor();
#if EVIDENCE_PRIVATE_N16
            WriteN16ClientProgress(N16ClientProgress.ControlsStarted);
#endif
            stop = RequestStopAsync(stopLifetime.Token).AsTask();
            wait = WaitForOwnedExitAsync(waitLifetime.Token).AsTask();
            await Task.WhenAll(stop, wait).ConfigureAwait(false);
#if EVIDENCE_PRIVATE_N16
            WriteN16ClientProgress(N16ClientProgress.ControlsJoined);
#endif
            var completed = await operation.ConfigureAwait(false);
#if EVIDENCE_PRIVATE_N16
            WriteN16ClientProgress(N16ClientProgress.OriginalResponseReceived);
#endif
            WorkerObject(completed, ["ok", "work_joined"], []);
            WorkerRequire(completed.GetProperty("ok").ValueKind == JsonValueKind.True
                && completed.GetProperty("work_joined").ValueKind == JsonValueKind.True);
#if EVIDENCE_PRIVATE_N16
            WriteN16ClientProgress(N16ClientProgress.OriginalResponseValidated);
#endif
            // The ordered EXIT exchange also joins the server's earlier post-write commits
            // before this private worker can terminate. It creates no product admission.
#if EVIDENCE_PRIVATE_N16
            WriteN16ClientProgress(N16ClientProgress.ExitStarted);
#endif
            completion = CompleteWorkerAsync(stopLifetime.Token).AsTask();
            await completion.ConfigureAwait(false);
#if EVIDENCE_PRIVATE_N16
            WriteN16ClientProgress(N16ClientProgress.ExitResponseReceived);
#endif
        }
        finally
        {
            operationLifetime.Cancel();
            stopLifetime.Cancel();
            waitLifetime.Cancel();
            foreach (var original in new Task?[] { operation, stop, wait, completion })
                if (original is not null)
                    try { await original.ConfigureAwait(false); }
                    catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
                    { /* The original failure propagates; every started I/O task has now joined. */ }
        }
    }

#if EVIDENCE_PRIVATE_N16
    private enum N16ClientProgress { OriginalRequestStarted = 1, ControlsStarted, ControlsJoined,
        OriginalResponseReceived, OriginalResponseValidated, ExitStarted, ExitResponseReceived }

    private enum N16ExitStage { Connect = 1, RootPeerCheck, RequestWrite, ResponseRead }

    private sealed class N16ExitTracker
    {
        private N16ExitStage _stage = N16ExitStage.Connect;

        internal void Begin(N16ExitStage stage) => _stage = stage;

        internal void Mark(int marker)
        {
            if (marker is < 1 or > 5) return;
            try { Console.Error.Write($"ASEVDN16X:{marker:D2}\n"); }
            catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException or AccessViolationException)) { }
        }

        internal void Failed(Exception error)
        {
            var kind = error switch
            {
                OperationCanceledException => 1,
                SocketException => 2,
                ObjectDisposedException => 3,
                EvidenceAdmissionException => 4,
                _ => 5
            };
            var code = error is EvidenceAdmissionException admission ? admission.Code switch
            { "ASEVD402" => 1, "ASEVD410" => 2, "ASEVD420" => 3, _ => 0 } : 0;
            if (kind is < 1 or > 5 || code is < 0 or > 3) return;
            try { Console.Error.Write($"ASEVDN16E:{(int)_stage:D2}:{kind:D2}:{code:D2}\n"); }
            catch (Exception writeError) when (writeError is not (OutOfMemoryException or StackOverflowException or AccessViolationException)) { }
        }
    }

    /// <summary>Writes one fixed progress token to the original stderr pipe; marker failure never changes control flow.</summary>
    /// <param name="milestone">One closed compile-owned point in the original N16 procedure.</param>
    /// <remarks>Writes synchronously to the existing worker pipe under the original process containment. It adds no timer, retry, reader, caller data or cleanup allowance; a blocked write remains owned until the existing OS lifetime stops the worker.</remarks>
    private static void WriteN16ClientProgress(N16ClientProgress milestone)
    {
        var marker = milestone switch
        {
            N16ClientProgress.OriginalRequestStarted => "ASEVDN16C:01\n",
            N16ClientProgress.ControlsStarted => "ASEVDN16C:02\n",
            N16ClientProgress.ControlsJoined => "ASEVDN16C:03\n",
            N16ClientProgress.OriginalResponseReceived => "ASEVDN16C:04\n",
            N16ClientProgress.OriginalResponseValidated => "ASEVDN16C:05\n",
            N16ClientProgress.ExitStarted => "ASEVDN16C:06\n",
            N16ClientProgress.ExitResponseReceived => "ASEVDN16C:07\n",
            _ => string.Empty
        };
        if (marker.Length == 0) return;
        try
        {
            Console.Error.Write(marker);
        }
        catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        {
            // A diagnostic write cannot replace the original authenticated operation result.
        }
    }
#endif

    /// <summary>Validates the fixed private acceptance frame as data; authenticates no peer or workload.</summary>
    /// <param name="phase">A bounded frame read from the original pinned root connection.</param>
    internal static void ValidateAcceptedBlockedWorkPhase(JsonElement phase)
    {
        WorkerObject(phase, ["ok", "phase", "body_blocked"], []);
        WorkerRequire(phase.GetProperty("ok").ValueKind == JsonValueKind.True
            && phase.GetProperty("phase").ValueKind == JsonValueKind.String
            && phase.GetProperty("phase").GetString() == "work-accepted"
            && phase.GetProperty("body_blocked").ValueKind == JsonValueKind.True);
    }
#endif

    /// <summary>Reports terminal worker completion only after local work, artifact finalization and cleanup stop.</summary>
#if EVIDENCE_PRIVATE_N16
    internal async ValueTask CompleteWorkerAsync(CancellationToken stoppingToken)
    {
        var tracker = new N16ExitTracker();
        try
        {
            _ = await RequestAsync(new { op = "exit" }, stoppingToken, null, tracker).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        {
            tracker.Failed(error);
            throw;
        }
    }
#else
    internal async ValueTask CompleteWorkerAsync(CancellationToken stoppingToken) =>
        _ = await RequestAsync(new { op = "exit" }, stoppingToken).ConfigureAwait(false);
#endif

    private async Task<JsonElement> RequestAsync<T>(T request, CancellationToken cancellationToken
#if EVIDENCE_PRIVATE_ACCEPTED_WORK
        , TaskCompletionSource? acceptedWork = null
#endif
#if EVIDENCE_PRIVATE_N16
        , N16ExitTracker? n16Exit = null
#endif
        )
    {
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
#if EVIDENCE_PRIVATE_N16
        if (n16Exit is not null) n16Exit.Mark(1);
#endif
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(_socketPath), cancellationToken).ConfigureAwait(false);
#if EVIDENCE_PRIVATE_N16
        n16Exit?.Begin(N16ExitStage.RootPeerCheck);
#endif
        if (RequireRootPeer(socket) != _brokerPid)
        {
            await RejectChangedRootPeerAsync(socket, _brokerPid, cancellationToken).ConfigureAwait(false);
        }
#if EVIDENCE_PRIVATE_N16
        n16Exit?.Mark(2);
        n16Exit?.Begin(N16ExitStage.RequestWrite);
#endif
        return await ExchangeAsync(socket, request, cancellationToken
#if EVIDENCE_PRIVATE_ACCEPTED_WORK
            , _brokerPid, acceptedWork
#endif
#if EVIDENCE_PRIVATE_N16
            , n16Exit
#endif
            ).ConfigureAwait(false);
    }

    /// <summary>Rejects an already detected peer replacement without sending request bytes or granting authority.</summary>
    /// <param name="socket">The original connected socket whose root peer no longer matches the pinned PID.</param>
    /// <param name="pinnedBrokerPid">The original authenticated broker PID, retained by the supervisor.</param>
    /// <param name="cancellationToken">The original request token; no replacement allowance is created.</param>
    /// <returns>An immediate ASEVD402 failure in ordinary builds. Only the private N04 build first waits for the replacement's write-side closure.</returns>
    /// <remarks>
    /// The caller performs the real root credential and pinned PID comparison before invoking this negative
    /// operation. It constructs no supervisor, admission or workload capability. Ordinary rejection performs
    /// no socket read, even if the replacement keeps its connection open. The N04-only read lets its root
    /// fixture finish sampling the actual worker peer before the socket closes and still sends zero bytes.
    /// </remarks>
    internal static ValueTask RejectChangedRootPeerAsync(Socket socket, int pinnedBrokerPid, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(socket);
#if EVIDENCE_PRIVATE_N04
        return RejectQualificationPeerAsync(socket, pinnedBrokerPid, cancellationToken);
#else
        return ValueTask.FromException(new EvidenceAdmissionException("ASEVD402", "The protected broker identity changed."));
#endif
    }

#if EVIDENCE_PRIVATE_N04
    private static async ValueTask RejectQualificationPeerAsync(Socket socket, int pinnedBrokerPid, CancellationToken cancellationToken)
    {
        uint length = 12;
        if (GetPeerCredentials(socket.SafeHandle, 1, 17, out var replacement, ref length) != 0
            || length != 12 || replacement.Pid <= 0 || replacement.Pid == pinnedBrokerPid
            || replacement.Uid != 0 || replacement.Gid != 0)
            throw new EvidenceAdmissionException("ASEVD402", "The protected broker identity changed.");
        var oneByte = new byte[1];
        if (await socket.ReceiveAsync(oneByte.AsMemory(), SocketFlags.None, cancellationToken).ConfigureAwait(false) != 0)
            throw new EvidenceAdmissionException("ASEVD402", "The protected broker identity changed.");
        throw new EvidenceAdmissionException("ASEVD402", "The protected broker identity changed.");
    }
#endif

    private static async Task<JsonElement> ExchangeAsync<T>(Socket socket, T request, CancellationToken cancellationToken
#if EVIDENCE_PRIVATE_ACCEPTED_WORK
        , int brokerPid, TaskCompletionSource? acceptedWork
#endif
#if EVIDENCE_PRIVATE_N16
        , N16ExitTracker? n16Exit
#endif
        )
    {
        var bytes = EvidenceCanonicalJson.Serialize(request);
        if (bytes.Length > 64 * 1024 - 1) throw new EvidenceAdmissionException("ASEVD402", "Control request exceeds its byte limit.");
        using var stream = new NetworkStream(socket, ownsSocket: false);
        await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(new byte[] { (byte)'\n' }, cancellationToken).ConfigureAwait(false);
#if EVIDENCE_PRIVATE_N16
        n16Exit?.Mark(3);
        n16Exit?.Begin(N16ExitStage.ResponseRead);
#endif
#if EVIDENCE_PRIVATE_ACCEPTED_WORK
        if (acceptedWork is not null)
        {
            var phase = await ReadHandshakeResponseAsync(socket, brokerPid, cancellationToken).ConfigureAwait(false);
            ValidateAcceptedBlockedWorkPhase(phase);
            acceptedWork.TrySetResult();
        }
#endif
#if EVIDENCE_PRIVATE_N16
        n16Exit?.Mark(4);
#endif
        var response = await ReadControlResponseAsync(stream, cancellationToken).ConfigureAwait(false);
#if EVIDENCE_PRIVATE_N16
        n16Exit?.Mark(5);
#endif
        return response;
    }

    /// <summary>Reads a single line-delimited acknowledgement with the fixed control response byte limit.</summary>
    /// <param name="stream">The original request stream, already authenticated by the caller.</param>
    /// <param name="cancellationToken">The original request cancellation.</param>
    /// <returns>Detached response data after a terminated, bounded frame with a successful acknowledgement.</returns>
    /// <remarks>Authentication and response-specific checks remain with the caller. The read can include bytes after the
    /// terminator because this exchange consumes one response and then closes its connection.</remarks>
    internal static async Task<JsonElement> ReadControlResponseAsync(Stream stream, CancellationToken cancellationToken)
    {
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var count = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (count == 0) throw new EvidenceAdmissionException("ASEVD402", "Protected control acknowledgement is missing.");
            var newline = Array.IndexOf(buffer, (byte)'\n', 0, count);
            var length = newline < 0 ? count : newline;
            if (length > MaximumResponseBytes - output.Length)
                throw new EvidenceAdmissionException("ASEVD420", "Control response exceeds its byte limit.");
            output.Write(buffer, 0, length);
            if (newline < 0) continue;
            var response = EvidenceCanonicalJson.Deserialize<JsonElement>(output.ToArray(), MaximumResponseBytes);
            if (!response.GetProperty("ok").GetBoolean())
                throw new EvidenceAdmissionException("ASEVD420", "The protected broker rejected execution or its output budget.");
            return response;
        }
    }
}
