using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using ForgeTrust.AppSurface.Evidence.Contracts;
using Microsoft.Win32.SafeHandles;

namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

/// <summary>Portable actual-pipe and counted ownership controls, with the native factory's platform rejection.</summary>
public sealed class LinuxOutputPipesTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

    [OutsideRootLinuxX64Fact]
    public void NativePipeFactoryRejectsUnsupportedOrUnprivilegedCallersWithClosedFailure() =>
        AssertInvalidNativePipe(() => LinuxOutputPipes.Create());

    [Theory]
    [InlineData(-1, 8)]
    [InlineData(7, -1)]
    [InlineData(7, 7)]
    public void NativePipeRejectsInvalidOrAliasedDescriptorNumbers(int read, int write) =>
        AssertInvalidNativePipe(() => LinuxOutputPipes.RequireDistinctDescriptors(read, write));

    [Theory]
    [InlineData(-1, 1, 1, 1)]
    [InlineData(0, -1, 1, 1)]
    [InlineData(1, 1, 1, 1)]
    [InlineData(0, 0, 1, 1)]
    [InlineData(0, 1, -1, 1)]
    [InlineData(0, 1, 1, -1)]
    [InlineData(0, 1, 0, 1)]
    [InlineData(0, 1, 1, 0)]
    public void NativePipeRequiresBothAccessModesAndCloseOnExec(int read, int write, int readFd, int writeFd) =>
        AssertInvalidNativePipe(() => LinuxOutputPipes.RequireDescriptorFlags(read, write, readFd, writeFd));

    [Theory]
    [InlineData("read type")]
    [InlineData("write type")]
    [InlineData("zero inode")]
    [InlineData("device major")]
    [InlineData("device minor")]
    [InlineData("inode mismatch")]
    [InlineData("reader uid")]
    [InlineData("reader gid")]
    [InlineData("writer uid")]
    [InlineData("writer gid")]
    public void NativePipeRequiresMatchingRootOwnedFifoFacts(string mismatch)
    {
        var reader = PipeMetadata();
        var writer = reader;
        switch (mismatch)
        {
            case "read type": reader.Mode = 0x8180; break;
            case "write type": writer.Mode = 0x8180; break;
            case "zero inode": reader.Inode = writer.Inode = 0; break;
            case "device major": writer.DeviceMajor++; break;
            case "device minor": writer.DeviceMinor++; break;
            case "inode mismatch": writer.Inode++; break;
            case "reader uid": reader.Uid = 1000; break;
            case "reader gid": reader.Gid = 1000; break;
            case "writer uid": writer.Uid = 1000; break;
            case "writer gid": writer.Gid = 1000; break;
            default: throw new ArgumentOutOfRangeException(nameof(mismatch));
        }

        AssertInvalidNativePipe(() => LinuxOutputPipes.RequirePipeIdentity(in reader, in writer));
    }

    [Fact]
    public void NativePipeAcceptsMatchingFactsWithUnrelatedStatusFlags()
    {
        var reader = PipeMetadata();
        var writer = reader;

        LinuxOutputPipes.RequireDistinctDescriptors(0, 8);
        LinuxOutputPipes.RequireDescriptorFlags(0x800, 0x801, 1, 1); // O_NONBLOCK does not change access mode.
        LinuxOutputPipes.RequirePipeIdentity(in reader, in writer);
    }

    private static EvidenceLinuxFileSystem.Statx PipeMetadata() =>
        new() { DeviceMajor = 1, DeviceMinor = 2, Inode = 17, Mode = 0x1180 };

    private static void AssertInvalidNativePipe(Action check)
    {
        var failure = Assert.Throws<SupervisionOutputPipeException>(check);
        Assert.Equal(SupervisionOutputPipeFailure.InvalidPipe, failure.Failure);
        Assert.Null(failure.InnerException);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FailedPipeAcquisitionOrOwnerConstructionClosesOnlyTheTransferredHandles(bool failSecondAcquisition)
    {
        var output = PortablePipe();
        using var outputReader = output.Read;
        using var outputWriter = output.Write;
        var error = PortablePipe();
        using var errorReader = error.Read;
        using var errorWriter = error.Write;
        using var stdoutRead = TakeOwnedHandle(outputReader);
        using var stdoutWrite = TakeOwnedHandle(outputWriter);
        using var stderrRead = TakeOwnedHandle(errorReader);
        using var stderrWrite = TakeOwnedHandle(errorWriter);

        var originalFailure = new IOException("Output pipe initialization failed.");
        var openCount = 0;
        var rejected = Assert.Throws<IOException>(() => LinuxOutputPipes.AcquireOwnedHandles<SupervisionOutputPipeOwnership>(
            () =>
            {
                if (++openCount == 1) return (stdoutRead, stdoutWrite);
                if (failSecondAcquisition) throw originalFailure;
                return (stderrRead, stderrWrite);
            },
            (firstRead, secondRead, firstWrite, secondWrite) =>
            {
                Assert.Same(stdoutRead, firstRead.SafeFileHandle);
                Assert.Same(stderrRead, secondRead.SafeFileHandle);
                Assert.Same(stdoutWrite, firstWrite);
                Assert.Same(stderrWrite, secondWrite);
                throw originalFailure;
            }));

        Assert.Same(originalFailure, rejected);
        Assert.Equal(2, openCount);
        Assert.True(stdoutRead.IsClosed);
        Assert.True(stdoutWrite.IsClosed);
        Assert.Equal(!failSecondAcquisition, stderrRead.IsClosed);
        Assert.Equal(!failSecondAcquisition, stderrWrite.IsClosed);
    }

    [Fact]
    public void PartialPairClosesBothWrappedHandlesEvenWhenTheFirstCloseFails()
    {
        var failure = new IOException();
        var read = new CountedWriteCloser(error: failure);
        var write = new CountedWriteCloser();
        Assert.Same(failure, Assert.Throws<IOException>(() => LinuxOutputPipes.ClosePartialPair(read, write, -1, -1)));
        Assert.Equal(1, read.CloseCount);
        Assert.Equal(1, write.CloseCount);
        LinuxOutputPipes.ClosePartialPair(null, null, -1, -1);
    }

    [Fact]
    public void FailedSecondReadWrappingClosesTheFirstReaderAndEveryAcquiredHandle()
    {
        var output = PortablePipe();
        using var outputReader = output.Read;
        using var outputWriter = output.Write;
        using var stdoutRead = TakeOwnedHandle(outputReader);
        using var stdoutWrite = TakeOwnedHandle(outputWriter);

        var error = PortablePipe();
        using var errorReader = error.Read;
        using var errorWriter = error.Write;
        using var stderrWrite = TakeOwnedHandle(errorWriter);
        using var invalidRead = new SafeFileHandle(new IntPtr(-1), ownsHandle: false);
        var openCount = 0;

        Assert.ThrowsAny<Exception>(() => LinuxOutputPipes.AcquireOwnedHandles<object>(
            () => ++openCount == 1 ? (stdoutRead, stdoutWrite) : (invalidRead, stderrWrite),
            (_, _, _, _) => new object()));

        Assert.Equal(2, openCount);
        Assert.True(stdoutRead.IsClosed);
        Assert.True(stdoutWrite.IsClosed);
        Assert.True(invalidRead.IsClosed);
        Assert.True(stderrWrite.IsClosed);
        Assert.False(errorReader.SafePipeHandle.IsClosed);
    }

    [Fact]
    public void AcquisitionCleanupAttemptsEveryRecoverableCloseAndSkipsAbsentResources()
    {
        var closed = new List<int>();
        var resources = new IDisposable?[]
        {
            new DisposeProbe(() => closed.Add(0)),
            null,
            new DisposeProbe(() => { closed.Add(2); throw new IOException("private-close-canary"); }),
            new DisposeProbe(() => closed.Add(3))
        };

        LinuxOutputPipes.CloseAcquiredResources(resources);

        Assert.Equal(new[] { 0, 2, 3 }, closed);
    }

    [Fact]
    public void AcquisitionCleanupDoesNotSwallowFatalCloseFailures()
    {
        var fatal = new OutOfMemoryException("private-close-canary");
        var laterCloseCount = 0;
        var resources = new IDisposable?[]
        {
            new DisposeProbe(() => throw fatal),
            new DisposeProbe(() => throw new InvalidOperationException("later fatal close")),
            new DisposeProbe(() => laterCloseCount++)
        };

        Assert.Same(fatal, Assert.Throws<OutOfMemoryException>(() =>
            LinuxOutputPipes.CloseAcquiredResources(resources)));
        Assert.Equal(1, laterCloseCount);
    }

    [Fact]
    public async Task RealAnonymousPipesObserveBothEofsOnlyAfterLocalWritersClose()
    {
        var stdout = PortablePipe();
        var stderr = PortablePipe();
        var stdoutReadHandle = stdout.Read.SafePipeHandle;
        var stdoutWriteHandle = stdout.Write.SafePipeHandle;
        var stderrReadHandle = stderr.Read.SafePipeHandle;
        var stderrWriteHandle = stderr.Write.SafePipeHandle;
        await using var owner = new SupervisionOutputPipeOwnership(stdout.Read, stderr.Read, stdout.Write, stderr.Write);
        var collection = owner.BeginCollectAsync(default, receivedByteLimit: 128 * 1024, prefixByteLimit: 4);
        Assert.Same(collection, owner.JoinAsync());
        await stdout.Write.WriteAsync(Encoding.UTF8.GetBytes("output"));
        await stderr.Write.WriteAsync(Encoding.UTF8.GetBytes("err"));
        await stdout.Write.FlushAsync();
        await stderr.Write.FlushAsync();
        Assert.False(collection.IsCompleted); // At least one writer remains open, so the two EOFs cannot exist yet.
        owner.CloseWriteCopies();
        var receipt = await collection.WaitAsync(Guard);
        Assert.True(receipt.Successful);
        Assert.Equal(9, receipt.ReceivedBytes);
        Assert.Equal(2, receipt.DiscardedBytes);
        Assert.Equal("outp", Encoding.UTF8.GetString(receipt.Stdout.Prefix.AsSpan()));
        Assert.Equal("err", Encoding.UTF8.GetString(receipt.Stderr.Prefix.AsSpan()));
        Assert.True(stdoutWriteHandle.IsClosed);
        Assert.True(stderrWriteHandle.IsClosed);
        Assert.False(stdoutReadHandle.IsClosed);
        Assert.False(stderrReadHandle.IsClosed);
        await owner.DisposeAsync();
        Assert.True(stdoutReadHandle.IsClosed);
        Assert.True(stderrReadHandle.IsClosed);
    }

    [Fact]
    public async Task OneCollectionTaskIsRegisteredBeforeEitherPumpCanObserveEntry()
    {
        var stdout = new GatedReadStream();
        var stderr = new GatedReadStream();
        var writes = Writes();
        await using var owner = new SupervisionOutputPipeOwnership(stdout, stderr, writes.First, writes.Second);
        var task = owner.BeginCollectAsync(default);
        try
        {
            await Task.WhenAll(stdout.Entered.Task, stderr.Entered.Task).WaitAsync(Guard);
            Assert.Same(task, owner.JoinAsync());
            AssertClosed(() => owner.BeginCollectAsync(default));
            Assert.Equal(1, stdout.ReadCount);
            Assert.Equal(1, stderr.ReadCount);
        }
        finally
        {
            stdout.ReleaseEof();
            stderr.ReleaseEof();
            await task.WaitAsync(Guard);
        }
    }

    [Fact]
    public async Task CancellationIgnoringReadKeepsCollectionAndDisposalOwnedUntilActualJoin()
    {
        var stdout = new GatedReadStream();
        var stderr = new GatedReadStream();
        var writes = Writes();
        using var stop = new CancellationTokenSource();
        var owner = new SupervisionOutputPipeOwnership(stdout, stderr, writes.First, writes.Second);
        var task = owner.BeginCollectAsync(stop.Token);
        Task? dispose = null;
        try
        {
            await Task.WhenAll(stdout.Entered.Task, stderr.Entered.Task).WaitAsync(Guard);
            stop.Cancel();
            dispose = owner.DisposeAsync().AsTask();
            Assert.Same(dispose, owner.DisposeAsync().AsTask());
            Assert.False(task.IsCompleted);
            Assert.False(dispose.IsCompleted);
            Assert.Equal(0, stdout.DisposeCount);
            Assert.Equal(0, stderr.DisposeCount);
            stdout.ReleaseEof();
            await stdout.Returned.Task.WaitAsync(Guard);
            Assert.False(dispose.IsCompleted);
            Assert.Equal(0, stdout.DisposeCount); // The other original pump is still alive.
        }
        finally
        {
            stdout.ReleaseEof();
            stderr.ReleaseEof();
            await task.WaitAsync(Guard);
            await (dispose ?? owner.DisposeAsync().AsTask()).WaitAsync(Guard);
        }
        var receipt = await task;
        Assert.False(receipt.Successful);
        Assert.Equal(SupervisionOutputFailure.Cancelled, receipt.Failure);
        Assert.Equal(1, stdout.DisposeCount);
        Assert.Equal(1, stderr.DisposeCount);
    }

    [Fact]
    public async Task WriteCloseFailureAttemptsBothAndStillJoinsBeforeReadClosure()
    {
        var stdout = new GatedReadStream();
        var stderr = new GatedReadStream();
        var first = new CountedWriteCloser(fail: true);
        var second = new CountedWriteCloser();
        var owner = new SupervisionOutputPipeOwnership(stdout, stderr, first, second);
        var task = owner.BeginCollectAsync(default);
        Task? disposal = null;
        try
        {
            await Task.WhenAll(stdout.Entered.Task, stderr.Entered.Task).WaitAsync(Guard);
            var error = Assert.Throws<SupervisionOutputPipeException>(() => owner.CloseWriteCopies());
            Assert.Equal(SupervisionOutputPipeFailure.CloseFailed, error.Failure);
            Assert.Equal(1, first.CloseCount);
            Assert.Equal(1, second.CloseCount);
            AssertClosed(() => owner.CloseWriteCopies());
            disposal = owner.DisposeAsync().AsTask();
            Assert.False(disposal.IsCompleted);
            Assert.Equal(0, stdout.DisposeCount);
            Assert.Equal(0, stderr.DisposeCount);
        }
        finally
        {
            stdout.ReleaseEof();
            stderr.ReleaseEof();
            await task.WaitAsync(Guard);
            var error = await Assert.ThrowsAsync<SupervisionOutputPipeException>(async () =>
                await (disposal ?? owner.DisposeAsync().AsTask()).WaitAsync(Guard));
            Assert.Equal(SupervisionOutputPipeFailure.CloseFailed, error.Failure);
        }
        Assert.Equal(1, stdout.DisposeCount);
        Assert.Equal(1, stderr.DisposeCount);
        Assert.Equal(1, first.CloseCount);
        Assert.Equal(1, second.CloseCount);
        await Assert.ThrowsAsync<SupervisionOutputPipeException>(() => owner.DisposeAsync().AsTask());
    }

    [Fact]
    public async Task ReadCloseFailureCannotTurnConcurrentDisposalIntoSuccess()
    {
        var stdout = new CloseBarrierStream(fail: true);
        var stderr = new GatedReadStream();
        var writes = Writes();
        var owner = new SupervisionOutputPipeOwnership(stdout, stderr, writes.First, writes.Second);
        var collection = owner.BeginCollectAsync(default);
        Task? dispose = null;
        try
        {
            await Task.WhenAll(stdout.Entered.Task, stderr.Entered.Task).WaitAsync(Guard);
            stdout.ReleaseEof();
            stderr.ReleaseEof();
            Assert.True((await collection.WaitAsync(Guard)).Successful);
            dispose = owner.DisposeAsync().AsTask();
            await stdout.CloseEntered.Task.WaitAsync(Guard);
            var concurrent = owner.DisposeAsync().AsTask();
            Assert.Same(dispose, concurrent);
            Assert.False(concurrent.IsCompleted);
            Assert.Equal(0, stderr.DisposeCount);
            AssertClosed(() => owner.BeginCollectAsync(default));
        }
        finally
        {
            stdout.ReleaseEof();
            stderr.ReleaseEof();
            stdout.ReleaseClose();
            var error = await Assert.ThrowsAsync<SupervisionOutputPipeException>(async () =>
                await (dispose ?? owner.DisposeAsync().AsTask()).WaitAsync(Guard));
            Assert.Equal(SupervisionOutputPipeFailure.CloseFailed, error.Failure);
        }
        Assert.Equal(1, stdout.DisposeCount);
        Assert.Equal(1, stderr.DisposeCount);
        var repeated = await Assert.ThrowsAsync<SupervisionOutputPipeException>(() => owner.DisposeAsync().AsTask());
        Assert.Equal(SupervisionOutputPipeFailure.CloseFailed, repeated.Failure);
        Assert.DoesNotContain("private-canary", repeated.ToString());
    }

    [Fact]
    public async Task ReadFailureRetainsNegativeReceiptAndDisposalStillClosesEveryLocalResource()
    {
        var stdout = new GatedReadStream(failRead: true);
        var stderr = new GatedReadStream();
        var writes = Writes();
        var owner = new SupervisionOutputPipeOwnership(stdout, stderr, writes.First, writes.Second);
        var task = owner.BeginCollectAsync(default);
        try
        {
            await Task.WhenAll(stdout.Entered.Task, stderr.Entered.Task).WaitAsync(Guard);
            stdout.ReleaseEof();
            await stdout.Returned.Task.WaitAsync(Guard);
            Assert.False(task.IsCompleted);
        }
        finally
        {
            stdout.ReleaseEof();
            stderr.ReleaseEof();
            await task.WaitAsync(Guard);
            await owner.DisposeAsync();
        }
        var receipt = await task;
        Assert.False(receipt.Successful);
        Assert.False(receipt.Stdout.EndOfStream);
        Assert.Equal(SupervisionOutputFailure.ReadFailed, receipt.Failure);
        Assert.Equal(1, stdout.DisposeCount);
        Assert.Equal(1, stderr.DisposeCount);
        Assert.Equal(1, writes.First.CloseCount);
        Assert.Equal(1, writes.Second.CloseCount);
    }

    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(false, false, true, false)]
    [InlineData(false, false, false, true)]
    public async Task WorkerFinalizerJoinsTheMonitorThenReportsOriginalReceiptBeforeClosingReads(
        bool failRead, bool failWriterClose, bool failReaderClose, bool failMonitor)
    {
        var stdout = new CloseBarrierStream(fail: failReaderClose);
        var stderr = new GatedReadStream(failRead: failRead);
        var first = new CountedWriteCloser(fail: failWriterClose);
        var second = new CountedWriteCloser();
        var owner = new SupervisionOutputPipeOwnership(stdout, stderr, first, second);
        var collection = owner.BeginCollectAsync(default);
        var observations = new List<SupervisionOutputReceipt>();
        var monitor = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var monitorJoined = false;
        var finalization = LinuxWorkerProcess.JoinMonitorAndCloseOutputAsync(monitor.Task, () =>
        {
            monitorJoined = monitor.Task.IsCompleted;
            return owner.FinalizeWorkerOutputAsync(observations.Add);
        });
        try
        {
            await Task.WhenAll(stdout.Entered.Task, stderr.Entered.Task).WaitAsync(Guard);
            Assert.False(finalization.IsCompleted);

            stdout.ReleaseEof();
            stderr.ReleaseEof();
            var collected = await collection.WaitAsync(Guard);
            Assert.Empty(observations);
            Assert.False(stdout.CloseEntered.Task.IsCompleted);
            Assert.False(monitorJoined);

            if (failMonitor) monitor.SetException(new IOException("original monitor failed"));
            else monitor.SetResult();
            await stdout.CloseEntered.Task.WaitAsync(Guard);

            Assert.False(finalization.IsCompleted);
            Assert.True(monitorJoined);
            Assert.Same(collected, Assert.Single(observations));
            Assert.Equal(failRead ? SupervisionOutputFailure.ReadFailed : SupervisionOutputFailure.None, collected.Failure);
            Assert.Equal(0, stdout.DisposeCount);
            Assert.Equal(0, stderr.DisposeCount);
        }
        finally
        {
            stdout.ReleaseEof();
            stderr.ReleaseEof();
            monitor.TrySetResult();
            stdout.ReleaseClose();
            await finalization.WaitAsync(Guard);
        }

        // A local writer close failure stays latched through disposal, even after both readers close.
        Assert.Equal((!failWriterClose && !failReaderClose, failRead || failWriterClose || failReaderClose || failMonitor),
            await finalization.WaitAsync(Guard));
        Assert.Equal(1, stdout.DisposeCount);
        Assert.Equal(1, stderr.DisposeCount);
        Assert.Equal(1, first.CloseCount);
        Assert.Equal(1, second.CloseCount);
    }

    [Fact]
    public async Task WorkerFinalizerWithoutCollectionStillClosesResourcesAndReportsFailure()
    {
        var stdout = new GatedReadStream();
        var stderr = new GatedReadStream();
        var writes = Writes();
        var owner = new SupervisionOutputPipeOwnership(stdout, stderr, writes.First, writes.Second);
        var observationCount = 0;

        var result = await LinuxWorkerProcess.JoinMonitorAndCloseOutputAsync(null,
            () => owner.FinalizeWorkerOutputAsync(_ => observationCount++)).WaitAsync(Guard);

        Assert.Equal((true, true), result);
        Assert.Equal(0, observationCount);
        Assert.Equal(0, stdout.ReadCount);
        Assert.Equal(0, stderr.ReadCount);
        Assert.Equal(1, stdout.DisposeCount);
        Assert.Equal(1, stderr.DisposeCount);
        Assert.Equal(1, writes.First.CloseCount);
        Assert.Equal(1, writes.Second.CloseCount);
    }

    [Fact]
    public async Task WorkerFinalizerReportsFatalCloseAsFailedSettlementAndPreservesDisposalFault()
    {
        var failure = new OutOfMemoryException("writer close");
        var first = new CountedWriteCloser(error: failure);
        var second = new CountedWriteCloser();
        var stdout = new GatedReadStream();
        var stderr = new GatedReadStream();
        stdout.ReleaseEof();
        stderr.ReleaseEof();
        var owner = new SupervisionOutputPipeOwnership(stdout, stderr, first, second);
        var collection = owner.BeginCollectAsync(default);
        var observations = new List<SupervisionOutputReceipt>();

        var finalization = LinuxWorkerProcess.JoinMonitorAndCloseOutputAsync(Task.CompletedTask,
            () => owner.FinalizeWorkerOutputAsync(observations.Add));

        Assert.Equal((false, true), await finalization.WaitAsync(Guard));
        Assert.Same(await collection.WaitAsync(Guard), Assert.Single(observations));
        Assert.Equal(1, first.CloseCount);
        Assert.Equal(1, second.CloseCount);
        Assert.Equal(1, stdout.DisposeCount);
        Assert.Equal(1, stderr.DisposeCount);
        Assert.Same(failure, await Assert.ThrowsAsync<OutOfMemoryException>(() => owner.DisposeAsync().AsTask()));
    }

    [Fact]
    public async Task LoweredSharedBudgetCountsOverflowWithoutDetachedSiblingOrRaisedLimits()
    {
        var writes = Writes();
        await using var owner = new SupervisionOutputPipeOwnership(new MemoryStream([1, 2, 3]),
            new MemoryStream(), writes.First, writes.Second);
        var receipt = await owner.BeginCollectAsync(default, receivedByteLimit: 2, prefixByteLimit: 1).WaitAsync(Guard);
        Assert.True(receipt.QuotaExceeded);
        Assert.Equal(3, receipt.ReceivedBytes);
        Assert.Equal(3, receipt.DiscardedBytes);
        Assert.Equal(SupervisionOutputFailure.QuotaExceeded, receipt.Failure);
        Assert.False(receipt.Successful);
        Assert.Same(owner.JoinAsync(), owner.JoinAsync());
    }

    [Theory]
    [InlineData(0L, 1)]
    [InlineData(-1L, 1)]
    [InlineData(16_777_217L, 1)]
    [InlineData(1L, -1)]
    [InlineData(1L, 1_048_577)]
    public async Task InvalidLimitsDoNotDispatchOrConsumeTheOnlyValidAttempt(long total, int prefix)
    {
        var stdout = new GatedReadStream();
        var stderr = new GatedReadStream();
        var writes = Writes();
        await using var owner = new SupervisionOutputPipeOwnership(stdout, stderr, writes.First, writes.Second);
        try
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => { _ = owner.BeginCollectAsync(default, total, prefix); });
            Assert.Equal(0, stdout.ReadCount);
            Assert.Equal(0, stderr.ReadCount);
            AssertClosed(() => owner.JoinAsync());
            var task = owner.BeginCollectAsync(default, 1, 0);
            stdout.ReleaseEof();
            stderr.ReleaseEof();
            Assert.True((await task.WaitAsync(Guard)).Successful);
        }
        finally
        {
            stdout.ReleaseEof();
            stderr.ReleaseEof();
        }
    }

    [Fact]
    public async Task DisposalBeforeCollectionClosesUnstartedResourcesAndPermanentlyBlocksDispatch()
    {
        var stdout = new GatedReadStream();
        var stderr = new GatedReadStream();
        var writes = Writes();
        var owner = new SupervisionOutputPipeOwnership(stdout, stderr, writes.First, writes.Second);
        owner.RequireWritesOpen();
        await owner.DisposeAsync();
        await owner.DisposeAsync();
        AssertClosed(() => owner.BeginCollectAsync(default));
        AssertClosed(() => owner.JoinAsync());
        AssertClosed(() => owner.RequireWritesOpen());
        Assert.Equal(0, stdout.ReadCount);
        Assert.Equal(0, stderr.ReadCount);
        Assert.Equal(1, stdout.DisposeCount);
        Assert.Equal(1, stderr.DisposeCount);
        Assert.Equal(1, writes.First.CloseCount);
        Assert.Equal(1, writes.Second.CloseCount);
    }

    [Fact]
    public async Task LocalWriteCloseIsIdempotentAndDoesNotCloseReadsOrRequireAnInventedStartReceipt()
    {
        var stdout = new GatedReadStream();
        var stderr = new GatedReadStream();
        var writes = Writes();
        await using var owner = new SupervisionOutputPipeOwnership(stdout, stderr, writes.First, writes.Second);
        owner.CloseWriteCopies();
        owner.CloseWriteCopies();
        AssertClosed(() => owner.RequireWritesOpen());
        Assert.Equal(0, stdout.DisposeCount);
        Assert.Equal(0, stderr.DisposeCount);
        Assert.Equal(1, writes.First.CloseCount);
        Assert.Equal(1, writes.Second.CloseCount);
    }

    [Fact]
    public void AliasedReadsOrClosersCannotConstructAnOwnedPair()
    {
        using var stream = new MemoryStream();
        using var other = new MemoryStream();
        var writes = Writes();
        AssertClosed(() => new SupervisionOutputPipeOwnership(stream, stream, writes.First, writes.Second));
        AssertClosed(() => new SupervisionOutputPipeOwnership(stream, other, writes.First, writes.First));
        AssertClosed(() => new SupervisionOutputPipeOwnership(stream, other, stream, writes.First));
        AssertClosed(() => new SupervisionOutputPipeOwnership(stream, other, writes.First, stream));
        AssertClosed(() => new SupervisionOutputPipeOwnership(stream, other, other, writes.First));
        AssertClosed(() => new SupervisionOutputPipeOwnership(stream, other, writes.First, other));
        Assert.Equal(0, writes.First.CloseCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnUnreadableEndpointCannotBeTransferred(bool unreadableStdout)
    {
        using var readable = new MemoryStream();
        var unreadable = new MemoryStream();
        unreadable.Dispose();
        var writes = Writes();
        var stdout = unreadableStdout ? unreadable : readable;
        var stderr = unreadableStdout ? readable : unreadable;

        var error = Assert.Throws<SupervisionOutputPipeException>(() =>
            new SupervisionOutputPipeOwnership(stdout, stderr, writes.First, writes.Second));

        Assert.Equal(SupervisionOutputPipeFailure.InvalidPipe, error.Failure);
        Assert.True(readable.CanRead);
        Assert.Equal(0, writes.First.CloseCount);
        Assert.Equal(0, writes.Second.CloseCount);
    }

    [Fact]
    public async Task AReaderLostBeforeCollectionProducesAStickyFailureAndStillClosesThePair()
    {
        var stdout = new MemoryStream();
        var stderr = new GatedReadStream();
        var writes = Writes();
        var owner = new SupervisionOutputPipeOwnership(stdout, stderr, writes.First, writes.Second);
        stdout.Dispose();
        stderr.ReleaseEof();

        var collection = owner.BeginCollectAsync(default);
        var collectionError = await Assert.ThrowsAsync<SupervisionOutputPipeException>(() => collection.WaitAsync(Guard));
        Assert.Equal(SupervisionOutputPipeFailure.CollectionFailed, collectionError.Failure);
        Assert.Null(collectionError.InnerException);
        Assert.Same(collection, owner.JoinAsync());

        var disposal = owner.DisposeAsync().AsTask();
        var closeError = await Assert.ThrowsAsync<SupervisionOutputPipeException>(() => disposal.WaitAsync(Guard));
        Assert.Equal(SupervisionOutputPipeFailure.CollectionFailed, closeError.Failure);
        Assert.Same(disposal, owner.DisposeAsync().AsTask());
        Assert.Equal(0, stderr.ReadCount);
        Assert.Equal(1, stderr.DisposeCount);
        Assert.Equal(1, writes.First.CloseCount);
        Assert.Equal(1, writes.Second.CloseCount);
    }

    [Fact]
    public async Task ConcurrentDisposalWaitsForAnActualWriteCloseAndRetainsItsFailure()
    {
        var first = new WriteBarrierCloser();
        var second = new CountedWriteCloser();
        var owner = new SupervisionOutputPipeOwnership(new MemoryStream(), new MemoryStream(), first, second);
        var close = Task.Run(() => Record.Exception(() => owner.CloseWriteCopies()));
        Task? disposal = null;
        try
        {
            await first.Entered.Task.WaitAsync(Guard);
            disposal = owner.DisposeAsync().AsTask();
            Assert.False(disposal.IsCompleted);
            Assert.False(close.IsCompleted);
        }
        finally
        {
            first.Release();
            try
            {
                var error = Assert.IsType<SupervisionOutputPipeException>(await close.WaitAsync(Guard));
                Assert.Equal(SupervisionOutputPipeFailure.CloseFailed, error.Failure);
                await Assert.ThrowsAsync<SupervisionOutputPipeException>(async () =>
                    await (disposal ?? owner.DisposeAsync().AsTask()).WaitAsync(Guard));
            }
            finally { first.CloseBarrier(); }
        }
        Assert.Equal(1, first.CloseCount);
        Assert.Equal(1, second.CloseCount);
    }

    [Fact]
    public async Task FatalWriterCloseStillClosesBothWritersAndPreservesTheFirstFailure()
    {
        var firstError = new OutOfMemoryException("first write close");
        var first = new CountedWriteCloser(error: firstError);
        var second = new CountedWriteCloser(error: new AccessViolationException("second write close"));
        var stdout = new GatedReadStream(disposeError: new AccessViolationException("later read close"));
        var stderr = new GatedReadStream();
        stdout.ReleaseEof();
        stderr.ReleaseEof();
        var owner = new SupervisionOutputPipeOwnership(stdout, stderr, first, second);
        var collection = owner.BeginCollectAsync(default);

        Assert.Same(firstError, Assert.Throws<OutOfMemoryException>(owner.CloseWriteCopies));
        var disposal = owner.DisposeAsync().AsTask();

        Assert.Same(firstError, await Assert.ThrowsAsync<OutOfMemoryException>(() => disposal.WaitAsync(Guard)));
        Assert.Same(disposal, owner.DisposeAsync().AsTask());
        Assert.True((await collection.WaitAsync(Guard)).Successful);
        Assert.Equal(1, first.CloseCount);
        Assert.Equal(1, second.CloseCount);
        Assert.Equal(1, stdout.DisposeCount);
        Assert.Equal(1, stderr.DisposeCount);
    }

    [Fact]
    public async Task FatalReaderCloseStillClosesBothReadersAndPreservesTheFirstFailure()
    {
        var firstError = new OutOfMemoryException("first read close");
        var first = new GatedReadStream(disposeError: firstError);
        var second = new GatedReadStream(disposeError: new AccessViolationException("second read close"));
        first.ReleaseEof();
        second.ReleaseEof();
        var writes = Writes();
        var owner = new SupervisionOutputPipeOwnership(first, second, writes.First, writes.Second);
        var collection = owner.BeginCollectAsync(default);

        var disposal = owner.DisposeAsync().AsTask();

        Assert.Same(firstError, await Assert.ThrowsAsync<OutOfMemoryException>(() => disposal.WaitAsync(Guard)));
        Assert.Same(disposal, owner.DisposeAsync().AsTask());
        Assert.True((await collection.WaitAsync(Guard)).Successful);
        Assert.Equal(1, writes.First.CloseCount);
        Assert.Equal(1, writes.Second.CloseCount);
        Assert.Equal(1, first.DisposeCount);
        Assert.Equal(1, second.DisposeCount);
    }

    [Fact]
    public async Task FatalCollectorFailureWaitsForBothPumpsAndSurvivesReaderCloseFailure()
    {
        var collectorError = new OutOfMemoryException("output collection");
        var stdout = new GatedReadStream(disposeError: new AccessViolationException("later read close"),
            readError: collectorError);
        var stderr = new GatedReadStream();
        stdout.ReleaseEof();
        var writes = Writes();
        var owner = new SupervisionOutputPipeOwnership(stdout, stderr, writes.First, writes.Second);
        var collection = owner.BeginCollectAsync(default);
        var disposal = owner.DisposeAsync().AsTask();

        try
        {
            await stdout.Returned.Task.WaitAsync(Guard);
            await stderr.Entered.Task.WaitAsync(Guard);
            Assert.False(disposal.IsCompleted);
            Assert.Equal(0, stdout.DisposeCount);
            Assert.Equal(0, stderr.DisposeCount);
        }
        finally { stderr.ReleaseEof(); }

        Assert.Same(collectorError, await Assert.ThrowsAsync<OutOfMemoryException>(() => collection.WaitAsync(Guard)));
        Assert.Same(collectorError, await Assert.ThrowsAsync<OutOfMemoryException>(() => disposal.WaitAsync(Guard)));
        Assert.Equal(1, stdout.DisposeCount);
        Assert.Equal(1, stderr.DisposeCount);
    }

    [LinuxPipeReaderFact]
    public async Task CancellationJoinsThePendingNativeReadWhileItsWriterRemainsOpen()
    {
        var pipe = PortablePipe();
        using var server = pipe.Read;
        using var writer = pipe.Write;
        using var handle = TakeOwnedHandle(server);
        await using var reader = LinuxOutputPipes.WrapOwnedRead(handle);
        using var cancellation = new CancellationTokenSource();
        var buffer = new byte[1];
        var read = reader.ReadAsync(buffer, cancellation.Token).AsTask();
        try
        {
            Assert.False(read.IsCompleted);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(Guard));
            Assert.False(handle.IsClosed);
            await writer.WriteAsync(new byte[] { 42 }).AsTask().WaitAsync(Guard);
            Assert.Equal(1, await reader.ReadAsync(buffer, 0, buffer.Length, CancellationToken.None).WaitAsync(Guard));
            Assert.Equal(42, buffer[0]);
        }
        finally
        {
            writer.Dispose();
            await ((Task)read).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Fact]
    public async Task OwnedRawPipeReadWrappingUsesHandleModeAndJoinsBothEofs()
    {
        var stdout = PortablePipe();
        using var stdoutServer = stdout.Read;
        using var stdoutWriter = stdout.Write;
        var stderr = PortablePipe();
        using var stderrServer = stderr.Read;
        using var stderrWriter = stderr.Write;
        var stdoutWriteHandle = stdoutWriter.SafePipeHandle;
        var stderrWriteHandle = stderrWriter.SafePipeHandle;
        using var stdoutHandle = TakeOwnedHandle(stdoutServer);
        using var stderrHandle = TakeOwnedHandle(stderrServer);
        using var stdoutRead = LinuxOutputPipes.WrapOwnedRead(stdoutHandle);
        using var stderrRead = LinuxOutputPipes.WrapOwnedRead(stderrHandle);
        if (!OperatingSystem.IsWindows())
        {
            // The actual Unix raw-handle wrapping path must not force an asynchronous handle flag.
            Assert.False(stdoutRead.IsAsync);
            Assert.False(stderrRead.IsAsync);
        }
        Assert.Same(stdoutHandle, stdoutRead.SafeFileHandle);
        Assert.Same(stderrHandle, stderrRead.SafeFileHandle);
        await using var owner = new SupervisionOutputPipeOwnership(stdoutRead, stderrRead,
            stdoutWriter, stderrWriter);
        var collection = owner.BeginCollectAsync(default, receivedByteLimit: 128 * 1024, prefixByteLimit: 32);
        var output = Encoding.UTF8.GetBytes("stdout-data");
        var error = Encoding.UTF8.GetBytes("stderr-data");
        try
        {
            await stdoutWriter.WriteAsync(output).AsTask().WaitAsync(Guard);
            await stderrWriter.WriteAsync(error).AsTask().WaitAsync(Guard);
            await stdoutWriter.FlushAsync().WaitAsync(Guard);
            await stderrWriter.FlushAsync().WaitAsync(Guard);
            Assert.Same(collection, owner.JoinAsync());
            Assert.False(collection.IsCompleted);
            Assert.False(stdoutHandle.IsClosed);
            Assert.False(stderrHandle.IsClosed);
        }
        finally
        {
            owner.CloseWriteCopies();
            await collection.WaitAsync(Guard);
        }
        var receipt = await owner.JoinAsync();
        Assert.True(receipt.Successful);
        Assert.True(receipt.Stdout.EndOfStream);
        Assert.True(receipt.Stderr.EndOfStream);
        Assert.Equal(output.Length + error.Length, receipt.ReceivedBytes);
        Assert.Equal(0, receipt.DiscardedBytes);
        Assert.Equal(output, receipt.Stdout.Prefix.ToArray());
        Assert.Equal(error, receipt.Stderr.Prefix.ToArray());
        Assert.True(stdoutWriteHandle.IsClosed);
        Assert.True(stderrWriteHandle.IsClosed);
        Assert.False(stdoutHandle.IsClosed);
        Assert.False(stderrHandle.IsClosed);
        await owner.DisposeAsync();
        Assert.True(stdoutHandle.IsClosed);
        Assert.True(stderrHandle.IsClosed);
    }

    /// <summary>Moves one actual fixture endpoint from its pipe handle to one owned file handle.</summary>
    /// <remarks>The original stream's handle is invalidated so it cannot close the transferred descriptor.</remarks>
    private static SafeFileHandle TakeOwnedHandle(PipeStream stream)
    {
        var original = stream.SafePipeHandle;
        var retained = false;
        try
        {
            original.DangerousAddRef(ref retained);
            var owned = new SafeFileHandle(original.DangerousGetHandle(), ownsHandle: true);
            original.SetHandleAsInvalid(); // Prevent a second owner from closing the transferred descriptor.
            return owned;
        }
        finally
        {
            if (retained) original.DangerousRelease();
        }
    }

    private static (AnonymousPipeServerStream Read, AnonymousPipeClientStream Write) PortablePipe()
    {
        var reader = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.None);
        // Same-process use shares one SafePipeHandle object, not two owners of the same raw descriptor.
        // Closing the client write handle produces EOF; the server's read handle stays open until joined.
        return (reader, new AnonymousPipeClientStream(PipeDirection.Out, reader.ClientSafePipeHandle));
    }

    private static (CountedWriteCloser First, CountedWriteCloser Second) Writes() => (new(), new());

    private static void AssertClosed(Action action)
    {
        var error = Assert.Throws<SupervisionOutputPipeException>(action);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain("private-canary", error.ToString());
    }

    private sealed class CountedWriteCloser(bool fail = false, Exception? error = null) : IDisposable
    {
        internal int CloseCount { get; private set; }
        public void Dispose()
        {
            CloseCount++;
            if (error is not null) throw error;
            if (fail) throw new IOException("private-canary");
        }
    }

    private sealed class DisposeProbe(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }

    private sealed class WriteBarrierCloser : IDisposable
    {
        private readonly ManualResetEventSlim _release = new();
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int CloseCount { get; private set; }
        internal void Release() => _release.Set();
        internal void CloseBarrier() => _release.Dispose();
        public void Dispose()
        {
            CloseCount++;
            Entered.TrySetResult();
            if (!_release.Wait(Guard)) throw new IOException("private-canary");
            throw new IOException("private-canary");
        }
    }

    private class GatedReadStream(bool failRead = false, Exception? disposeError = null, Exception? readError = null) : Stream
    {
        private readonly TaskCompletionSource _eof = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Returned { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int ReadCount { get; private set; }
        internal int DisposeCount { get; private set; }
        internal void ReleaseEof() => _eof.TrySetResult();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ReadCount++;
            Entered.TrySetResult();
            await _eof.Task.ConfigureAwait(false); // Deliberately ignores cancellation; actual pump ownership is tested.
            Returned.TrySetResult();
            if (readError is not null) throw readError;
            if (failRead) throw new IOException("private-canary");
            return 0;
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) DisposeCount++;
            base.Dispose(disposing);
            if (disposing && disposeError is not null) throw disposeError;
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class CloseBarrierStream(bool fail) : GatedReadStream
    {
        private readonly TaskCompletionSource _close = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource CloseEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void ReleaseClose() => _close.TrySetResult();
        public override async ValueTask DisposeAsync()
        {
            CloseEntered.TrySetResult();
            await _close.Task.ConfigureAwait(false);
            Dispose();
            if (fail) throw new IOException("private-canary");
        }
    }

    private sealed class LinuxPipeReaderFactAttribute : FactAttribute
    {
        public LinuxPipeReaderFactAttribute()
        {
            if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
                Skip = "The nonblocking pipe reader requires Linux x64.";
        }
    }

    private sealed class OutsideRootLinuxX64FactAttribute : FactAttribute
    {
        public OutsideRootLinuxX64FactAttribute()
        {
            if (OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture == Architecture.X64
                && GetEffectiveUid() == 0)
                Skip = "Requires a caller outside the root Linux x64 native pipe platform.";
        }

        [DllImport("libc", EntryPoint = "geteuid")]
        private static extern uint GetEffectiveUid();
    }
}
