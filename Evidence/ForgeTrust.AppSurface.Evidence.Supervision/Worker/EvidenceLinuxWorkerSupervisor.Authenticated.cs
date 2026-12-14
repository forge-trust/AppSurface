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

    /// <summary>Gets whether the authenticated worker can still admit new work.</summary>
    /// <remarks>Closing admission is irreversible. The original identity and deadline still govern final collection.</remarks>
    public bool IsArmed => Volatile.Read(ref _closed) == 0 && HasCurrentCollectionLease;

    /// <inheritdoc />
    public bool HasCurrentCollectionLease => JobRemaining > TimeSpan.Zero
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


    /// <summary>Reports terminal worker completion only after local work, artifact finalization and cleanup stop.</summary>
    internal async ValueTask CompleteWorkerAsync(CancellationToken stoppingToken) =>
        _ = await RequestAsync(new { op = "exit" }, stoppingToken).ConfigureAwait(false);

    private async Task<JsonElement> RequestAsync<T>(T request, CancellationToken cancellationToken
        )
    {
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(_socketPath), cancellationToken).ConfigureAwait(false);
        if (RequireRootPeer(socket) != _brokerPid)
        {
            await RejectChangedRootPeerAsync(socket).ConfigureAwait(false);
        }
        return await ExchangeAsync(socket, request, cancellationToken
            ).ConfigureAwait(false);
    }

    /// <summary>Rejects an already detected peer replacement without sending request bytes or granting authority.</summary>
    /// <param name="socket">The original connected socket whose root peer no longer matches the pinned PID.</param>
    /// <returns>An immediate ASEVD402 failure without reading or writing the socket.</returns>
    /// <remarks>The caller compares the authenticated root peer with the pinned broker PID before rejection.</remarks>
    internal static ValueTask RejectChangedRootPeerAsync(Socket socket)
    {
        ArgumentNullException.ThrowIfNull(socket);
        return ValueTask.FromException(new EvidenceAdmissionException("ASEVD402", "The protected broker identity changed."));
    }


    private static async Task<JsonElement> ExchangeAsync<T>(Socket socket, T request, CancellationToken cancellationToken
        )
    {
        var bytes = EvidenceCanonicalJson.Serialize(request);
        if (bytes.Length > 64 * 1024 - 1) throw new EvidenceAdmissionException("ASEVD402", "Control request exceeds its byte limit.");
        using var stream = new NetworkStream(socket, ownsSocket: false);
        await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(new byte[] { (byte)'\n' }, cancellationToken).ConfigureAwait(false);
        var response = await ReadControlResponseAsync(stream, cancellationToken).ConfigureAwait(false);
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
