using System.Net.Sockets;
using CliFx.Infrastructure;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Observation.Qualification;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

/// <summary>Exercises worker control socket ownership on Unix and handshake rejection on Linux.</summary>
public sealed class EvidenceWorkerNativeHandshakeTests
{
    [UnixSocketFact]
    public async Task CancelledConnectClosesTheTransferredSocketBeforeSend()
    {
        using var listener = new LocalListener();
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        var handle = socket.SafeHandle;
        using var caller = new CancellationTokenSource();
        caller.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            EvidenceLinuxWorkerSupervisor.OpenControlStreamAsync(socket, listener.Path,
                (_, _) => throw new InvalidOperationException("Unexpected send after cancellation."), caller.Token));

        Assert.True(handle.IsClosed);
        Assert.False(listener.Listener.Poll(0, SelectMode.SelectRead));
    }

    [UnixSocketFact]
    public async Task RejectedRequestClosesTheStreamWithoutSendingBytes()
    {
        using var listener = new LocalListener();
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        NetworkStream? connected = null;

        var rejection = await Assert.ThrowsAsync<EvidenceAdmissionException>(() =>
            EvidenceLinuxWorkerSupervisor.OpenControlStreamAsync(socket, listener.Path, (stream, token) =>
            {
                connected = stream;
                return EvidenceLinuxWorkerSupervisor.WriteControlRequestAsync(stream, 123, 456, new { op = "stop" }, token);
            }, deadline.Token));

        Assert.Equal("ASEVD402", rejection.Code);
        Assert.NotNull(connected);
        Assert.False(connected.CanWrite);
        using var peer = await listener.Listener.AcceptAsync(deadline.Token);
        Assert.Equal(0, await peer.ReceiveAsync(new byte[1].AsMemory(), SocketFlags.None, deadline.Token));
    }

    [UnixSocketFact]
    public async Task SuccessfulSendTransfersTheLiveReplyStreamToTheCaller()
    {
        using var listener = new LocalListener();
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var handle = socket.SafeHandle;
        using var stream = await EvidenceLinuxWorkerSupervisor.OpenControlStreamAsync(socket, listener.Path,
            (channel, token) => EvidenceLinuxWorkerSupervisor.WriteControlRequestAsync(channel, 123, 123, new { op = "stop" }, token),
            deadline.Token);
        using var peer = await listener.Listener.AcceptAsync(deadline.Token);
        using var server = new NetworkStream(peer, ownsSocket: false);
        var expected = "{\"op\":\"stop\"}\n"u8.ToArray();
        var received = new byte[expected.Length];
        await server.ReadExactlyAsync(received, deadline.Token);
        Assert.Equal(expected, received);
        await server.WriteAsync("{\"ok\":true}\n"u8.ToArray(), deadline.Token);
        var reply = await EvidenceLinuxWorkerSupervisor.ReadControlResponseAsync(stream, deadline.Token);
        Assert.True(reply.GetProperty("ok").GetBoolean());

        stream.Dispose();
        Assert.True(handle.IsClosed);
    }

    [LinuxUnprivilegedSocketFact]
    public async Task ConnectAsync_RejectsAnUnprivilegedPeerBeforeSendingReady()
    {
        using var socket = new LocalListener();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var rejection = await Assert.ThrowsAsync<EvidenceAdmissionException>(
            () => EvidenceLinuxWorkerSupervisor.ConnectAsync(socket.Path, deadline.Token));

        using var accepted = await socket.Listener.AcceptAsync(deadline.Token);
        var count = await accepted.ReceiveAsync(new byte[1].AsMemory(), SocketFlags.None, deadline.Token);
        Assert.Equal("ASEVD402", rejection.Code);
        Assert.DoesNotContain(socket.Path, rejection.Message, StringComparison.Ordinal);
        Assert.Equal(0, count);
    }

    [LinuxUnprivilegedSocketFact]
    public async Task ConnectAsync_PreservesCallerCancellationBeforeConnecting()
    {
        using var socket = new LocalListener();
        using var caller = new CancellationTokenSource();
        caller.Cancel();

        var cancellation = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => EvidenceLinuxWorkerSupervisor.ConnectAsync(socket.Path, caller.Token));

        Assert.True(cancellation.CancellationToken.IsCancellationRequested);
        Assert.False(socket.Listener.Poll(0, SelectMode.SelectRead));
    }

    [Fact]
    public async Task ConnectAsyncRejectsRelativeAndOversizedControlPaths()
    {
        var oversized = TestPathUtils.PathUnder(Path.GetTempPath(), new string('x', 101));
        var diagnostic = OperatingSystem.IsLinux()
            ? "ASEVD402: The protected control channel is invalid."
            : "ASEVD402: Linux worker supervision is unavailable on this platform.";
        foreach (var path in new[] { "relative.sock", oversized })
        {
            var rejection = await Assert.ThrowsAsync<EvidenceAdmissionException>(() =>
                EvidenceLinuxWorkerSupervisor.ConnectAsync(path, default));

            Assert.Equal("ASEVD402", rejection.Code);
            Assert.StartsWith(diagnostic, rejection.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(path, rejection.Message, StringComparison.Ordinal);
        }
    }

    [LinuxUnprivilegedSocketFact]
    public async Task WorkerCommandReportsCallerCancellationBeforeOpeningTheProtectedChannel()
    {
        using var socket = new LocalListener();
        using var console = new FakeInMemoryConsole();
        _ = console.RegisterCancellationHandler();
        console.RequestCancellation();

        var exit = await EvidenceProcessEntryPoint.RunAsync(["evidence", "worker", "--control", socket.Path], console)
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, exit);
        Assert.Equal("ASEVD402: Protected process execution was cancelled." + Environment.NewLine,
            console.ReadErrorString());
        Assert.Empty(console.ReadOutputString());
        Assert.False(socket.Listener.Poll(0, SelectMode.SelectRead));
    }

    [LinuxUnprivilegedSocketFact]
    public async Task Accept_ClosesTransferredSocketWhenPlatformOrPrivilegeCheckRejects()
    {
        using var socket = new LocalListener();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await client.ConnectAsync(new UnixDomainSocketEndPoint(socket.Path), deadline.Token);
        using var accepted = await socket.Listener.AcceptAsync(deadline.Token);

        var rejection = Assert.Throws<EvidenceAdmissionException>(
            () => LinuxControlConnection.Accept(accepted, owner: null!, worker: null!));

        Assert.Equal("ASEVD402", rejection.Code);
        Assert.Null(rejection.InnerException);
        Assert.Equal(0, await client.ReceiveAsync(new byte[1].AsMemory(), SocketFlags.None, deadline.Token));
    }

    private sealed class LocalListener : IDisposable
    {
        private readonly DirectoryInfo _directory;

        internal LocalListener()
        {
            var directoryPath = TestPathUtils.PathUnder("/tmp", $"asw-{Guid.NewGuid():N}");
            Directory.CreateDirectory(directoryPath);
            _directory = new(directoryPath);
            Path = TestPathUtils.PathUnder(_directory.FullName, "control.sock");
            Socket? listener = null;
            try
            {
                listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                Listener = listener;
                Listener.Bind(new UnixDomainSocketEndPoint(Path));
                Listener.Listen(1);
            }
            catch
            {
                listener?.Dispose();
                File.Delete(Path);
                _directory.Delete();
                throw;
            }
        }

        internal string Path { get; }

        internal Socket Listener { get; }

        public void Dispose()
        {
            Listener.Dispose();
            File.Delete(Path);
            _directory.Delete();
        }
    }

    private sealed class LinuxUnprivilegedSocketFactAttribute : FactAttribute
    {
        public LinuxUnprivilegedSocketFactAttribute()
        {
            if (!OperatingSystem.IsLinux() || !Socket.OSSupportsUnixDomainSockets || Environment.IsPrivilegedProcess)
                Skip = "Requires an unprivileged Linux user with Unix socket support.";
        }
    }
}
