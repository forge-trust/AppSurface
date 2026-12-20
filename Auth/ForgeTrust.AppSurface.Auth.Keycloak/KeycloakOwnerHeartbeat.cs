using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace ForgeTrust.AppSurface.Auth.Keycloak;

/// <summary>Tracks one server-side Keycloak owner connection using bounded heartbeat frames.</summary>
/// <remarks>
/// The listener accepts one connection and stops listening immediately after that accept. The initial accept and
/// first frame share one eight-second deadline; subsequent frames and acknowledgements are independently bounded
/// to eight seconds. This is coordination for a same-user process and trusted daemon. It is not authentication
/// against a host administrator or a trusted daemon.
/// </remarks>
internal sealed class KeycloakOwnerHeartbeat : IAsyncDisposable
{
    private const int AwaitingAcknowledgement = 0;
    private const int AcknowledgementInProgress = 1;
    private const int Acknowledged = 2;
    private const int Monitoring = 3;
    private const int Disposed = 4;
    private static readonly byte[] Acknowledgement = [KeycloakWorkerProtocol.OwnerHeartbeatAcknowledgement];

    private readonly TcpClient _client;
    private readonly NetworkStream _stream;
    private readonly byte[] _expectedFrame;
    private readonly TimeSpan _operationTimeout;
    private readonly TimeProvider _clock;
    private int _state;

    private KeycloakOwnerHeartbeat(TcpClient client, byte[] expectedFrame, TimeSpan operationTimeout, TimeProvider clock)
    {
        _client = client;
        _stream = client.GetStream();
        _expectedFrame = expectedFrame;
        _operationTimeout = operationTimeout;
        _clock = clock;
    }

    /// <summary>Accepts one owner connection and validates its first fixed-size heartbeat frame.</summary>
    /// <param name="port">The TCP port to bind; ports must be greater than 1024.</param>
    /// <param name="expectedOwner">The expected owner identifier in GUID <c>N</c> format.</param>
    /// <param name="cancellationToken">Cancels the accept or first-frame read.</param>
    /// <param name="listenerReady">Optional nonsecret readiness publication invoked only after the listener has bound.</param>
    /// <param name="timeProvider">Optional clock for elapsed time and timers throughout the accepted connection.</param>
    /// <param name="frameReadProgress">Optional test signal reporting the number of frame bytes consumed.</param>
    /// <returns>A heartbeat tied to the accepted connection.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="port"/> is outside the supported range.</exception>
    /// <exception cref="ArgumentException"><paramref name="expectedOwner"/> is not a GUID in <c>N</c> format.</exception>
    /// <exception cref="TimeoutException">The connection and first frame did not arrive within eight seconds.</exception>
    /// <exception cref="InvalidDataException">The first frame was incomplete or did not match the expected owner.</exception>
    /// <exception cref="OperationCanceledException">The caller canceled the operation.</exception>
    internal static Task<KeycloakOwnerHeartbeat> AcceptAsync(
        int port,
        string expectedOwner,
        CancellationToken cancellationToken,
        Action? listenerReady = null,
        TimeProvider? timeProvider = null,
        Action<int>? frameReadProgress = null)
        => AcceptAsync(port, expectedOwner, KeycloakWorkerProtocol.OwnerHeartbeatOperationTimeout, cancellationToken,
            listenerReady, timeProvider, frameReadProgress);

    /// <summary>Accepts one owner connection with an injectable deadline for focused protocol tests.</summary>
    /// <param name="port">The TCP port to bind; ports must be greater than 1024.</param>
    /// <param name="expectedOwner">The expected owner identifier in GUID <c>N</c> format.</param>
    /// <param name="operationTimeout">The test deadline used for the initial accept and first frame and later operations.</param>
    /// <param name="cancellationToken">Cancels the accept or first-frame read.</param>
    /// <param name="listenerReady">Optional nonsecret readiness publication invoked only after the listener has bound.</param>
    /// <param name="timeProvider">Optional clock for elapsed time and timers throughout the accepted connection.</param>
    /// <param name="frameReadProgress">Optional test signal reporting the number of frame bytes consumed.</param>
    /// <returns>A heartbeat tied to the accepted connection.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The port or test deadline is outside the supported range.</exception>
    /// <exception cref="ArgumentException"><paramref name="expectedOwner"/> is not a GUID in <c>N</c> format.</exception>
    /// <exception cref="TimeoutException">The connection and first frame did not arrive before the deadline.</exception>
    /// <exception cref="InvalidDataException">The first frame was incomplete or did not match the expected owner.</exception>
    /// <exception cref="OperationCanceledException">The caller canceled the operation.</exception>
    internal static Task<KeycloakOwnerHeartbeat> AcceptAsync(
        int port,
        string expectedOwner,
        TimeSpan operationTimeout,
        CancellationToken cancellationToken,
        Action? listenerReady = null,
        TimeProvider? timeProvider = null,
        Action<int>? frameReadProgress = null)
    {
        if (!KeycloakWorkerProtocol.IsOwnerHeartbeatPort(port))
            throw new ArgumentOutOfRangeException(nameof(port), FormattableString.Invariant(
                $"The owner heartbeat port must be between {KeycloakWorkerProtocol.MinimumOwnerHeartbeatPort} and {KeycloakWorkerProtocol.MaximumOwnerHeartbeatPort}."));
        ValidateArguments(expectedOwner, operationTimeout);
        return AcceptCoreAsync(new TcpListener(IPAddress.Any, port), expectedOwner, operationTimeout,
            cancellationToken, listenerReady, timeProvider ?? TimeProvider.System, frameReadProgress, startListener: true);
    }

    /// <summary>Accepts through a listener already bound by a loopback protocol fixture.</summary>
    /// <remarks>This test seam preserves the production port-range check on the integer-based entry point.</remarks>
    /// <param name="listener">The already-bound loopback listener to consume and stop.</param>
    /// <param name="expectedOwner">The expected owner identifier in GUID <c>N</c> format.</param>
    /// <param name="operationTimeout">The shared deadline for accepting and reading the first frame.</param>
    /// <param name="cancellationToken">Cancels the accept or first-frame read.</param>
    /// <param name="listenerReady">Optional readiness publication invoked after the bound listener is ready.</param>
    /// <param name="timeProvider">Optional clock for elapsed time and timers throughout the accepted connection.</param>
    /// <param name="frameReadProgress">Optional test signal reporting the number of frame bytes consumed.</param>
    /// <returns>A heartbeat tied to the accepted connection.</returns>
    internal static Task<KeycloakOwnerHeartbeat> AcceptAsync(
        TcpListener listener,
        string expectedOwner,
        TimeSpan operationTimeout,
        CancellationToken cancellationToken,
        Action? listenerReady = null,
        TimeProvider? timeProvider = null,
        Action<int>? frameReadProgress = null)
    {
        ArgumentNullException.ThrowIfNull(listener);
        if (listener.LocalEndpoint is not IPEndPoint endpoint || !IPAddress.IsLoopback(endpoint.Address) || endpoint.Port == 0)
            throw new ArgumentException("The test listener must be bound to a loopback endpoint.", nameof(listener));
        ValidateArguments(expectedOwner, operationTimeout);
        return AcceptCoreAsync(listener, expectedOwner, operationTimeout, cancellationToken,
            listenerReady, timeProvider ?? TimeProvider.System, frameReadProgress, startListener: false);
    }

    private static void ValidateArguments(string expectedOwner, TimeSpan operationTimeout)
    {
        ArgumentNullException.ThrowIfNull(expectedOwner);
        if (!KeycloakWorkerProtocol.IsOwnerId(expectedOwner))
            throw new ArgumentException("The expected owner identifier must be a GUID in N format.", nameof(expectedOwner));
        if (operationTimeout <= TimeSpan.Zero || operationTimeout > TimeSpan.FromDays(24))
            throw new ArgumentOutOfRangeException(nameof(operationTimeout));
    }

    private static async Task<KeycloakOwnerHeartbeat> AcceptCoreAsync(
        TcpListener listener,
        string expectedOwner,
        TimeSpan operationTimeout,
        CancellationToken cancellationToken,
        Action? listenerReady,
        TimeProvider timeProvider,
        Action<int>? frameReadProgress,
        bool startListener)
    {
        var expectedFrame = KeycloakWorkerProtocol.EncodeOwnerHeartbeatFrame(expectedOwner);
        TcpClient? client = null;
        var initialDeadline = new Deadline(operationTimeout, timeProvider);
        try
        {
            client = await AcceptOneClientAsync(listener, startListener, listenerReady, initialDeadline, cancellationToken)
                .ConfigureAwait(false);
            var result = await ReadExpectedFrameAsync(
                client.GetStream(), expectedFrame, initialDeadline, cancellationToken, frameReadProgress).ConfigureAwait(false);
            if (result == FrameReadResult.EndOfStream)
                throw new InvalidDataException("The Keycloak owner connection ended before its first heartbeat.");
            if (result == FrameReadResult.Mismatch)
                throw new InvalidDataException("The Keycloak owner heartbeat was rejected.");

            return new KeycloakOwnerHeartbeat(client, expectedFrame, operationTimeout, timeProvider);
        }
        catch
        {
            client?.Dispose();
            CryptographicOperations.ZeroMemory(expectedFrame);
            throw;
        }
    }

    /// <summary>Closes the listener before handing off the accepted connection or disposing a late client.</summary>
    private static async Task<TcpClient> AcceptOneClientAsync(TcpListener listener, bool startListener,
        Action? listenerReady, Deadline deadline, CancellationToken cancellationToken)
    {
        Task<TcpClient>? acceptTask = null;
        TcpClient? client = null;
        try
        {
            if (startListener) listener.Start(1);
            listenerReady?.Invoke();
            acceptTask = listener.AcceptTcpClientAsync(cancellationToken).AsTask();
            try
            {
                var remaining = deadline.Remaining;
                if (remaining <= TimeSpan.Zero)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    throw new TimeoutException();
                }

                client = await acceptTask.WaitAsync(remaining, deadline.Clock, cancellationToken).ConfigureAwait(false);
                return client;
            }
            catch (TimeoutException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw new TimeoutException("The Keycloak owner connection timed out.");
            }
        }
        finally
        {
            listener.Stop();
            if (client is null && acceptTask is not null)
                await DisposeLateAcceptedClientAsync(acceptTask).ConfigureAwait(false);
        }
    }

    /// <summary>Writes the initial one-byte acknowledgement after the caller has published the owner reference.</summary>
    /// <param name="cancellationToken">Cancels the acknowledgement write.</param>
    /// <exception cref="InvalidOperationException">The initial acknowledgement is not available in the current state.</exception>
    /// <exception cref="TimeoutException">The acknowledgement could not be written within the operation deadline.</exception>
    /// <exception cref="IOException">The accepted owner connection failed during acknowledgement.</exception>
    /// <exception cref="OperationCanceledException">The caller canceled the operation.</exception>
    internal Task AcknowledgeAsync(CancellationToken cancellationToken) =>
        AcknowledgeAsync(WriteAcknowledgementAsync, cancellationToken);

    /// <summary>Completes the first acknowledgement against a supplied transport write.</summary>
    /// <remarks>Protocol tests can supply a failed write without relying on TCP reset timing.</remarks>
    /// <param name="writeAcknowledgement">Performs the bounded initial acknowledgement write.</param>
    /// <param name="cancellationToken">Cancels the acknowledgement write.</param>
    internal async Task AcknowledgeAsync(
        Func<CancellationToken, Task> writeAcknowledgement, CancellationToken cancellationToken)
    {
        if (Interlocked.CompareExchange(ref _state, AcknowledgementInProgress, AwaitingAcknowledgement)
            != AwaitingAcknowledgement)
            throw new InvalidOperationException("The initial owner acknowledgement is unavailable.");

        try
        {
            await writeAcknowledgement(cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _state, Acknowledged);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await DisposeAsync().ConfigureAwait(false);
            throw;
        }
        catch (TimeoutException)
        {
            await DisposeAsync().ConfigureAwait(false);
            throw new TimeoutException("The Keycloak owner acknowledgement timed out.");
        }
        catch (Exception exception) when (IsConnectionFailure(exception))
        {
            await DisposeAsync().ConfigureAwait(false);
            throw new IOException("The Keycloak owner acknowledgement failed.");
        }
    }

    /// <summary>Reads and acknowledges heartbeats until the accepted owner connection is lost.</summary>
    /// <param name="cancellationToken">Cancels monitoring; cancellation is propagated to the caller.</param>
    /// <returns>When EOF, timeout, malformed data, or a network failure ends the owner connection.</returns>
    /// <exception cref="InvalidOperationException">The initial acknowledgement was not completed or monitoring already started.</exception>
    /// <exception cref="OperationCanceledException">The caller canceled monitoring.</exception>
    internal Task WaitForLossAsync(CancellationToken cancellationToken) => WaitForLossAsync(cancellationToken, null);

    /// <summary>Reads heartbeats until loss and optionally reports each consumed frame prefix to a protocol fixture.</summary>
    /// <param name="cancellationToken">Cancels monitoring; cancellation is propagated to the caller.</param>
    /// <param name="frameReadProgress">Test signal reporting the number of bytes consumed from the current heartbeat.</param>
    /// <returns>When EOF, timeout, malformed data, or a network failure ends the owner connection.</returns>
    /// <exception cref="InvalidOperationException">The initial acknowledgement was not completed or monitoring already started.</exception>
    /// <exception cref="OperationCanceledException">The caller canceled monitoring.</exception>
    internal async Task WaitForLossAsync(CancellationToken cancellationToken, Action<int>? frameReadProgress)
    {
        if (Interlocked.CompareExchange(ref _state, Monitoring, Acknowledged) != Acknowledged)
            throw new InvalidOperationException("Owner monitoring requires a completed initial acknowledgement.");

        while (true)
        {
            try
            {
                var frameDeadline = new Deadline(_operationTimeout, _clock);
                var result = await ReadExpectedFrameAsync(
                    _stream, _expectedFrame, frameDeadline, cancellationToken, frameReadProgress).ConfigureAwait(false);
                if (result != FrameReadResult.Match)
                {
                    await DisposeAsync().ConfigureAwait(false);
                    return;
                }

                await WriteAcknowledgementAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await DisposeAsync().ConfigureAwait(false);
                throw;
            }
            catch (Exception exception) when (exception is TimeoutException || IsConnectionFailure(exception))
            {
                await DisposeAsync().ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                return;
            }
        }
    }

    /// <summary>Closes the accepted connection and clears the buffered owner frame.</summary>
    /// <returns>A completed disposal operation.</returns>
    public ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _state, Disposed);
        _stream.Dispose();
        _client.Dispose();
        CryptographicOperations.ZeroMemory(_expectedFrame);
        return ValueTask.CompletedTask;
    }

    private async Task WriteAcknowledgementAsync(CancellationToken cancellationToken)
    {
        var writeTask = _stream.WriteAsync(Acknowledgement.AsMemory(), cancellationToken).AsTask();
        await writeTask.WaitAsync(_operationTimeout, _clock, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<FrameReadResult> ReadExpectedFrameAsync(
        NetworkStream stream,
        byte[] expectedFrame,
        Deadline deadline,
        CancellationToken cancellationToken,
        Action<int>? frameReadProgress)
    {
        var receivedFrame = new byte[KeycloakWorkerProtocol.OwnerHeartbeatFrameLength];
        Task<int>? pendingRead = null;
        try
        {
            var offset = 0;
            while (offset < receivedFrame.Length)
            {
                var remaining = deadline.Remaining;
                if (remaining <= TimeSpan.Zero)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    throw new TimeoutException("The Keycloak owner heartbeat frame timed out.");
                }

                pendingRead = stream.ReadAsync(receivedFrame.AsMemory(offset), cancellationToken).AsTask();
                var count = await pendingRead.WaitAsync(remaining, deadline.Clock, cancellationToken).ConfigureAwait(false);
                pendingRead = null;
                if (count == 0)
                    return FrameReadResult.EndOfStream;

                offset += count;
                frameReadProgress?.Invoke(offset);
            }

            if (deadline.Remaining <= TimeSpan.Zero)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw new TimeoutException("The Keycloak owner heartbeat frame timed out.");
            }

            return CryptographicOperations.FixedTimeEquals(receivedFrame, expectedFrame)
                ? FrameReadResult.Match
                : FrameReadResult.Mismatch;
        }
        catch (TimeoutException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        finally
        {
            if (pendingRead is null)
                CryptographicOperations.ZeroMemory(receivedFrame);
            else
                _ = ClearFrameAfterReadAsync(pendingRead, receivedFrame);
        }
    }

    /// <summary>Observes an abandoned socket read before clearing the buffer it may still write to.</summary>
    /// <remarks>The caller closes the socket without waiting for this cleanup to finish.</remarks>
    /// <param name="readTask">The outstanding read that owns access to the frame.</param>
    /// <param name="frame">The receive buffer to clear after the read settles.</param>
    internal static async Task ClearFrameAfterReadAsync(Task<int> readTask, byte[] frame)
    {
        try
        {
            await readTask.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The caller handles the wait failure. Observe any late read failure here.
        }
        finally
        {
            CryptographicOperations.ZeroMemory(frame);
        }
    }

    private static async Task DisposeLateAcceptedClientAsync(Task<TcpClient> acceptTask)
    {
        try
        {
            var lateClient = await acceptTask.ConfigureAwait(false);
            lateClient.Dispose();
        }
        catch (Exception exception) when (exception is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            // Stopping the listener cancels a still-pending accept; no late client remains to own.
        }
    }

    private static bool IsConnectionFailure(Exception exception)
        => exception is IOException or SocketException or ObjectDisposedException;

    private enum FrameReadResult
    {
        Match,
        EndOfStream,
        Mismatch
    }

    private readonly struct Deadline
    {
        private readonly long _startedAt;
        private readonly TimeSpan _timeout;

        internal Deadline(TimeSpan timeout, TimeProvider timeProvider)
        {
            Clock = timeProvider;
            _startedAt = timeProvider.GetTimestamp();
            _timeout = timeout;
        }

        /// <summary>The clock that measures elapsed time and schedules the bounded wait.</summary>
        internal TimeProvider Clock { get; }

        internal TimeSpan Remaining => _timeout - Clock.GetElapsedTime(_startedAt);
    }
}
