using System.Net.Sockets;
using System.Runtime.InteropServices;
using CliFx.Infrastructure;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Observation.Qualification;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

/// <summary>Exercises worker handshake rejection through actual unprivileged Linux Unix sockets.</summary>
public sealed class EvidenceWorkerNativeHandshakeTests
{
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
            if (!OperatingSystem.IsLinux() || !Socket.OSSupportsUnixDomainSockets || GetEffectiveUid() == 0)
                Skip = "Requires an unprivileged Linux user with Unix socket support.";
        }

        [DllImport("libc", EntryPoint = "geteuid")]
        private static extern uint GetEffectiveUid();
    }
}
