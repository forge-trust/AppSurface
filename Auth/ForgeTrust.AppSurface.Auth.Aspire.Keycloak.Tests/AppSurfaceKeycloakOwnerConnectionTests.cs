using System.Net;
using System.Net.Sockets;
using System.Text;

namespace ForgeTrust.AppSurface.Auth.Aspire.Keycloak.Tests;

public sealed class AppSurfaceKeycloakOwnerConnectionTests
{
    [Theory]
    [InlineData(1023, "0123456789abcdef0123456789abcdef")]
    [InlineData(1024, "0123456789abcdef0123456789abcdef")]
    [InlineData(65536, "0123456789abcdef0123456789abcdef")]
    [InlineData(1025, "not-a-guid")]
    [InlineData(1025, " 0123456789abcdef0123456789abcdef ")]
    public async Task InvalidOwnerEndpointOrIdentityIsRejectedBeforeConnecting(int port, string owner)
    {
        var losses = 0;
        var failure = await Assert.ThrowsAsync<ArgumentException>(() =>
            AppSurfaceKeycloakOwnerConnection.ConnectAsync(port, owner, () => losses++, default,
                connect: (_, _, _) => throw new InvalidOperationException("Invalid input must be rejected before connecting.")));

        Assert.Equal("Invalid owner connection.", failure.Message);
        Assert.Equal(0, losses);
    }

    [Fact]
    public async Task OwnerRetriesARefusedConnectionAndWaitsForTheFrameAcknowledgement()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        const string owner = "0123456789AbCdEf0123456789aBcDeF";
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var losses = 0;
        var attempts = 0;

        var connecting = AppSurfaceKeycloakOwnerConnection.ConnectAsync(
            port,
            owner,
            () => Interlocked.Increment(ref losses),
            stop.Token,
            (client, endpoint, token) => ++attempts == 1
                ? ValueTask.FromException(new SocketException((int)SocketError.ConnectionRefused))
                : client.ConnectAsync(IPAddress.Loopback, endpoint, token));
        using var peer = await listener.AcceptTcpClientAsync(stop.Token);
        var stream = peer.GetStream();
        var frame = new byte[33];
        await stream.ReadExactlyAsync(frame, stop.Token);
        Assert.Equal(owner + "\n", Encoding.ASCII.GetString(frame));
        Assert.False(connecting.IsCompleted);
        await stream.WriteAsync("R"u8.ToArray(), stop.Token);
        using var connection = await connecting;

        await connection.ObserveStoppedAsync(stop.Token);

        Assert.Equal(2, attempts);
        await AssertOwnerFramesDrainToEofAsync(stream, owner, stop.Token);
        Assert.Equal(0, losses);
    }

    [Fact]
    public async Task IncompleteFirstAcknowledgementPropagatesCancellationWithoutFailure()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var accepting = listener.AcceptTcpClientAsync(stop.Token).AsTask();
        var losses = 0;
        var connecting = AppSurfaceKeycloakOwnerConnection.ConnectAsync(
            port, Guid.NewGuid().ToString("N"), () => Interlocked.Increment(ref losses), stop.Token);
        using var peer = await accepting;
        await peer.GetStream().ReadExactlyAsync(new byte[33], stop.Token);

        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connecting);
        Assert.Equal(0, losses);
        Assert.False(listener.Pending());
    }

    [Fact]
    public async Task PeerEofBeforeFirstAcknowledgementFailsWithoutFailureCallback()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var accepting = listener.AcceptTcpClientAsync(stop.Token).AsTask();
        var losses = 0;
        var connecting = AppSurfaceKeycloakOwnerConnection.ConnectAsync(
            port, Guid.NewGuid().ToString("N"), () => Interlocked.Increment(ref losses), stop.Token);
        using var peer = await accepting;
        await peer.GetStream().ReadExactlyAsync(new byte[33], stop.Token);
        peer.Dispose();

        await Assert.ThrowsAsync<EndOfStreamException>(() => connecting);
        Assert.Equal(0, losses);
        Assert.False(listener.Pending());
    }

    [Fact]
    public async Task OwnerCancellationClosesConnectionWithoutFailureOrReconnect()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var owner = Guid.NewGuid().ToString("N");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var accepting = listener.AcceptTcpClientAsync(stop.Token).AsTask();
        var losses = 0;
        var connecting = AppSurfaceKeycloakOwnerConnection.ConnectAsync(port, owner, () => Interlocked.Increment(ref losses), stop.Token);
        using var peer = await accepting;
        var frame = new byte[33];
        await peer.GetStream().ReadExactlyAsync(frame, stop.Token);
        Assert.Equal(owner + "\n", Encoding.ASCII.GetString(frame));
        await peer.GetStream().WriteAsync("R"u8.ToArray(), stop.Token);
        using var connection = await connecting;

        stop.Cancel();
        await connection.ObserveStoppedAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3));
        using var observe = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await AssertOwnerFramesDrainToEofAsync(peer.GetStream(), owner, observe.Token);
        Assert.Equal(0, losses);
        Assert.False(listener.Pending());
    }

    [Fact]
    public async Task DisposeWithoutObserveStillDisposesTheLinkedLifetimeAfterPulseStops()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var accepting = listener.AcceptTcpClientAsync(stop.Token).AsTask();
        var lifetimeDisposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connecting = AppSurfaceKeycloakOwnerConnection.ConnectAsync(
            port, Guid.NewGuid().ToString("N"), () => { }, stop.Token,
            lifetimeDisposed: () => lifetimeDisposed.TrySetResult());
        using var peer = await accepting;
        await peer.GetStream().ReadExactlyAsync(new byte[33], stop.Token);
        await peer.GetStream().WriteAsync("R"u8.ToArray(), stop.Token);
        using var connection = await connecting;

        connection.Dispose();

        await lifetimeDisposed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(listener.Pending());
    }

    [Fact]
    public async Task InvalidFirstAcknowledgementFailsWithoutReconnect()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var accepting = listener.AcceptTcpClientAsync(stop.Token).AsTask();
        var connecting = AppSurfaceKeycloakOwnerConnection.ConnectAsync(port, Guid.NewGuid().ToString("N"), () => { }, stop.Token);
        using var peer = await accepting;
        await peer.GetStream().ReadExactlyAsync(new byte[33], stop.Token);
        await peer.GetStream().WriteAsync("X"u8.ToArray(), stop.Token);

        await Assert.ThrowsAsync<IOException>(async () => await connecting);
        Assert.False(listener.Pending());
    }

    [Fact]
    public async Task PeerLossLatchesFailureAndEndsHeartbeat()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lifetimeDisposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var accepting = listener.AcceptTcpClientAsync(stop.Token).AsTask();
        var connecting = AppSurfaceKeycloakOwnerConnection.ConnectAsync(
            port, Guid.NewGuid().ToString("N"), () => failed.TrySetResult(), stop.Token,
            lifetimeDisposed: () => lifetimeDisposed.TrySetResult());
        using var peer = await accepting;
        await peer.GetStream().ReadExactlyAsync(new byte[33], stop.Token);
        await peer.GetStream().WriteAsync("R"u8.ToArray(), stop.Token);
        using var connection = await connecting;
        peer.Dispose();

        await failed.Task.WaitAsync(stop.Token);
        connection.Dispose();
        await lifetimeDisposed.Task.WaitAsync(stop.Token);
        await connection.ObserveStoppedAsync(stop.Token);
        Assert.False(listener.Pending());
    }

    [Fact]
    public async Task FailedLossCallbackStillSettlesHeartbeatAndDisposesLifetime()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failure = new InvalidOperationException("fixture loss callback failed");
        var disposed = 0;
        var connecting = AppSurfaceKeycloakOwnerConnection.ConnectAsync(
            port, Guid.NewGuid().ToString("N"), () =>
            {
                lost.TrySetResult();
                throw failure;
            }, stop.Token,
            lifetimeDisposed: () => Interlocked.Increment(ref disposed));
        using var peer = await listener.AcceptTcpClientAsync(stop.Token);
        var stream = peer.GetStream();
        await stream.ReadExactlyAsync(new byte[33], stop.Token);
        await stream.WriteAsync("R"u8.ToArray(), stop.Token);
        using var connection = await connecting;

        peer.Dispose();
        await lost.Task.WaitAsync(stop.Token);

        var observed = await Assert.ThrowsAsync<InvalidOperationException>(() => connection.ObserveStoppedAsync(stop.Token));
        Assert.Same(failure, observed);
        Assert.Equal(1, Volatile.Read(ref disposed));
        Assert.False(listener.Pending());
    }

    private static async Task AssertOwnerFramesDrainToEofAsync(NetworkStream stream, string owner, CancellationToken token)
    {
        var received = new List<byte>();
        var buffer = new byte[1];
        while (true)
        {
            var count = await stream.ReadAsync(buffer, token);
            if (count == 0) break;
            received.Add(buffer[0]);
        }

        var frame = Encoding.ASCII.GetBytes(owner + "\n");
        for (var offset = 0; offset < received.Count; offset++)
            Assert.Equal(frame[offset % frame.Length], received[offset]);
    }
}
