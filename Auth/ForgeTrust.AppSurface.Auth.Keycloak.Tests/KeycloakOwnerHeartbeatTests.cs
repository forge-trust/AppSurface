using System.Net;
using System.Net.Sockets;
using System.Text;
using ForgeTrust.AppSurface.Auth.Keycloak;

namespace ForgeTrust.AppSurface.Auth.Keycloak.Tests;

// protects: one-connection ownership, exact fixed-size frames, bounded reads/writes, and cancellation behavior.
// fails_when: a different owner is accepted, frame deadlines reset per partial read, or loss reconnects implicitly.
// seam: loopback TCP and an internal shortened deadline; no Aspire, Docker, or external daemon.
// no_claim: this coordination token is not authentication against host root or a trusted daemon.
public sealed class KeycloakOwnerHeartbeatTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(3);

    [Fact]
    public async Task AcceptsAndAcknowledgesEachExactHeartbeatUntilEof()
    {
        var owner = Guid.NewGuid().ToString("N");
        using var listener = StartLoopbackListener(out var port);
        var accepting = KeycloakOwnerHeartbeat.AcceptAsync(listener, owner, TestTimeout, CancellationToken.None);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        var stream = client.GetStream();
        var frame = Frame(owner);
        await stream.WriteAsync(frame.AsMemory(0, 9));
        await stream.WriteAsync(frame.AsMemory(9));

        await using var heartbeat = await accepting;
        await heartbeat.AcknowledgeAsync(CancellationToken.None);
        Assert.Equal((byte)'R', await ReadAcknowledgementAsync(stream));

        var monitoring = heartbeat.WaitForLossAsync(CancellationToken.None);
        await stream.WriteAsync(frame);
        Assert.Equal((byte)'R', await ReadAcknowledgementAsync(stream));
        client.Dispose();
        await monitoring.WaitAsync(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task AcknowledgesValidHeartbeatOnlyAfterAllFragmentsArriveAndClosesOnEof()
    {
        var owner = Guid.NewGuid().ToString("N");
        var (heartbeat, client, _) = await ConnectOwnerAsync(owner, TestTimeout);
        await using (heartbeat)
        using (client)
        {
            var stream = client.GetStream();
            await heartbeat.AcknowledgeAsync(CancellationToken.None);
            Assert.Equal((byte)'R', await ReadAcknowledgementAsync(stream));

            var firstPrefixRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondPrefixRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var monitoring = heartbeat.WaitForLossAsync(CancellationToken.None, consumed =>
            {
                if (consumed >= 8) secondPrefixRead.TrySetResult();
                else if (consumed >= 3) firstPrefixRead.TrySetResult();
            });
            var acknowledgement = ReadAcknowledgementAsync(stream);
            var frame = Frame(owner);
            await stream.WriteAsync(frame.AsMemory(0, 3));
            await firstPrefixRead.Task.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.False(acknowledgement.IsCompleted, "A partial heartbeat must not receive an acknowledgement.");
            Assert.False(monitoring.IsCompleted, "Monitoring must keep the owner connection while the frame is incomplete.");

            await stream.WriteAsync(frame.AsMemory(3, 5));
            await secondPrefixRead.Task.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.False(acknowledgement.IsCompleted, "A heartbeat prefix must not receive an acknowledgement.");

            await stream.WriteAsync(frame.AsMemory(8));
            Assert.Equal((byte)'R', await acknowledgement.WaitAsync(TimeSpan.FromSeconds(1)));

            client.Client.Shutdown(SocketShutdown.Send);
            await monitoring.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.Equal(0, await stream.ReadAsync(new byte[1]).AsTask().WaitAsync(TimeSpan.FromSeconds(1)));
        }
    }

    [Fact]
    public async Task RejectsAFrameForAnotherOwner()
    {
        var expectedOwner = Guid.NewGuid().ToString("N");
        var differentOwner = Guid.NewGuid().ToString("N");
        using var listener = StartLoopbackListener(out var port);
        var accepting = KeycloakOwnerHeartbeat.AcceptAsync(listener, expectedOwner, TestTimeout, CancellationToken.None);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        await client.GetStream().WriteAsync(Frame(differentOwner));

        await Assert.ThrowsAsync<InvalidDataException>(() => accepting);
    }

    [Fact]
    public async Task RejectedOwnerFrameClosesAcceptedClientAndReleasesListener()
    {
        var expectedOwner = Guid.NewGuid().ToString("N");
        using var listener = StartLoopbackListener(out var port);
        var accepting = KeycloakOwnerHeartbeat.AcceptAsync(listener, expectedOwner, TestTimeout, CancellationToken.None);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        var stream = client.GetStream();
        await stream.WriteAsync(Frame(Guid.NewGuid().ToString("N")));

        await Assert.ThrowsAsync<InvalidDataException>(() => accepting);
        Assert.Equal(0, await stream.ReadAsync(new byte[1]).AsTask().WaitAsync(TimeSpan.FromSeconds(1)));

        using var replacement = new TcpListener(IPAddress.Any, port);
        replacement.Start();
    }

    [Fact]
    public async Task RejectsFirstFrameWhenOwnerClosesBeforeSendingACompleteFrame()
    {
        using var listener = StartLoopbackListener(out var port);
        var accepting = KeycloakOwnerHeartbeat.AcceptAsync(
            listener, Guid.NewGuid().ToString("N"), TestTimeout, CancellationToken.None);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        client.Dispose();

        await Assert.ThrowsAsync<InvalidDataException>(() => accepting);
    }

    [Fact]
    public async Task RejectsFirstFrameWhenPeerClosesAfterSendingOnlyAPrefix()
    {
        using var listener = StartLoopbackListener(out var port);
        var accepting = KeycloakOwnerHeartbeat.AcceptAsync(
            listener, Guid.NewGuid().ToString("N"), TestTimeout, CancellationToken.None);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        await client.GetStream().WriteAsync(Frame(Guid.NewGuid().ToString("N")).AsMemory(0, 7));
        client.Dispose();

        await Assert.ThrowsAsync<InvalidDataException>(() => accepting);
    }

    [Fact]
    public async Task FirstPartialFrameUsesBoundedDeadline()
    {
        var owner = Guid.NewGuid().ToString("N");
        using var listener = StartLoopbackListener(out var port);
        var clock = new ManualTimeProvider();
        var timeout = TimeSpan.FromSeconds(30);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var prefixRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var accepting = KeycloakOwnerHeartbeat.AcceptAsync(
            listener, owner, timeout, CancellationToken.None,
            () => ready.TrySetResult(), clock, consumed => { if (consumed >= 5) prefixRead.TrySetResult(); });
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(1));
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        var frame = Frame(owner);
        await client.GetStream().WriteAsync(frame.AsMemory(0, 5));
        await prefixRead.Task.WaitAsync(TimeSpan.FromSeconds(1));
        clock.Advance(timeout + TimeSpan.FromSeconds(1));
        await client.GetStream().WriteAsync(frame.AsMemory(5));

        var completed = await Task.WhenAny(accepting, Task.Delay(TimeSpan.FromSeconds(1)));
        Assert.Same(accepting, completed);
        await Assert.ThrowsAsync<TimeoutException>(() => accepting);
    }

    [Fact]
    public async Task MalformedFirstFrameIsRejected()
    {
        var owner = Guid.NewGuid().ToString("N");
        using var listener = StartLoopbackListener(out var port);
        var accepting = KeycloakOwnerHeartbeat.AcceptAsync(listener, owner, TestTimeout, CancellationToken.None);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        var malformed = Frame(owner);
        malformed[^1] = (byte)'X';
        await client.GetStream().WriteAsync(malformed);

        await Assert.ThrowsAsync<InvalidDataException>(() => accepting);
    }

    [Fact]
    public async Task ForeignHeartbeatAfterAcknowledgementEndsTheOriginalConnection()
    {
        var (heartbeat, client, _) = await ConnectOwnerAsync(Guid.NewGuid().ToString("N"), TestTimeout);
        await using (heartbeat)
        using (client)
        {
            await heartbeat.AcknowledgeAsync(CancellationToken.None);
            Assert.Equal((byte)'R', await ReadAcknowledgementAsync(client.GetStream()));
            var monitoring = heartbeat.WaitForLossAsync(CancellationToken.None);
            await client.GetStream().WriteAsync(Frame(Guid.NewGuid().ToString("N")));

            await monitoring.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.Equal(0, await client.GetStream().ReadAsync(new byte[1]).AsTask().WaitAsync(TimeSpan.FromSeconds(1)));
        }
    }

    [Fact]
    public async Task CancelledAcceptReleasesListenerWithoutTakingAnOwner()
    {
        using var listener = StartLoopbackListener(out var port);
        using var cancellation = new CancellationTokenSource();
        var accepting = KeycloakOwnerHeartbeat.AcceptAsync(listener, Guid.NewGuid().ToString("N"), TestTimeout, cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => accepting);

        using var replacement = new TcpListener(IPAddress.Any, port);
        replacement.Start();
    }

    [Theory]
    [InlineData("not-a-guid")]
    [InlineData(" 0123456789abcdef0123456789abcdef ")]
    public async Task RejectsInvalidOwnerBeforeListening(string owner)
    {
        var error = await Assert.ThrowsAsync<ArgumentException>(() =>
            KeycloakOwnerHeartbeat.AcceptAsync(12000, owner, TestTimeout, CancellationToken.None,
                listenerReady: () => throw new InvalidOperationException("Invalid input must be rejected before listening.")));

        Assert.Equal("expectedOwner", error.ParamName);
    }

    [Fact]
    public async Task RequiresBoundedTimeout()
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            KeycloakOwnerHeartbeat.AcceptAsync(12000, Guid.NewGuid().ToString("N"), TimeSpan.Zero, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            KeycloakOwnerHeartbeat.AcceptAsync(12000, Guid.NewGuid().ToString("N"), TimeSpan.FromDays(25), CancellationToken.None));
    }

    [Fact]
    public void RejectsANonLoopbackListenerBeforeAcceptingAnOwner()
    {
        using var listener = new TcpListener(IPAddress.Any, 0);
        listener.Start();

        var error = Assert.Throws<ArgumentException>(() =>
        {
            _ = KeycloakOwnerHeartbeat.AcceptAsync(
                listener, Guid.NewGuid().ToString("N"), TestTimeout, CancellationToken.None);
        });

        Assert.Equal("listener", error.ParamName);
        Assert.True(listener.Server.IsBound);
    }

    [Theory]
    [InlineData(1023)]
    [InlineData(1024)]
    [InlineData(65536)]
    public async Task RejectsPortsOutsideTheOwnerHeartbeatRange(int port)
    {
        var error = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            KeycloakOwnerHeartbeat.AcceptAsync(port, Guid.NewGuid().ToString("N"), TestTimeout, CancellationToken.None));

        Assert.Equal("port", error.ParamName);
    }

    [Fact]
    public async Task InitialAcceptAndPartialFrameShareOneDeadlineFromListenStart()
    {
        var owner = Guid.NewGuid().ToString("N");
        // Keep real socket timers well beyond the watchdogs. The manual clock expires the deadline.
        var timeout = TimeSpan.FromSeconds(250);
        using var listener = StartLoopbackListener(out var port);
        var clock = new ManualTimeProvider();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var prefixRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var accepting = KeycloakOwnerHeartbeat.AcceptAsync(listener, owner, timeout, CancellationToken.None,
            () => ready.TrySetResult(), clock, consumed => { if (consumed >= 1) prefixRead.TrySetResult(); });
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(1));
        clock.Advance(TimeSpan.FromSeconds(200));
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        var frame = Frame(owner);
        await client.GetStream().WriteAsync(frame.AsMemory(0, 1));
        await prefixRead.Task.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.False(listener.Server.IsBound, "The listener closes before the first heartbeat frame is complete.");
        clock.Advance(TimeSpan.FromSeconds(51));
        await client.GetStream().WriteAsync(frame.AsMemory(1));

        var completed = await Task.WhenAny(accepting, Task.Delay(TimeSpan.FromSeconds(1)));
        Assert.Same(accepting, completed);
        await Assert.ThrowsAsync<TimeoutException>(() => accepting);
    }

    [Fact]
    public async Task ExpiredInitialDeadlineStopsListenerAndDisposesPendingAccept()
    {
        using var listener = StartLoopbackListener(out var port);
        var listenerReady = false;
        var accepting = KeycloakOwnerHeartbeat.AcceptAsync(
            listener,
            Guid.NewGuid().ToString("N"),
            TimeSpan.FromMilliseconds(20),
            CancellationToken.None,
            () =>
            {
                listenerReady = true;
                Thread.Sleep(60);
            });

        var failure = await Assert.ThrowsAsync<TimeoutException>(() => accepting.WaitAsync(TimeSpan.FromSeconds(2)));

        Assert.True(listenerReady);
        Assert.Equal("The Keycloak owner connection timed out.", failure.Message);
        using var replacement = new TcpListener(IPAddress.Any, port);
        replacement.Start(1);
        using var lateClient = new TcpClient(AddressFamily.InterNetwork);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await lateClient.ConnectAsync(IPAddress.Loopback, port, deadline.Token);
        using var accepted = await replacement.AcceptTcpClientAsync(deadline.Token);
        Assert.Equal(lateClient.Client.LocalEndPoint, accepted.Client.RemoteEndPoint);
    }

    [Fact]
    public async Task ExpiredInitialDeadlineDisposesAnOwnerAlreadyQueuedForAcceptance()
    {
        var owner = Guid.NewGuid().ToString("N");
        var timeout = TimeSpan.FromSeconds(30);
        using var listener = StartLoopbackListener(out var port);
        var clock = new ManualTimeProvider();
        using var client = new TcpClient();
        var accepting = KeycloakOwnerHeartbeat.AcceptAsync(
            listener, owner, timeout, CancellationToken.None,
            () =>
            {
                client.ConnectAsync(IPAddress.Loopback, port).GetAwaiter().GetResult();
                clock.Advance(timeout);
            }, clock);

        await Assert.ThrowsAsync<TimeoutException>(() => accepting);
        Assert.Equal(0, await client.GetStream().ReadAsync(new byte[1]).AsTask().WaitAsync(TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public async Task PartialHeartbeatTimesOutAndEndsMonitoring()
    {
        var owner = Guid.NewGuid().ToString("N");
        var timeout = TimeSpan.FromSeconds(30);
        var clock = new ManualTimeProvider();
        var (heartbeat, client, _) = await ConnectOwnerAsync(owner, timeout, clock);
        await using (heartbeat)
        using (client)
        {
            var stream = client.GetStream();
            await heartbeat.AcknowledgeAsync(CancellationToken.None);
            Assert.Equal((byte)'R', await ReadAcknowledgementAsync(stream));

            const int prefixLength = 4;
            var monitoring = heartbeat.WaitForLossAsync(CancellationToken.None, consumed =>
            {
                if (consumed == prefixLength)
                    clock.ExpireNextTimer();
            });
            await stream.WriteAsync(Frame(owner).AsMemory(0, prefixLength));

            await monitoring.WaitAsync(TestTimeout);
            Assert.Equal(timeout.Ticks, clock.GetTimestamp());
            Assert.Equal(0, await stream.ReadAsync(new byte[1]).AsTask().WaitAsync(TestTimeout));
        }
    }

    [Theory]
    [InlineData("success")]
    [InlineData("failure")]
    [InlineData("cancellation")]
    public async Task AbandonedReadRetainsItsBufferUntilItSettles(string outcome)
    {
        var frame = new byte[] { 1, 2, 3, 4 };
        var read = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        var cleanup = KeycloakOwnerHeartbeat.ClearFrameAfterReadAsync(read.Task, frame);
        Assert.False(cleanup.IsCompleted);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, frame);

        // A read that lost the wait race can still write into the buffer.
        frame[3] = 5;
        switch (outcome)
        {
            case "success":
                read.SetResult(1);
                break;
            case "failure":
                read.SetException(new IOException("fixture read failure"));
                break;
            case "cancellation":
                read.SetCanceled();
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(outcome));
        }

        await cleanup;
        Assert.All(frame, value => Assert.Equal((byte)0, value));
    }

    [Fact]
    public async Task PeerEofAfterAcknowledgementEndsMonitoring()
    {
        var (heartbeat, client, _) = await ConnectOwnerAsync(Guid.NewGuid().ToString("N"), TestTimeout);
        await using (heartbeat)
        using (client)
        {
            await heartbeat.AcknowledgeAsync(CancellationToken.None);
            Assert.Equal((byte)'R', await ReadAcknowledgementAsync(client.GetStream()));
            var monitoring = heartbeat.WaitForLossAsync(CancellationToken.None);
            client.Dispose();

            await monitoring.WaitAsync(TimeSpan.FromSeconds(1));
        }
    }

    [Fact]
    public async Task PeerResetAfterAcknowledgementEndsMonitoring()
    {
        var (heartbeat, client, _) = await ConnectOwnerAsync(Guid.NewGuid().ToString("N"), TestTimeout);
        await using (heartbeat)
        using (client)
        {
            await heartbeat.AcknowledgeAsync(CancellationToken.None);
            Assert.Equal((byte)'R', await ReadAcknowledgementAsync(client.GetStream()));
            var monitoring = heartbeat.WaitForLossAsync(CancellationToken.None);

            // Close the socket before TcpClient can shut down its stream gracefully.
            // The separate EOF test covers an orderly close.
            client.Client.LingerState = new LingerOption(true, 0);
            client.Client.Close(0);

            await monitoring.WaitAsync(TimeSpan.FromSeconds(1));
        }
    }

    [Fact]
    public async Task CallerCancellationStopsMonitoringAndPropagates()
    {
        var owner = Guid.NewGuid().ToString("N");
        var (heartbeat, client, _) = await ConnectOwnerAsync(owner, TestTimeout);
        await using (heartbeat)
        using (client)
        {
            await heartbeat.AcknowledgeAsync(CancellationToken.None);
            Assert.Equal((byte)'R', await ReadAcknowledgementAsync(client.GetStream()));
            using var cancellation = new CancellationTokenSource();
            var prefixRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var monitoring = heartbeat.WaitForLossAsync(cancellation.Token,
                consumed => { if (consumed >= 1) prefixRead.TrySetResult(); });
            await client.GetStream().WriteAsync(Frame(owner).AsMemory(0, 1));
            await prefixRead.Task.WaitAsync(TimeSpan.FromSeconds(1));
            cancellation.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => monitoring);
            Assert.Equal(0, await client.GetStream().ReadAsync(new byte[1]).AsTask().WaitAsync(TimeSpan.FromSeconds(1)));
        }
    }

    [Fact]
    public async Task CancellationDuringInjectedAcknowledgementDisposesAndPropagates()
    {
        var (heartbeat, client, _) = await ConnectOwnerAsync(Guid.NewGuid().ToString("N"), TestTimeout);
        await using (heartbeat)
        using (client)
        using (var cancellation = new CancellationTokenSource())
        {
            var writeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var acknowledgement = heartbeat.AcknowledgeAsync(token =>
            {
                Assert.Equal(cancellation.Token, token);
                writeStarted.TrySetResult();
                cancellation.Cancel();
                return Task.FromCanceled(token);
            }, cancellation.Token);

            await writeStarted.Task.WaitAsync(TimeSpan.FromSeconds(1));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => acknowledgement);
            Assert.Equal(0, await client.GetStream().ReadAsync(new byte[1]).AsTask().WaitAsync(TimeSpan.FromSeconds(1)));
            await Assert.ThrowsAsync<InvalidOperationException>(() => heartbeat.WaitForLossAsync(CancellationToken.None));
        }
    }

    [Fact]
    public async Task CancellationDuringInitialAcknowledgementLeavesNoMonitoredOwner()
    {
        var (heartbeat, client, _) = await ConnectOwnerAsync(Guid.NewGuid().ToString("N"), TestTimeout);
        await using (heartbeat)
        using (client)
        {
            var cancellation = new CancellationToken(canceled: true);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => heartbeat.AcknowledgeAsync(cancellation));
            Assert.Equal(0, await client.GetStream().ReadAsync(new byte[1]).AsTask().WaitAsync(TimeSpan.FromSeconds(1)));
            await Assert.ThrowsAsync<InvalidOperationException>(() => heartbeat.WaitForLossAsync(CancellationToken.None));
        }
    }

    [Theory]
    [InlineData("timeout", "The Keycloak owner acknowledgement timed out.")]
    [InlineData("io", "The Keycloak owner acknowledgement failed.")]
    [InlineData("socket", "The Keycloak owner acknowledgement failed.")]
    [InlineData("disposed", "The Keycloak owner acknowledgement failed.")]
    public async Task FailedInitialAcknowledgementClosesOwnerAndReportsOnlyTheSafeDiagnostic(string kind, string expectedMessage)
    {
        var (heartbeat, client, _) = await ConnectOwnerAsync(Guid.NewGuid().ToString("N"), TestTimeout);
        await using (heartbeat)
        using (client)
        {
            using var operation = new CancellationTokenSource(TestTimeout);
            Exception injected = kind switch
            {
                "timeout" => new TimeoutException("synthetic transport details"),
                "io" => new IOException("synthetic transport details"),
                "socket" => new SocketException((int)SocketError.ConnectionReset),
                "disposed" => new ObjectDisposedException("synthetic transport details"),
                _ => throw new ArgumentOutOfRangeException(nameof(kind))
            };

            var failure = await Record.ExceptionAsync(() => heartbeat.AcknowledgeAsync(token =>
            {
                Assert.Equal(operation.Token, token);
                return Task.FromException(injected);
            }, operation.Token));

            Assert.NotNull(failure);
            Assert.Equal(kind == "timeout" ? typeof(TimeoutException) : typeof(IOException), failure.GetType());
            Assert.Equal(expectedMessage, failure.Message);
            Assert.Null(failure.InnerException);
            Assert.Equal(0, await client.GetStream().ReadAsync(new byte[1], operation.Token));
            await Assert.ThrowsAsync<InvalidOperationException>(() => heartbeat.AcknowledgeAsync(operation.Token));
            await Assert.ThrowsAsync<InvalidOperationException>(() => heartbeat.WaitForLossAsync(operation.Token));
        }
    }

    [Fact]
    public async Task UnexpectedAcknowledgementFailurePropagatesToTheOwnerScope()
    {
        var (heartbeat, client, _) = await ConnectOwnerAsync(Guid.NewGuid().ToString("N"), TestTimeout);
        using (client)
        {
            var injected = new InvalidOperationException("fixture operation failure");
            await using (heartbeat)
            {
                var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => heartbeat.AcknowledgeAsync(
                    _ => Task.FromException(injected), CancellationToken.None));
                Assert.Same(injected, failure);
            }

            Assert.Equal(0, await client.GetStream().ReadAsync(new byte[1]).AsTask().WaitAsync(TestTimeout));
        }
    }

    [Fact]
    public async Task AcceptedOwnerConnectionDoesNotReconnectOrAcceptASecondClient()
    {
        var owner = Guid.NewGuid().ToString("N");
        var (heartbeat, client, port) = await ConnectOwnerAsync(owner, TestTimeout);
        await using (heartbeat)
        using (client)
        {
            using var secondClient = new TcpClient();
            await Assert.ThrowsAnyAsync<SocketException>(
                () => secondClient.ConnectAsync(IPAddress.Loopback, port));

            await heartbeat.AcknowledgeAsync(CancellationToken.None);
            Assert.Equal((byte)'R', await ReadAcknowledgementAsync(client.GetStream()));
            client.Dispose();
            await heartbeat.WaitForLossAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task EnforcesAcknowledgementAndMonitoringStateTransitions()
    {
        var (heartbeat, client, _) = await ConnectOwnerAsync(Guid.NewGuid().ToString("N"), TestTimeout);
        await using (heartbeat)
        using (client)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => heartbeat.WaitForLossAsync(CancellationToken.None));

            await heartbeat.AcknowledgeAsync(CancellationToken.None);
            Assert.Equal((byte)'R', await ReadAcknowledgementAsync(client.GetStream()));
            await Assert.ThrowsAsync<InvalidOperationException>(() => heartbeat.AcknowledgeAsync(CancellationToken.None));

            var monitoring = heartbeat.WaitForLossAsync(CancellationToken.None);
            await Assert.ThrowsAsync<InvalidOperationException>(() => heartbeat.WaitForLossAsync(CancellationToken.None));
            client.Dispose();
            await monitoring.WaitAsync(TimeSpan.FromSeconds(1));
        }
    }

    private static async Task<(KeycloakOwnerHeartbeat Heartbeat, TcpClient Client, int Port)> ConnectOwnerAsync(
        string owner,
        TimeSpan timeout,
        TimeProvider? timeProvider = null)
    {
        using var listener = StartLoopbackListener(out var port);
        var accepting = KeycloakOwnerHeartbeat.AcceptAsync(listener, owner, timeout, CancellationToken.None,
            timeProvider: timeProvider);
        var client = new TcpClient();
        try
        {
            await client.ConnectAsync(IPAddress.Loopback, port);
            await client.GetStream().WriteAsync(Frame(owner));
            return (await accepting, client, port);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static byte[] Frame(string owner) => Encoding.ASCII.GetBytes(owner + "\n");

    private static async Task<byte> ReadAcknowledgementAsync(NetworkStream stream)
    {
        var acknowledgement = new byte[1];
        var readTask = stream.ReadAsync(acknowledgement.AsMemory()).AsTask();
        var count = await readTask.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(1, count);
        return acknowledgement[0];
    }

    private static TcpListener StartLoopbackListener(out int port)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        port = ((IPEndPoint)listener.LocalEndpoint).Port;
        return listener;
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private long _ticks;
        private int _expireNextTimer;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        internal void Advance(TimeSpan amount) => Interlocked.Add(ref _ticks, amount.Ticks);
        internal void ExpireNextTimer() => Interlocked.Exchange(ref _expireNextTimer, 1);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            // Expire the pending read only after it registers its timer, so the test needs no scheduling delay.
            if (Interlocked.Exchange(ref _expireNextTimer, 0) != 0)
            {
                Advance(dueTime);
                dueTime = TimeSpan.Zero;
            }
            return base.CreateTimer(callback, state, dueTime, period);
        }
    }
}
