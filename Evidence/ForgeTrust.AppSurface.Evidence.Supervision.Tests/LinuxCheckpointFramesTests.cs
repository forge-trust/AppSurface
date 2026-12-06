using System.Net;
using System.Net.Sockets;
using System.Text;

namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

public sealed class LinuxCheckpointFramesTests
{
    [Fact]
    public async Task SendWritesTheOriginalNotificationOnlyAfterThePeerCheck()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        var (ownedSocket, coordinatorSocket) = await ConnectAsync(token);
        using var owned = ownedSocket;
        using var coordinator = new NetworkStream(coordinatorSocket, ownsSocket: true);
        var notification = "N04 ADMISSION_PREPARED\n"u8.ToArray();
        var checkFailure = new InvalidOperationException();
        var rejected = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await LinuxCheckpointFrames.TrySendAsync(owned, notification, () => throw checkFailure, token));
        Assert.Same(checkFailure, rejected);

        var checks = 0;
        Assert.True(await LinuxCheckpointFrames.TrySendAsync(owned, notification, () => checks++, token));
        owned.Shutdown(SocketShutdown.Send);

        var received = new byte[notification.Length];
        await coordinator.ReadExactlyAsync(received, token);
        Assert.Equal(notification, received);
        Assert.Equal(0, await coordinator.ReadAsync(new byte[1], token));
        Assert.True(checks > 0);
    }

    [Theory]
    [InlineData("RELEASE\n!", true, 8)]
    [InlineData("UNKNOWN\n", false, 8)]
    [InlineData("RELE", false, 5)]
    public async Task ReplyRequiresAllExpectedBytesAndLeavesFollowingBytesUnread(
        string reply, bool matches, int checkedReads)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        var (ownedSocket, coordinatorSocket) = await ConnectAsync(token);
        using var owned = new NetworkStream(ownedSocket, ownsSocket: true);
        using var coordinator = new NetworkStream(coordinatorSocket, ownsSocket: true);

        var bytes = Encoding.ASCII.GetBytes(reply);
        await coordinator.WriteAsync(bytes.AsMemory(0, 2), token);
        await coordinator.WriteAsync(bytes.AsMemory(2), token);
        coordinatorSocket.Shutdown(SocketShutdown.Send);

        var checks = 0;
        var accepted = await LinuxCheckpointFrames.MatchesReplyAsync(
            ownedSocket, "RELEASE\n"u8.ToArray(), () => checks++, token);

        Assert.Equal(matches, accepted);
        Assert.Equal(checkedReads, checks);
        var following = new byte[1];
        if (matches)
        {
            await owned.ReadExactlyAsync(following, token);
            Assert.Equal((byte)'!', following[0]);
        }
        Assert.Equal(0, await owned.ReadAsync(following, token));
    }

    [Fact]
    public async Task CancellingTheOriginalTokenJoinsThePendingReplyRead()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var (ownedSocket, coordinatorSocket) = await ConnectAsync(deadline.Token);
        using var owned = ownedSocket;
        using var coordinator = coordinatorSocket;

        using var cancellation = new CancellationTokenSource();
        var pending = LinuxCheckpointFrames.MatchesReplyAsync(
            owned, "RELEASE\n"u8.ToArray(), static () => { }, cancellation.Token).AsTask();

        Assert.False(pending.IsCompleted);
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    private static async Task<(Socket Owned, Socket Coordinator)> ConnectAsync(CancellationToken token)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(1);
        var coordinator = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await coordinator.ConnectAsync(listener.LocalEndpoint, token);
            var owned = await listener.AcceptSocketAsync(token);
            return (owned, coordinator);
        }
        catch
        {
            coordinator.Dispose();
            throw;
        }
    }
}
