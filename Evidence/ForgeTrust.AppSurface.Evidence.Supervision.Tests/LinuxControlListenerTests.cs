using System.Net;
using System.Net.Sockets;
using ForgeTrust.AppSurface.Evidence.Contracts;

namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

/// <summary>Sampled listener policy checks and unprivileged socket accept tests.</summary>
public sealed class LinuxControlListenerTests
{
    [Fact]
    public void ConnectionGenerationComparisonRejectsAnotherLiveGenerationBeforePeerExposure()
    {
        var worker = LinuxUnitName.Create(LinuxUnitRole.Worker, Id);
        LinuxControlListenerPolicy.RequireWorkerGeneration(Id, worker, LinuxProcessSamplingRole.Worker);
        Reject(() => LinuxControlListenerPolicy.RequireWorkerGeneration(Guid.NewGuid(), worker, LinuxProcessSamplingRole.Worker));
        Reject(() => LinuxControlListenerPolicy.RequireWorkerGeneration(Guid.Empty, worker, LinuxProcessSamplingRole.Worker));
        Reject(() => LinuxControlListenerPolicy.RequireWorkerGeneration(Id,
            LinuxUnitName.Create(LinuxUnitRole.Owner, Id), LinuxProcessSamplingRole.Worker));
        Reject(() => LinuxControlListenerPolicy.RequireWorkerGeneration(Id, worker, LinuxProcessSamplingRole.Owner));
        Reject(() => LinuxControlListenerPolicy.RequireWorkerGeneration(Id, null!, LinuxProcessSamplingRole.Worker));
    }

    private static readonly Guid Id = Guid.Parse("a9371394-1a0b-4351-8767-8fa7d846d5d8");
    private const uint WorkerUid = 65010;
    private const uint WorkerGid = 65011;
    private static readonly LinuxProtectedMetadata Created = new(0, 41, 91, 0, 0, 0xc1ff, 1, 0, 10, 20, 11, 21);
    private static readonly LinuxProtectedMetadata Sealed = Created with { Gid = WorkerGid, Mode = 0xc1b0 };

    [Theory]
    [InlineData(SocketError.OperationAborted, true)]
    [InlineData(SocketError.Interrupted, true)]
    [InlineData(SocketError.WouldBlock, false)]
    [InlineData(SocketError.ConnectionAborted, false)]
    public void InterruptedAcceptClassificationRecognizesOnlyTheClosedSocketErrors(SocketError error, bool expected) =>
        Assert.Equal(expected, LinuxControlListenerPolicy.IsInterruptedAccept(error));

    [Fact]
    public async Task CallerCancellationJoinsThePendingAccept()
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        using var caller = new CancellationTokenSource();
        var accept = LinuxControlListenerPolicy.AcceptSocketAsync(listener, static () => false, caller.Token);

        Assert.False(accept.IsCompleted);
        caller.Cancel();

        await Assert.ThrowsAsync<SupervisionAcceptShutdownException>(
            () => accept.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task SuccessfulAcceptReturnsTheOriginalSocket()
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var connecting = client.ConnectAsync(listener.LocalEndPoint!);

        var accepted = await LinuxControlListenerPolicy.AcceptSocketAsync(listener, static () => false, default)
            .WaitAsync(TimeSpan.FromSeconds(5));
        using (accepted)
        {
            await connecting.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(accepted.Connected);
        }
    }

    [Theory]
    [InlineData(SocketError.OperationAborted, true, true)]
    [InlineData(SocketError.Interrupted, true, true)]
    [InlineData(SocketError.Interrupted, false, false)]
    [InlineData(SocketError.ConnectionAborted, true, false)]
    public async Task SocketFailuresBecomeShutdownOnlyForAnInterruptedAcceptAfterOwnerClose(
        SocketError errorCode, bool ownerClosed, bool expectedShutdown)
    {
        var original = new SocketException((int)errorCode);
        var acceptCalls = 0;

        ValueTask<Socket> Accept(CancellationToken _)
        {
            acceptCalls++;
            return ValueTask.FromException<Socket>(original);
        }

        if (expectedShutdown)
        {
            await Assert.ThrowsAsync<SupervisionAcceptShutdownException>(() =>
                LinuxControlListenerPolicy.AcceptSocketAsync(Accept, () => ownerClosed, default));
        }
        else
        {
            var error = await Assert.ThrowsAsync<SocketException>(() =>
                LinuxControlListenerPolicy.AcceptSocketAsync(Accept, () => ownerClosed, default));
            Assert.Same(original, error);
        }

        Assert.Equal(1, acceptCalls);
    }

    [Fact]
    public async Task UnrequestedCancellationKeepsItsOriginalFailure()
    {
        var cancellation = new OperationCanceledException("accept-private");
        var observedCancellation = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            LinuxControlListenerPolicy.AcceptSocketAsync(
                _ => ValueTask.FromException<Socket>(cancellation), static () => true, default));
        Assert.Same(cancellation, observedCancellation);
    }

    [Theory]
    [InlineData(0, (int)LinuxControlFailureStage.ListenerAdmissionDrain)]
    [InlineData(1, (int)LinuxControlFailureStage.ListenerNamedSocketClose)]
    [InlineData(2, (int)LinuxControlFailureStage.ListenerParentClose)]
    public async Task DisposeAttemptsBothOwnedHandlesAfterAnIndependentFailure(int failureIndex,
        int expectedStage)
    {
        var order = new List<string>();
        var failures = new LinuxControlFailureLatch();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var namedSocket = new RecordingDisposable("named", order, failureIndex == 1);
        var parent = new RecordingDisposable("parent", order, failureIndex == 2);
        var quarantineCalls = 0;

        Task Drain()
        {
            order.Add("drain");
            return failureIndex == 0 ? Task.FromException(new IOException("drain-private")) : Task.CompletedTask;
        }

        var disposeWorker = LinuxControlListener.DrainAndCloseOwnedResourcesAsync(new ValueTask(Drain()), namedSocket, parent,
            failures, static () => false, () => quarantineCalls++, completion);
        await disposeWorker.WaitAsync(TimeSpan.FromSeconds(5));
        await RejectAsync(completion.Task);
        Assert.Equal(["drain", "named", "parent"], order);
        Assert.True(namedSocket.Disposed);
        Assert.True(parent.Disposed);
        Assert.Equal(1, quarantineCalls);
        Assert.Equal((LinuxControlFailureStage)expectedStage, Assert.IsType<LinuxControlFailure>(failures.First).Stage);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisposalWaitsForTheDrainAndBothHandlesEvenAfterMultipleFailures(bool fail)
    {
        var order = new List<string>();
        var failures = new LinuxControlFailureLatch();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Drain()
        {
            await release.Task;
            order.Add("drain");
            if (fail) throw new IOException("drain-private");
        }

        var disposal = LinuxControlListener.DrainAndCloseOwnedResourcesAsync(new ValueTask(Drain()),
            new RecordingDisposable("named", order, fail), new RecordingDisposable("parent", order, fail),
            failures, () => { order.Add("check"); return false; }, () => order.Add("quarantine"), completion);
        Assert.False(completion.Task.IsCompleted);
        Assert.Empty(order);
        Assert.Null(failures.First);
        release.SetResult();
        await disposal.WaitAsync(TimeSpan.FromSeconds(5));

        if (fail)
        {
            await RejectAsync(completion.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(["drain", "named", "parent", "check", "quarantine"], order);
            Assert.Equal(LinuxControlFailureStage.ListenerAdmissionDrain, failures.First!.Stage);
        }
        else
        {
            await completion.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(["drain", "named", "parent", "check"], order);
            Assert.Null(failures.First);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EarlierFailureRejectsAfterBothHandlesCloseEvenIfQuarantineFails(bool quarantineThrows)
    {
        var order = new List<string>();
        var failures = new LinuxControlFailureLatch();
        failures.Capture(LinuxControlFailureStage.ListenerNativeAcceptInterrupted, null,
            new SocketException((int)SocketError.Interrupted));
        var first = failures.First;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await LinuxControlListener.DrainAndCloseOwnedResourcesAsync(ValueTask.CompletedTask,
            new RecordingDisposable("named", order, false), new RecordingDisposable("parent", order, false),
            failures, () => failures.First is not null, () =>
            {
                order.Add("quarantine");
                if (quarantineThrows) throw new IOException("quarantine-private");
            }, completion).WaitAsync(TimeSpan.FromSeconds(5));
        await RejectAsync(completion.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(["named", "parent", "quarantine"], order);
        Assert.Same(first, failures.First);
    }

    [Fact]
    public async Task FatalDrainErrorStillClosesBothHandlesAndQuarantinesBeforeFaultingTheSharedTask()
    {
        var fatal = new OutOfMemoryException();
        var order = new List<string>();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await LinuxControlListener.DrainAndCloseOwnedResourcesAsync(ValueTask.FromException(fatal),
            new RecordingDisposable("named", order, true), new RecordingDisposable("parent", order, false),
            new(), static () => false, () => order.Add("quarantine"), completion).WaitAsync(TimeSpan.FromSeconds(5));
        var error = await Assert.ThrowsAsync<OutOfMemoryException>(() => completion.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Same(fatal, error);
        Assert.Equal(["named", "parent", "quarantine"], order);
    }

    [Theory]
    [InlineData(SocketError.OperationAborted, (int)LinuxControlFailureStage.ListenerNativeAcceptOperationAborted)]
    [InlineData(SocketError.Interrupted, (int)LinuxControlFailureStage.ListenerNativeAcceptInterrupted)]
    [InlineData(SocketError.ConnectionAborted, (int)LinuxControlFailureStage.ListenerNativeAcceptConnectionAborted)]
    [InlineData(SocketError.ConnectionReset, (int)LinuxControlFailureStage.ListenerNativeAcceptSocketOther)]
    public async Task ActualAcceptFailureCatchRecordsItsFiniteStageAndRejects(
        SocketError errorCode, int expectedStage)
    {
        var failures = new LinuxControlFailureLatch();
        var error = new SocketException((int)errorCode);
        var quarantineCalls = 0;

        await RejectAsync(LinuxControlListener.RunAcceptWithFailureHandlingAsync(
            () => Task.FromException<Socket>(error),
            static () => LinuxControlFailureStage.ListenerNativeAccept,
            (stage, caught) => LinuxControlListener.RecordAcceptFailure(failures, stage, caught,
                () => quarantineCalls++)));

        Assert.Equal((LinuxControlFailureStage)expectedStage, Assert.IsType<LinuxControlFailure>(failures.First).Stage);
        Assert.Equal(1, quarantineCalls);
    }

    [Fact]
    public async Task AcceptCancellationIsLatchedAndRethrownWhileOwnerShutdownPassesThrough()
    {
        var cancellationFailures = new LinuxControlFailureLatch();
        var quarantineCalls = 0;
        var cancellation = new OperationCanceledException("accept-private");

        var observedCancellation = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            LinuxControlListener.RunAcceptWithFailureHandlingAsync(
                () => Task.FromException<Socket>(cancellation),
                static () => LinuxControlFailureStage.ListenerWorkerIdentity,
                (stage, caught) => LinuxControlListener.RecordAcceptFailure(cancellationFailures, stage, caught,
                    () => quarantineCalls++)));

        Assert.Same(cancellation, observedCancellation);
        Assert.Equal(LinuxControlFailureStage.ListenerWorkerIdentity,
            Assert.IsType<LinuxControlFailure>(cancellationFailures.First).Stage);
        Assert.Equal(1, quarantineCalls);

        var shutdownFailures = new LinuxControlFailureLatch();
        var shutdown = new SupervisionAcceptShutdownException();
        var observedShutdown = await Assert.ThrowsAsync<SupervisionAcceptShutdownException>(() =>
            LinuxControlListener.RunAcceptWithFailureHandlingAsync(
                () => Task.FromException<Socket>(shutdown),
                static () => LinuxControlFailureStage.ListenerNativeAccept,
                (stage, caught) => LinuxControlListener.RecordAcceptFailure(shutdownFailures, stage, caught,
                    () => quarantineCalls++)));

        Assert.Same(shutdown, observedShutdown);
        Assert.Null(shutdownFailures.First);
        Assert.Equal(1, quarantineCalls);
    }

    [Fact]
    public async Task UnexpectedDisposalRemainsAnAcceptFailure()
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            LinuxControlListenerPolicy.AcceptSocketAsync(listener, static () => false, default));
        await Assert.ThrowsAsync<SupervisionAcceptShutdownException>(() =>
            LinuxControlListenerPolicy.AcceptSocketAsync(listener, static () => true, default));
    }

    [Fact]
    public void FreshRootSocketMayHaveAnyUmaskButCannotAlreadyCarryAnotherOwnerOrLink()
    {
        foreach (var permissions in new ushort[] { 0x000, 0x100, 0x180, 0x1b0, 0x1ff })
            LinuxControlListenerPolicy.RequireCreated(Created with { Mode = (ushort)(0xc000 | permissions) });
        foreach (var invalid in new[]
        {
            Created with { Uid = WorkerUid }, Created with { Gid = WorkerGid },
            Created with { Inode = 0 }, Created with { LinkCount = 0 }, Created with { LinkCount = 2 },
            Created with { Length = 1 }, Created with { Mode = 0x81ff }, Created with { Mode = 0xa1ff },
            Created with { Mode = 0x41ff }, Created with { Mode = 0x11ff },
            Created with { Mode = 0xc3ff }, Created with { Mode = 0xc5ff }, Created with { Mode = 0xc9ff },
        }) Reject(() => LinuxControlListenerPolicy.RequireCreated(invalid));
    }

    [Fact]
    public void SealedSocketHasExactlyRootWorker0660WithoutOtherAccessOrExecute()
    {
        LinuxControlListenerPolicy.RequireSealed(Sealed, WorkerGid);
        Assert.Equal(0x1b0, Sealed.Mode & 0x0fff);
        Assert.Equal(0, Sealed.Mode & 0x7);
        foreach (var invalid in new[]
        {
            Sealed with { Uid = WorkerUid }, Sealed with { Gid = WorkerGid + 1 },
            Sealed with { Inode = 0 }, Sealed with { LinkCount = 0 }, Sealed with { LinkCount = 2 },
            Sealed with { Length = 1 }, Sealed with { Mode = 0x81b0 }, Sealed with { Mode = 0xa1b0 },
            Sealed with { Mode = 0x41b0 }, Sealed with { Mode = 0x11b0 },
        }) Reject(() => LinuxControlListenerPolicy.RequireSealed(invalid, WorkerGid));
        Reject(() => LinuxControlListenerPolicy.RequireSealed(Sealed, 0));
        Reject(() => LinuxControlListenerPolicy.RequireSealed(Sealed, uint.MaxValue));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(11)]
    public void EveryAccessOrSpecialPermissionBitChangeRejects(int bit)
    {
        LinuxControlListenerPolicy.RequireSealed(Sealed, WorkerGid);
        var changed = Sealed with { Mode = (ushort)(Sealed.Mode ^ (1 << bit)) };
        Reject(() => LinuxControlListenerPolicy.RequireSealed(changed, WorkerGid));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public void NamedSocketRequiresSameDeviceInodeAndBothTimestamps(int field)
    {
        LinuxControlListenerPolicy.RequireSameSocket(Sealed, Sealed, WorkerGid);
        var replacement = field switch
        {
            0 => Sealed with { DeviceMajor = Sealed.DeviceMajor + 1 },
            1 => Sealed with { DeviceMinor = Sealed.DeviceMinor + 1 },
            2 => Sealed with { Inode = Sealed.Inode + 1 },
            3 => Sealed with { ChangeSeconds = Sealed.ChangeSeconds + 1 },
            4 => Sealed with { ChangeNanoseconds = Sealed.ChangeNanoseconds + 1 },
            5 => Sealed with { ModifySeconds = Sealed.ModifySeconds + 1 },
            _ => Sealed with { ModifyNanoseconds = Sealed.ModifyNanoseconds + 1 },
        };
        Reject(() => LinuxControlListenerPolicy.RequireSameSocket(replacement, Sealed, WorkerGid));
        Reject(() => LinuxControlListenerPolicy.RequireSameSocket(Sealed, replacement, WorkerGid));
        Reject(() => LinuxControlListenerPolicy.RequireSameSocket(Sealed, Created, WorkerGid));
    }

    [Fact]
    public void OnlyThisGenerationWorkerRoleAndActualAccountTupleCanBeSelected()
    {
        var worker = LinuxUnitName.Create(LinuxUnitRole.Worker, Id);
        void Select(Guid id, uint pid, uint uid, uint gid, LinuxUnitName unit, LinuxProcessSamplingRole role,
            uint selectedUid = WorkerUid, uint selectedGid = WorkerGid) =>
            LinuxControlListenerPolicy.RequireWorkerSelection(id, pid, uid, gid, unit, role, selectedUid, selectedGid);
        Select(Id, 1234, WorkerUid, WorkerGid, worker, LinuxProcessSamplingRole.Worker);
        Select(Id, int.MaxValue, WorkerUid, WorkerGid, worker, LinuxProcessSamplingRole.Worker);
        Reject(() => Select(Guid.Empty, 1234, WorkerUid, WorkerGid, worker, LinuxProcessSamplingRole.Worker));
        Reject(() => Select(Guid.NewGuid(), 1234, WorkerUid, WorkerGid, worker, LinuxProcessSamplingRole.Worker));
        foreach (var pid in new[] { 0u, (uint)int.MaxValue + 1, uint.MaxValue })
            Reject(() => Select(Id, pid, WorkerUid, WorkerGid, worker, LinuxProcessSamplingRole.Worker));
        foreach (var uid in new[] { 0u, WorkerUid + 1, uint.MaxValue })
            Reject(() => Select(Id, 1234, uid, WorkerGid, worker, LinuxProcessSamplingRole.Worker));
        foreach (var gid in new[] { 0u, WorkerGid + 1, uint.MaxValue })
            Reject(() => Select(Id, 1234, WorkerUid, gid, worker, LinuxProcessSamplingRole.Worker));
        foreach (var role in new[] { LinuxProcessSamplingRole.Owner, (LinuxProcessSamplingRole)123 })
            Reject(() => Select(Id, 1234, WorkerUid, WorkerGid, worker, role));
        Reject(() => Select(Id, 1234, WorkerUid, WorkerGid, null!, LinuxProcessSamplingRole.Worker));
        foreach (var unitRole in new[] { LinuxUnitRole.Owner, LinuxUnitRole.Producer, LinuxUnitRole.Application,
            LinuxUnitRole.AccountUtility })
            Reject(() => Select(Id, 1234, WorkerUid, WorkerGid, LinuxUnitName.Create(unitRole, Id),
                LinuxProcessSamplingRole.Worker));
        Reject(() => Select(Id, 1234, WorkerUid, WorkerGid, worker, LinuxProcessSamplingRole.Worker, 0));
        Reject(() => Select(Id, 1234, WorkerUid, WorkerGid, worker, LinuxProcessSamplingRole.Worker, uint.MaxValue));
        Reject(() => Select(Id, 1234, WorkerUid, WorkerGid, worker, LinuxProcessSamplingRole.Worker, WorkerUid, 0));
        Reject(() => Select(Id, 1234, WorkerUid, WorkerGid, worker, LinuxProcessSamplingRole.Worker, WorkerUid, uint.MaxValue));
    }

    [Fact]
    public void ClosedDiagnosticContainsNoPathPeerOrExceptionAndBoundsRemainFixed()
    {
        var error = LinuxControlListenerPolicy.Invalid();
        Assert.Equal("ASEVD402", error.Code);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain("/run/", error.Message);
        Assert.DoesNotContain("65010", error.Message);
        Assert.Equal("control.sock", LinuxControlListenerPolicy.SocketName);
        Assert.Equal(32, LinuxControlListenerPolicy.MaximumConnections);
    }

    private static void Reject(Action action)
    {
        var error = Assert.Throws<EvidenceAdmissionException>(action);
        Assert.Equal("ASEVD402", error.Code);
        Assert.Null(error.InnerException);
    }

    private static async Task RejectAsync(Task operation)
    {
        var error = await Assert.ThrowsAsync<EvidenceAdmissionException>(() => operation);
        Assert.Equal("ASEVD402", error.Code);
        Assert.Null(error.InnerException);
    }

    private sealed class RecordingDisposable(string name, List<string> order, bool throwOnDispose) : IDisposable
    {
        public bool Disposed { get; private set; }

        public void Dispose()
        {
            Disposed = true;
            order.Add(name);
            if (throwOnDispose) throw new IOException(name + "-private");
        }
    }
}
