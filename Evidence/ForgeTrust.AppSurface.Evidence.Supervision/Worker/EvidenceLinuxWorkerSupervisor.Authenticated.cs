using System.Net.Sockets;
using System.Text.Json;
using ForgeTrust.AppSurface.Evidence.Supervision;

namespace ForgeTrust.AppSurface.Evidence.Contracts;

internal sealed partial class EvidenceLinuxWorkerSupervisor
{
    private readonly string _socketPath;
    private readonly int _brokerPid;
    private readonly long _allowanceSampledAt;
    private readonly TimeSpan _allowance;
    private int _closed;
    private EvidenceLinuxWorkerSupervisor(string socketPath, int brokerPid, EvidenceLinuxWorkerDescriptor descriptor,
        long allowanceSampledAt, TimeSpan jobAllowance)
    {
        _socketPath = socketPath;
        _brokerPid = brokerPid;
        Descriptor = descriptor;
        _allowanceSampledAt = allowanceSampledAt;
        _allowance = jobAllowance;
    }

    /// <summary>Gets the exact protected descriptor captured at handshake, with no environment-derived authority.</summary>
    internal EvidenceLinuxWorkerDescriptor Descriptor { get; }
    /// <inheritdoc />
    public string RunId => Descriptor.RunId;
    /// <summary>Gets the effective allowance, charging time since its final worker sample (or the original handshake for legacy peers).</summary>
    internal TimeSpan JobRemaining
    {
        get
        {
            var remaining = _allowance - TimeProvider.System.GetElapsedTime(_allowanceSampledAt);
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }
    }
    /// <summary>Gets the effective allowance and its sample time for downstream budget accounting.</summary>
    internal (long SampledAt, TimeSpan Allowance) JobAllowance => (_allowanceSampledAt, _allowance);

    /// <summary>Gets whether the authenticated worker can still admit new work.</summary>
    /// <remarks>Closing admission is irreversible. The original identity and deadline still govern final collection.</remarks>
    public bool IsArmed => Volatile.Read(ref _closed) == 0 && HasCurrentCollectionLease;

    /// <inheritdoc />
    public bool HasCurrentCollectionLease => JobRemaining > TimeSpan.Zero
        && Environment.ProcessId == Descriptor.WorkerPid && GetUid() == Descriptor.WorkerUid;

    /// <inheritdoc />
    public void CloseAdmission() => Interlocked.Exchange(ref _closed, 1);

#if EVIDENCE_PRIVATE_N16
    private EvidenceLinuxWorkerHandshakeFrameReader? _acceptedReader;
    private Task<JsonElement>? _pendingWait;

    /// <summary>Begins the fixed N16 request after activation under the original job and admission limits.</summary>
    /// <returns>The connection the caller must retain through the entire stop and join.</returns>
    internal async Task<IDisposable> OpenAcceptedWorkAsync(CancellationToken callerCancellation)
    {
        if (!IsArmed || _acceptedReader is not null) throw InvalidWorkerDescriptor();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(callerCancellation);
        deadline.CancelAfter(TimeSpan.FromTicks(Math.Min(JobRemaining.Ticks,
            TimeSpan.FromSeconds(Descriptor.AdmissionSeconds).Ticks)));
        var token = deadline.Token;
        var stream = await OpenRequestAsync(new { op = EvidenceAcceptedWorkControlRequest.WireOperation }, token)
            .ConfigureAwait(false);
        try
        {
            var reader = new EvidenceLinuxWorkerHandshakeFrameReader(stream, () => RequireRootPeer(stream.Socket) == _brokerPid);
            ValidateAcceptedWorkReply(await reader.ReadAsync(token).ConfigureAwait(false), final: false);
            _acceptedReader = reader;
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    /// <summary>Rejects a missing, repeated or out-of-order phase on the private two-frame exchange.</summary>
    internal static void ValidateAcceptedWorkReply(JsonElement reply, bool final)
    {
        WorkerObject(reply, final ? ["ok"] : ["ok", "phase"], []);
        WorkerRequire(reply.GetProperty("ok").ValueKind == JsonValueKind.True);
        if (!final)
        {
            const string phase = EvidenceAcceptedWorkControlRequest.AcceptedPhase;
            WorkerRequire(WorkerString(reply, "phase", phase.Length) == phase);
        }
    }
#endif

    /// <inheritdoc />
    public async ValueTask RequestStopAsync(CancellationToken stoppingToken)
    {
        CloseAdmission();
#if EVIDENCE_PRIVATE_N16
        // The lifecycle invokes stop and owned-exit checks in order. Send both under the same
        // original stop deadline and retain the actual WAIT response for the owned-exit check.
        var stop = RequestAsync(new { op = "stop" }, stoppingToken);
        _pendingWait = RequestAsync(new { op = "wait" }, stoppingToken);
        // An earlier worker failure must still send and join the cleanup requests.
        var completion = _acceptedReader?.ReadAsync(stoppingToken)
            ?? Task.FromException<JsonElement>(InvalidWorkerDescriptor());
        await Task.WhenAll(stop, _pendingWait, completion).ConfigureAwait(false);
        ValidateAcceptedWorkReply(await completion.ConfigureAwait(false), final: true);
#else
        await RequestAsync(new { op = "stop" }, stoppingToken).ConfigureAwait(false);
#endif
    }

    /// <inheritdoc />
    public async ValueTask WaitForOwnedExitAsync(CancellationToken stoppingToken)
    {
#if EVIDENCE_PRIVATE_N16
        stoppingToken.ThrowIfCancellationRequested();
        var response = await (_pendingWait ?? throw new EvidenceAdmissionException("ASEVD410", "Missing WAIT request."))
            .ConfigureAwait(false);
#else
        var response = await RequestAsync(new { op = "wait" }, stoppingToken).ConfigureAwait(false);
#endif
        if (!response.GetProperty("owned_exit").GetBoolean())
            throw new EvidenceAdmissionException("ASEVD410", "Restricted child or output pump exit was not confirmed.");
    }


    /// <summary>Reports terminal worker completion only after local work, artifact finalization and cleanup stop.</summary>
    internal async ValueTask CompleteWorkerAsync(CancellationToken stoppingToken) =>
        _ = await RequestAsync(new { op = "exit" }, stoppingToken).ConfigureAwait(false);

    private async Task<JsonElement> RequestAsync<T>(T request, CancellationToken cancellationToken)
    {
        using var stream = await OpenRequestAsync(request, cancellationToken).ConfigureAwait(false);
        return await ReadControlResponseAsync(stream, cancellationToken).ConfigureAwait(false);
    }

    private async Task<NetworkStream> OpenRequestAsync<T>(T request, CancellationToken cancellationToken)
    {
#if EVIDENCE_PRIVATE_N04
        // The second peer lives alongside the original listener in this job's private directory.
        var path = await LinuxRunWorkspace.WaitForTestPeerAsync(_socketPath, Descriptor.WorkerGid, cancellationToken)
            .ConfigureAwait(false);
#else
        var path = _socketPath;
#endif
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        return await OpenControlStreamAsync(socket, path, SendAsync, cancellationToken).ConfigureAwait(false);

        Task SendAsync(NetworkStream stream, CancellationToken token)
        {
            var peerPid = RequireRootPeer(stream.Socket);
#if EVIDENCE_PRIVATE_N04
            // Retain the PID observed on this exact connection for the isolated fixture only.
            Console.Error.WriteLine(FormattableString.Invariant($"{LinuxSlotNegativeObservation.BrokerPeerPrefix}{peerPid}"));
#endif
            return WriteControlRequestAsync(stream, _brokerPid, peerPid, request, token);
        }
    }

    /// <summary>Owns a fresh Unix socket until the request succeeds and the caller takes the response stream.</summary>
    /// <remarks>This transport helper grants no admission. The worker checks the live peer and pinned broker
    /// in its private send operation before writing any bytes. Failure at either stage closes the connection.</remarks>
    /// <param name="socket">Unconnected socket whose ownership transfers on entry.</param>
    /// <param name="path">Unix endpoint for this request.</param>
    /// <param name="send">Operation on the connected stream, using the original cancellation token.</param>
    /// <param name="cancellationToken">Deadline shared by connection and send.</param>
    /// <returns>The caller-owned stream, still open for the reply.</returns>
    internal static async Task<NetworkStream> OpenControlStreamAsync(Socket socket, string path,
        Func<NetworkStream, CancellationToken, Task> send, CancellationToken cancellationToken)
    {
        NetworkStream? stream = null;
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), cancellationToken).ConfigureAwait(false);
            stream = new NetworkStream(socket, ownsSocket: true);
            await send(stream, cancellationToken).ConfigureAwait(false);
            return stream;
        }
        catch
        {
            if (stream is null) socket.Dispose();
            else stream.Dispose();
            throw;
        }
    }

    /// <summary>Writes one bounded control line only when the authenticated peer matches the original broker.</summary>
    /// <remarks>The caller must authenticate the root peer on the same socket before supplying its PID.
    /// This framing operation cannot authenticate a socket or establish a worker lease.</remarks>
    /// <param name="stream">The caller-owned stream for the current connection.</param>
    /// <param name="brokerPid">The positive PID pinned during the original handshake.</param>
    /// <param name="peerPid">The PID returned by the live root-peer check.</param>
    /// <param name="request">The control operation to serialize.</param>
    /// <param name="cancellationToken">The original request cancellation.</param>
    /// <exception cref="EvidenceAdmissionException">ASEVD402 before any I/O on a PID mismatch or oversized request.</exception>
    internal static async Task WriteControlRequestAsync<T>(Stream stream, int brokerPid, int peerPid, T request,
        CancellationToken cancellationToken)
    {
        if (brokerPid <= 0 || peerPid != brokerPid)
            throw new EvidenceAdmissionException("ASEVD402", "The protected broker identity changed.");
        var bytes = EvidenceCanonicalJson.Serialize(request);
        if (bytes.Length >= SupervisionControlLineFraming.MaximumRequestLineBytes)
            throw new EvidenceAdmissionException("ASEVD402", "Control request exceeds its byte limit.");
        await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(new byte[] { (byte)'\n' }, cancellationToken).ConfigureAwait(false);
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
