using System.Net.Sockets;
using System.Text.Json;
using ForgeTrust.AppSurface.Evidence.Supervision;

namespace ForgeTrust.AppSurface.Evidence.Contracts;

// Worker-side exchange reached after ConnectAsync authenticates the root peer.
internal sealed partial class EvidenceLinuxWorkerSupervisor
{
    /// <summary>Completes the existing exchange after the socket has passed the root-peer check.</summary>
    /// <remarks>The caller owns the socket, original handshake timestamp and deadline, and both cancellation tokens.</remarks>
    private static async Task<(EvidenceLinuxWorkerDescriptor Descriptor, TimeSpan Allowance, long AllowanceSampledAt)> ReadAuthenticatedReadyAsync(
        Socket socket, string socketPath, int brokerPid, long handshakeStarted, CancellationTokenSource handshakeDeadline,
        CancellationToken handshakeToken, CancellationToken cancellationToken)
    {
        using var stream = new NetworkStream(socket, ownsSocket: false);
        var frameReader = new EvidenceLinuxWorkerHandshakeFrameReader(stream, () => RequireRootPeer(socket) == brokerPid);
        var response = await ExchangeHandshakeAsync(socket, brokerPid, stream, frameReader, handshakeToken).ConfigureAwait(false);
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
            response = await frameReader.ReadAsync(preparationCancellation.Token).ConfigureAwait(false);
            ValidateWorkerAdmissionStart(response);
            remaining = WorkerPreparationRemaining(preparationAllowance,
                TimeProvider.System.GetElapsedTime(handshakeStarted));
            using var admissionDeadline = new CancellationTokenSource(remaining < EvidenceRunBudgetLimits.Admission
                ? remaining : EvidenceRunBudgetLimits.Admission);
            using var admissionCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                preparationCancellation.Token, admissionDeadline.Token);
            response = await frameReader.ReadAsync(admissionCancellation.Token).ConfigureAwait(false);
            var finalReadySampledAt = TimeProvider.System.GetTimestamp();
            return ParseAndBindReadyResponse(response, socket, socketPath, brokerPid,
                handshakeStarted, finalReadySampledAt, preparationAllowance, admissionCancellation.Token);
        }

        return ParseAndBindReadyResponse(response, socket, socketPath, brokerPid,
            handshakeStarted, handshakeStarted, null, handshakeToken);
    }

    private static (EvidenceLinuxWorkerDescriptor Descriptor, TimeSpan Allowance, long AllowanceSampledAt) ParseAndBindReadyResponse(
        JsonElement response, Socket socket, string socketPath, int brokerPid, long handshakeStarted, long finalReadySampledAt,
        TimeSpan? originalPreparationAllowance, CancellationToken admissionToken)
    {
        admissionToken.ThrowIfCancellationRequested();
        var freshAllowance = ParseWorkerRemainingAllowance(response);
        var boundedAllowance = BoundWorkerReadyAllowance(freshAllowance, originalPreparationAllowance,
            TimeProvider.System, handshakeStarted, finalReadySampledAt);
        var descriptor = ParseWorkerDescriptor(response.GetProperty("descriptor"));
        ValidateWorkerRuntimeBinding(descriptor, socketPath, brokerPid, Environment.ProcessId, GetUid(), GetGid(), DateTimeOffset.UtcNow);
        if (RequireRootPeer(socket) != brokerPid) throw InvalidWorkerDescriptor();
        ValidateWorkerPreparationCompletion(admissionToken, originalPreparationAllowance,
            TimeProvider.System.GetElapsedTime(handshakeStarted));
        return (descriptor, boundedAllowance.Allowance, boundedAllowance.SampledAt);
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
                || milliseconds is <= 0 or > SupervisionTimeLimits.JobMilliseconds) throw InvalidWorkerDescriptor();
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
        if (allowance <= TimeSpan.Zero || allowance > SupervisionTimeLimits.Job
            || elapsed < TimeSpan.Zero || elapsed >= allowance) throw InvalidWorkerDescriptor();
        return allowance - elapsed;
    }

    /// <summary>Caps a phased ready allowance by the original preparation remainder at the final worker sample.</summary>
    /// <param name="freshReadyAllowance">The broker's fresh positive ready allowance, at most one hour.</param>
    /// <param name="originalPreparationAllowance">The initial authenticated preparation allowance, or null for the legacy exchange.</param>
    /// <param name="clock">The monotonic clock for both worker timestamps.</param>
    /// <param name="handshakeStarted">The original sample used by the legacy exchange.</param>
    /// <param name="finalReadySampledAt">The sample taken after the phased final response has been read.</param>
    /// <returns>The effective allowance and the timestamp from which the supervisor charges later work.</returns>
    /// <exception cref="EvidenceAdmissionException">Fixed ASEVD402 for invalid bounds or an expired original preparation allowance.</exception>
    /// <remarks>The broker samples both values from the same fixed deadline. Its first sample is
    /// rounded down to milliseconds and taken after connection starts. Charging the full connection
    /// interval against that first sample bounds preparation and response transit even if READY stalls.</remarks>
    internal static (TimeSpan Allowance, long SampledAt) BoundWorkerReadyAllowance(TimeSpan freshReadyAllowance,
        TimeSpan? originalPreparationAllowance, TimeProvider clock, long handshakeStarted, long finalReadySampledAt)
    {
        if (freshReadyAllowance <= TimeSpan.Zero || freshReadyAllowance > SupervisionTimeLimits.Job)
            throw InvalidWorkerDescriptor();
        if (originalPreparationAllowance is not { } original) return (freshReadyAllowance, handshakeStarted);
        var originalRemaining = WorkerPreparationRemaining(original, clock.GetElapsedTime(handshakeStarted, finalReadySampledAt));
        return (freshReadyAllowance < originalRemaining ? freshReadyAllowance : originalRemaining, finalReadySampledAt);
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

    private static async Task<JsonElement> ExchangeHandshakeAsync(Socket socket, int brokerPid, NetworkStream stream,
        EvidenceLinuxWorkerHandshakeFrameReader frameReader, CancellationToken token)
    {
        if (RequireRootPeer(socket) != brokerPid) throw InvalidWorkerDescriptor();
        await stream.WriteAsync(EvidenceCanonicalJson.Serialize(new { op = "ready" }), token).ConfigureAwait(false);
        await stream.WriteAsync(new byte[] { (byte)'\n' }, token).ConfigureAwait(false);
        return await frameReader.ReadAsync(token).ConfigureAwait(false);
    }

}

/// <summary>Reads bounded handshake frames in order while retaining bytes after each newline for the next phase.</summary>
/// <remarks>The caller owns the stream and supplies the connected socket's live peer check. This reader grants no identity or admission.</remarks>
internal sealed class EvidenceLinuxWorkerHandshakeFrameReader(Stream stream, Func<bool> checkTransport)
{
    private const int MaximumFrameBytes = SupervisionControlLineFraming.MaximumResponseLineBytes;
    private readonly byte[] _buffer = new byte[8192];
    private int _offset;
    private int _count;

    /// <summary>Reads the next bounded JSON frame without consuming any following frame bytes.</summary>
    /// <param name="token">The original phase or job deadline token.</param>
    /// <returns>Detached JSON data; the original caller remains responsible for phase validation and admission.</returns>
    internal async Task<JsonElement> ReadAsync(CancellationToken token)
    {
        using var output = new MemoryStream();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (!checkTransport()) throw InvalidWorkerHandshakeFrame();
            if (_offset == _count)
            {
                _count = await stream.ReadAsync(_buffer.AsMemory(), token).ConfigureAwait(false);
                _offset = 0;
                if (_count == 0 || !checkTransport()) throw InvalidWorkerHandshakeFrame();
                token.ThrowIfCancellationRequested();
            }

            var newline = Array.IndexOf(_buffer, (byte)'\n', _offset, _count - _offset);
            var bytesToCopy = newline < 0 ? _count - _offset : newline - _offset;
            if (bytesToCopy >= MaximumFrameBytes - output.Length)
                throw InvalidWorkerHandshakeFrame();
            output.Write(_buffer, _offset, bytesToCopy);
            _offset += bytesToCopy;
            if (newline < 0) continue;

            _offset++;
            var response = EvidenceCanonicalJson.Deserialize<JsonElement>(output.ToArray(), MaximumFrameBytes);
            token.ThrowIfCancellationRequested();
            if (!checkTransport()) throw InvalidWorkerHandshakeFrame();
            return response;
        }
    }

    private static EvidenceAdmissionException InvalidWorkerHandshakeFrame() =>
        new("ASEVD402", "The protected worker descriptor or acknowledgement is invalid.");
}
