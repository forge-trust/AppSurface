using System.Net.Sockets;
using System.Text.Json;

namespace ForgeTrust.AppSurface.Evidence.Contracts;

// Worker-side exchange reached after ConnectAsync authenticates the root peer.
internal sealed partial class EvidenceLinuxWorkerSupervisor
{
    /// <summary>Completes the existing exchange after the socket has passed the root-peer check.</summary>
    /// <remarks>The caller owns the socket, the original handshake deadline, and both cancellation tokens.</remarks>
    private static async Task<(EvidenceLinuxWorkerDescriptor Descriptor, TimeSpan Allowance)> ReadAuthenticatedReadyAsync(
        Socket socket, string socketPath, int brokerPid, long handshakeStarted, CancellationTokenSource handshakeDeadline,
        CancellationToken handshakeToken, CancellationToken cancellationToken)
    {
        var response = await ExchangeHandshakeAsync(socket, brokerPid, handshakeToken).ConfigureAwait(false);
        if (response.TryGetProperty("phase", out _))
        {
            // Only an already authenticated root can announce preparation. The first connect/read
            // remains bounded by Admission; preparation consumes the original job allowance.
            var preparationAllowance = ParseWorkerPreparationAllowance(response);
            handshakeToken.ThrowIfCancellationRequested();
            handshakeDeadline.CancelAfter(Timeout.InfiniteTimeSpan);
            var remaining = WorkerPreparationRemaining(preparationAllowance,
                TimeProvider.System.GetElapsedTime(handshakeStarted));
            using var preparationDeadline = new CancellationTokenSource(remaining);
            using var preparationCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, preparationDeadline.Token);
            response = await ReadHandshakeResponseAsync(socket, brokerPid, preparationCancellation.Token).ConfigureAwait(false);
            ValidateWorkerAdmissionStart(response);
            remaining = WorkerPreparationRemaining(preparationAllowance,
                TimeProvider.System.GetElapsedTime(handshakeStarted));
            using var admissionDeadline = new CancellationTokenSource(remaining < EvidenceRunBudgetLimits.Admission
                ? remaining : EvidenceRunBudgetLimits.Admission);
            using var admissionCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                preparationCancellation.Token, admissionDeadline.Token);
            response = await ReadHandshakeResponseAsync(socket, brokerPid, admissionCancellation.Token).ConfigureAwait(false);
            return ParseAndBindReadyResponse(response, socket, socketPath, brokerPid,
                handshakeStarted, preparationAllowance, admissionCancellation.Token);
        }

        return ParseAndBindReadyResponse(response, socket, socketPath, brokerPid,
            handshakeStarted, null, handshakeToken);
    }

    private static (EvidenceLinuxWorkerDescriptor Descriptor, TimeSpan Allowance) ParseAndBindReadyResponse(
        JsonElement response, Socket socket, string socketPath, int brokerPid, long started,
        TimeSpan? originalPreparationAllowance, CancellationToken admissionToken)
    {
        admissionToken.ThrowIfCancellationRequested();
        var allowance = ParseWorkerRemainingAllowance(response);
        if (originalPreparationAllowance is { } original && allowance > original) allowance = original;
        var descriptor = ParseWorkerDescriptor(response.GetProperty("descriptor"));
        ValidateWorkerRuntimeBinding(descriptor, socketPath, brokerPid, Environment.ProcessId, GetUid(), GetGid(), DateTimeOffset.UtcNow);
        if (RequireRootPeer(socket) != brokerPid) throw InvalidWorkerDescriptor();
        ValidateWorkerPreparationCompletion(admissionToken, originalPreparationAllowance,
            TimeProvider.System.GetElapsedTime(started));
        return (descriptor, allowance);
    }

    /// <summary>Requires the live original admission token and preparation allowance after final synchronous validation.</summary>
    /// <param name="admissionToken">The actual still-owned admission/job token; caller cancellation stays cancellation.</param>
    /// <param name="originalPreparationAllowance">Original root preparation allowance, or null for the legacy ready exchange.</param>
    /// <param name="elapsed">All monotonic elapsed connection time, including final parsing and runtime validation.</param>
    /// <exception cref="OperationCanceledException">The original admission/job token has expired or been cancelled.</exception>
    /// <exception cref="EvidenceAdmissionException">Fixed ASEVD402 when the original preparation allowance has expired.</exception>
    /// <remarks>Data-only guard; no supervisor, authentication or admission can be issued by this method.</remarks>
    internal static void ValidateWorkerPreparationCompletion(CancellationToken admissionToken,
        TimeSpan? originalPreparationAllowance, TimeSpan elapsed)
    {
        admissionToken.ThrowIfCancellationRequested();
        if (originalPreparationAllowance is { } original) _ = WorkerPreparationRemaining(original, elapsed);
    }

    /// <summary>Parses an authenticated-root preparation announcement as bounded data, never admission.</summary>
    /// <param name="response">Exactly ok, phase and remaining_job_ms; phase must be pre-admission.</param>
    /// <returns>The positive original root job allowance, at most one hour.</returns>
    /// <exception cref="EvidenceAdmissionException">Fixed ASEVD402 for any invalid or ambiguous announcement.</exception>
    internal static TimeSpan ParseWorkerPreparationAllowance(JsonElement response)
    {
        try
        {
            WorkerObject(response, ["ok", "phase", "remaining_job_ms"], []);
            if (response.GetProperty("ok").ValueKind != JsonValueKind.True
                || response.GetProperty("phase").GetString() != "pre-admission") throw InvalidWorkerDescriptor();
            var number = response.GetProperty("remaining_job_ms");
            if (number.ValueKind != JsonValueKind.Number || !number.TryGetInt64(out var milliseconds)
                || milliseconds is <= 0 or > 3600000) throw InvalidWorkerDescriptor();
            return TimeSpan.FromMilliseconds(milliseconds);
        }
        catch (Exception error) when (error is InvalidOperationException
            or KeyNotFoundException or FormatException or OverflowException)
        { throw InvalidWorkerDescriptor(); }
    }

    /// <summary>Requires the exact root phase transition; it conveys no descriptor or admission capability.</summary>
    /// <param name="response">Exactly ok=true and phase=admission-start.</param>
    /// <exception cref="EvidenceAdmissionException">Fixed ASEVD402 for malformed or unexpected transitions.</exception>
    internal static void ValidateWorkerAdmissionStart(JsonElement response)
    {
        try
        {
            WorkerObject(response, ["ok", "phase"], []);
            if (response.GetProperty("ok").ValueKind != JsonValueKind.True
                || response.GetProperty("phase").GetString() != "admission-start") throw InvalidWorkerDescriptor();
        }
        catch (Exception error) when (error is InvalidOperationException
            or KeyNotFoundException or FormatException or OverflowException)
        { throw InvalidWorkerDescriptor(); }
    }

    /// <summary>Subtracts all observed connection time from the original preparation allowance without resetting it.</summary>
    /// <param name="allowance">Authenticated positive root allowance, at most one hour.</param>
    /// <param name="elapsed">Monotonic elapsed time since this worker began its original connection.</param>
    /// <returns>Strictly positive remaining preparation time.</returns>
    /// <exception cref="EvidenceAdmissionException">Fixed ASEVD402 for invalid bounds or expiry.</exception>
    /// <remarks>This arithmetic helper creates no peer, supervisor, owner or admission.</remarks>
    internal static TimeSpan WorkerPreparationRemaining(TimeSpan allowance, TimeSpan elapsed)
    {
        if (allowance <= TimeSpan.Zero || allowance > TimeSpan.FromHours(1)
            || elapsed < TimeSpan.Zero || elapsed >= allowance) throw InvalidWorkerDescriptor();
        return allowance - elapsed;
    }

    /// <summary>Compares parsed facts to independently observed runtime identity; constructs no supervisor or admission.</summary>
    /// <param name="descriptor">Parsed protected metadata.</param>
    /// <param name="socketPath">Actual requested control channel.</param>
    /// <param name="authenticatedBrokerPid">PID read from the actual root SO_PEERCRED.</param>
    /// <param name="currentPid">Actual current worker process ID.</param>
    /// <param name="currentUid">Actual current worker UID.</param>
    /// <param name="currentGid">Actual current worker primary GID.</param>
    /// <param name="utcNow">Actual current time, used only for expiry comparison.</param>
    internal static void ValidateWorkerRuntimeBinding(EvidenceLinuxWorkerDescriptor descriptor, string socketPath,
        int authenticatedBrokerPid, int currentPid, uint currentUid, uint currentGid, DateTimeOffset utcNow)
    {
        WorkerRequire(descriptor is not null && descriptor.SocketPath == socketPath && authenticatedBrokerPid > 0
            && descriptor.BrokerPid == authenticatedBrokerPid && descriptor.WorkerPid == currentPid
            && currentUid > 0 && currentGid > 0 && descriptor.WorkerUid == currentUid && descriptor.WorkerGid == currentGid
            && descriptor.JobDeadlineUtc > utcNow);
    }

    private static async Task<JsonElement> ExchangeHandshakeAsync(Socket socket, int brokerPid, CancellationToken token)
    {
        if (RequireRootPeer(socket) != brokerPid) throw InvalidWorkerDescriptor();
        using var stream = new NetworkStream(socket, ownsSocket: false);
        await stream.WriteAsync(EvidenceCanonicalJson.Serialize(new { op = "ready" }), token).ConfigureAwait(false);
        await stream.WriteAsync(new byte[] { (byte)'\n' }, token).ConfigureAwait(false);
        return await ReadHandshakeResponseAsync(socket, brokerPid, token).ConfigureAwait(false);
    }

    private static async Task<JsonElement> ReadHandshakeResponseAsync(Socket socket, int brokerPid, CancellationToken token)
    {
        // Reading one bounded byte preserves the next phase even if root frames arrive in one packet.
        // Artifact exchanges retain their separate existing bulk reader.
        using var stream = new NetworkStream(socket, ownsSocket: false);
        return await ReadHandshakeFrameAsync(stream, () => RequireRootPeer(socket) == brokerPid, token)
            .ConfigureAwait(false);
    }

    /// <summary>Reads one detached JSON frame while the original transport check remains valid.</summary>
    /// <param name="stream">The caller-owned stream for observing the existing handshake.</param>
    /// <param name="checkTransport">Checks continuity before and after each byte read.</param>
    /// <param name="token">The original phase token or worker preparation allowance.</param>
    /// <returns>The bounded decoded frame, leaving the next phase unread.</returns>
    /// <remarks>The original socket caller supplies the live root-peer check. Decoded data conveys no authentication or admission.</remarks>
    internal static async Task<JsonElement> ReadHandshakeFrameAsync(Stream stream, Func<bool> checkTransport, CancellationToken token)
    {
        using var output = new MemoryStream();
        var one = new byte[1];
        while (output.Length < 64 * 1024)
        {
            token.ThrowIfCancellationRequested();
            if (!checkTransport() || await stream.ReadAsync(one, token).ConfigureAwait(false) != 1)
                throw InvalidWorkerDescriptor();
            if (!checkTransport()) throw InvalidWorkerDescriptor();
            token.ThrowIfCancellationRequested();
            if (one[0] == '\n')
            {
                var response = EvidenceCanonicalJson.Deserialize<JsonElement>(output.ToArray(), 64 * 1024);
                token.ThrowIfCancellationRequested();
                return response;
            }
            output.WriteByte(one[0]);
        }
        throw InvalidWorkerDescriptor();
    }

}
