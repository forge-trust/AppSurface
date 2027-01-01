using System.Text;
using System.Threading.Tasks.Sources;
using ForgeTrust.AppSurface.Evidence.Supervision;

namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

/// <summary>Portable counted framing controls only; none authenticate SO_PEERCRED or construct a Linux connection.</summary>
public sealed class LinuxControlConnectionTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);
    private static readonly byte[] Ready = Encoding.UTF8.GetBytes("{\"op\":\"ready\"}\n");

#if EVIDENCE_PRIVATE_N16
    private static readonly byte[] AcceptedWork = Encoding.UTF8.GetBytes("{\"op\":\"n16-accepted-work\"}\n");

    [Fact]
    public async Task AcceptedWorkKeepsTheOriginalStreamOpenUntilTheFinalResponse()
    {
        using var stream = new ScriptedStream(AcceptedWork);
        using var framing = new SupervisionControlLineFraming(stream);
        Assert.IsType<EvidenceAcceptedWorkControlRequest>(await framing.ReadRequestAsync(default));
        await framing.WriteAcceptedAsync(default);
        Assert.Equal(0, stream.DisposeCount);
        await framing.WriteResponseAsync("{\"ok\":true}"u8.ToArray(), default);
        Assert.Equal("{\"ok\":true,\"phase\":\"accepted\"}\n{\"ok\":true}\n", Encoding.UTF8.GetString(stream.Written.ToArray()));
        Assert.Equal(1, stream.DisposeCount);
    }

    [Fact]
    public async Task AcceptedWorkCannotWriteReadyPreparation()
    {
        using var stream = new ScriptedStream(AcceptedWork);
        using var framing = new SupervisionControlLineFraming(stream);
        await framing.ReadRequestAsync(default);
        var error = await Assert.ThrowsAsync<ControlLineException>(() => framing.WritePreparationAsync(120000, default));
        Assert.Equal(ControlLineFailure.InvalidSequence, error.Failure);
        Assert.Equal(0, stream.WriteCalls);
    }

    [Fact]
    public async Task AcceptanceCannotBeSkippedReplayedOrSentForReady()
    {
        using var skipped = new SupervisionControlLineFraming(new ScriptedStream(AcceptedWork));
        await skipped.ReadRequestAsync(default);
        await Assert.ThrowsAsync<ControlLineException>(() => skipped.WriteResponseAsync("{}"u8.ToArray(), default));
        using var replayed = new SupervisionControlLineFraming(new ScriptedStream(AcceptedWork));
        await replayed.ReadRequestAsync(default);
        await replayed.WriteAcceptedAsync(default);
        await Assert.ThrowsAsync<ControlLineException>(() => replayed.WriteAcceptedAsync(default));
        using var ready = new SupervisionControlLineFraming(new ScriptedStream(Ready));
        await ready.ReadRequestAsync(default);
        await Assert.ThrowsAsync<ControlLineException>(() => ready.WriteAcceptedAsync(default));
    }
#endif

    [Fact]
    public void FramingRequiresAnOwnedStream() =>
        Assert.Throws<ArgumentNullException>("stream", () => new SupervisionControlLineFraming(null!));

    [Theory]
    [InlineData("readAsync")]
    [InlineData("writeAsync")]
    [InlineData("close")]
    public void FramingRequiresTheCompleteOwnedTransport(string missing)
    {
        var failure = Assert.Throws<ArgumentNullException>(() => new SupervisionControlLineFraming(
            missing == "readAsync" ? null! : (_, _) => ValueTask.FromResult(0),
            missing == "writeAsync" ? null! : (_, _) => ValueTask.CompletedTask,
            missing == "close" ? null! : () => { }));

        Assert.Equal(missing, failure.ParamName);
    }

    [Fact]
    public async Task ValidFrameUsesExistingCodecAndAllowsExactlyOneReply()
    {
        using var stream = new ScriptedStream(Ready);
        using var framing = new SupervisionControlLineFraming(stream);
        Assert.IsType<EvidenceReadyControlRequest>(await framing.ReadRequestAsync(default));
        await framing.WriteResponseAsync(Encoding.UTF8.GetBytes("{\"ok\":true}"), default);
        Assert.Equal("{\"ok\":true}\n", Encoding.UTF8.GetString(stream.Written.ToArray()));
        Assert.Equal(Ready.Length, stream.ReadBytes);
        Assert.Equal(1, stream.DisposeCount);
        var replay = await Assert.ThrowsAsync<ControlLineException>(() =>
            framing.WriteResponseAsync(Encoding.UTF8.GetBytes("{\"ok\":true}"), default));
        Assert.Equal(ControlLineFailure.InvalidSequence, replay.Failure);
        Assert.Equal(1, stream.WriteCalls);
        await framing.DisposeAsync();
        framing.Dispose();
        Assert.Equal(1, stream.DisposeCount);
    }

    [Fact]
    public async Task FragmentedFrameCountsEveryByteAndHandlesSplitLf()
    {
        using var stream = new ScriptedStream(Ready, readChunk: 1);
        using var framing = new SupervisionControlLineFraming(stream);
        Assert.IsType<EvidenceReadyControlRequest>(await framing.ReadRequestAsync(default));
        Assert.Equal(Ready.Length, stream.ReadBytes);
        Assert.Equal(Ready.Length, stream.ReadCalls);
    }

    [Fact]
    public async Task ExactRequestLimitIncludesWhitespaceAndLfWithoutReadingBeyondIt()
    {
        var bytes = new byte[SupervisionControlLineFraming.MaximumRequestLineBytes];
        Array.Fill(bytes, (byte)' ');
        Ready.CopyTo(bytes, bytes.Length - Ready.Length);
        using var stream = new ScriptedStream(bytes);
        using var framing = new SupervisionControlLineFraming(stream);
        Assert.IsType<EvidenceReadyControlRequest>(await framing.ReadRequestAsync(default));
        Assert.Equal(bytes.Length, stream.ReadBytes);
        Assert.True(stream.MaximumReadCapacity <= 4096);
    }

    [Fact]
    public async Task OversizeRequestRejectsAtCapWithoutScanningRemainingInput()
    {
        var bytes = Enumerable.Repeat((byte)' ', SupervisionControlLineFraming.MaximumRequestLineBytes + 7).ToArray();
        bytes[^1] = (byte)'\n';
        using var stream = new ScriptedStream(bytes);
        using var framing = new SupervisionControlLineFraming(stream);
        var error = await Assert.ThrowsAsync<ControlLineException>(() => framing.ReadRequestAsync(default));
        Assert.Equal(ControlLineFailure.InvalidFrame, error.Failure);
        Assert.Equal(SupervisionControlLineFraming.MaximumRequestLineBytes, stream.ReadBytes);
        Assert.Equal(1, stream.DisposeCount);
    }

    [Theory]
    [InlineData("")]
    [InlineData("\n")]
    [InlineData("{\"op\":\"ready\"}")]
    [InlineData("{\"op\":\"ready\"}\r\n")]
    [InlineData("{\"op\":\"ready\"}\nextra")]
    [InlineData("{\"op\":\"ready\"}\n{\"op\":\"stop\"}\n")]
    public async Task MissingEmptyCrLfAndTrailingFramesRejectBeforeDispatch(string input)
    {
        using var stream = new ScriptedStream(Encoding.UTF8.GetBytes(input));
        using var framing = new SupervisionControlLineFraming(stream);
        var error = await Assert.ThrowsAsync<ControlLineException>(() => framing.ReadRequestAsync(default));
        Assert.Equal(ControlLineFailure.InvalidFrame, error.Failure);
        Assert.Equal(0, stream.WriteCalls);
        Assert.Equal(1, stream.DisposeCount);
    }

    [Theory]
    [InlineData("{\"op\":\"private-canary\"}\n")]
    [InlineData("{\"op\":\"ready\",\"OP\":\"ready\"}\n")]
    [InlineData("[]\n")]
    public async Task InvalidCodecInputReturnsOnlyClosedFailure(string input)
    {
        using var stream = new ScriptedStream(Encoding.UTF8.GetBytes(input));
        using var framing = new SupervisionControlLineFraming(stream);
        var error = await Assert.ThrowsAsync<ControlLineException>(() => framing.ReadRequestAsync(default));
        Assert.Equal(ControlLineFailure.InvalidJson, error.Failure);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain("private-canary", error.ToString());
    }

    [Fact]
    public async Task ConcurrentRequestReplayCannotStartAnotherRead()
    {
        using var stream = new ScriptedStream(Ready, gateRead: true);
        using var framing = new SupervisionControlLineFraming(stream);
        var first = framing.ReadRequestAsync(default);
        try
        {
            await stream.Entered.Task.WaitAsync(Guard);
            var error = await Assert.ThrowsAsync<ControlLineException>(() => framing.ReadRequestAsync(default));
            Assert.Equal(ControlLineFailure.InvalidSequence, error.Failure);
            Assert.Equal(1, stream.ReadCalls);
            Assert.False(first.IsCompleted);
            stream.Release();
            await Assert.ThrowsAsync<ControlLineException>(() => first.WaitAsync(Guard));
        }
        finally
        {
            stream.Release();
            await JoinAfterCloseAsync(first);
        }
    }

    [Fact]
    public async Task ResponseBeforeRequestRejectsWithoutWriting()
    {
        using var stream = new ScriptedStream(Ready);
        using var framing = new SupervisionControlLineFraming(stream);
        var error = await Assert.ThrowsAsync<ControlLineException>(() =>
            framing.WriteResponseAsync(Encoding.UTF8.GetBytes("{\"ok\":true}"), default));
        Assert.Equal(ControlLineFailure.InvalidSequence, error.Failure);
        Assert.Equal(0, stream.WriteCalls);
        Assert.Equal(0, stream.ReadCalls);
    }

    [Fact]
    public async Task ExactReplyLimitAcceptsAndNextByteRejectsBeforeWrite()
    {
        var reply = Enumerable.Repeat((byte)' ', SupervisionControlLineFraming.MaximumResponseLineBytes - 1).ToArray();
        Encoding.UTF8.GetBytes("{\"ok\":true}").CopyTo(reply, 0);
        using var stream = new ScriptedStream(Ready);
        using var framing = new SupervisionControlLineFraming(stream);
        await framing.ReadRequestAsync(default);
        await framing.WriteResponseAsync(reply, default);
        Assert.Equal((long)SupervisionControlLineFraming.MaximumResponseLineBytes, stream.Written.Length);
        Assert.Equal((byte)'\n', stream.Written.ToArray()[^1]);
        using var tooLargeStream = new ScriptedStream(Ready);
        using var tooLarge = new SupervisionControlLineFraming(tooLargeStream);
        await tooLarge.ReadRequestAsync(default);
        var tooLargeReply = new byte[reply.Length + 1];
        reply.CopyTo(tooLargeReply, 0);
        tooLargeReply[^1] = (byte)' ';
        await Assert.ThrowsAsync<ControlLineException>(() => tooLarge.WriteResponseAsync(tooLargeReply, default));
        Assert.Equal(0, tooLargeStream.WriteCalls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConcurrentPreparationAndFinalReplyReserveOnlyOneWriter(bool preparationFirst)
    {
        using var stream = new ScriptedStream(Ready, gateWrite: true);
        using var framing = new SupervisionControlLineFraming(stream);
        await framing.ReadRequestAsync(default);
        Task Prepare() => framing.WritePreparationAsync(120000, default);
        Task Respond() => framing.WriteResponseAsync(Encoding.UTF8.GetBytes("{\"ok\":true}"), default);
        var first = preparationFirst ? Prepare() : Respond();
        try
        {
            await stream.Entered.Task.WaitAsync(Guard);
            Assert.False(first.IsCompleted);
            var second = preparationFirst ? Respond() : Prepare();
            var failure = await Assert.ThrowsAsync<ControlLineException>(() => second.WaitAsync(Guard));
            Assert.Equal(ControlLineFailure.InvalidSequence, failure.Failure);
            Assert.Equal(1, stream.WriteCalls);
        }
        finally
        {
            stream.Release();
            await JoinAfterCloseAsync(first);
        }
        Assert.Equal(1, stream.WriteCalls);
    }

    [Theory]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("private-canary")]
    [InlineData("{\"ok\":true}\n")]
    public async Task InvalidReplyNeverWritesSuppliedBytes(string json)
    {
        using var stream = new ScriptedStream(Ready);
        using var framing = new SupervisionControlLineFraming(stream);
        await framing.ReadRequestAsync(default);
        var error = await Assert.ThrowsAsync<ControlLineException>(() =>
            framing.WriteResponseAsync(Encoding.UTF8.GetBytes(json), default));
        Assert.DoesNotContain("private-canary", error.ToString());
        Assert.Equal(0, stream.WriteCalls);
    }

    [Fact]
    public async Task CancellationDisposesButStillJoinsIgnoringRead()
    {
        using var cancellation = new CancellationTokenSource();
        using var stream = new ScriptedStream(Ready, gateRead: true);
        using var framing = new SupervisionControlLineFraming(stream);
        var read = framing.ReadRequestAsync(cancellation.Token);
        try
        {
            await stream.Entered.Task.WaitAsync(Guard);
            cancellation.Cancel();
            Assert.Equal(1, stream.DisposeCount);
            Assert.False(read.IsCompleted);
            stream.Release();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(Guard));
            Assert.Equal(1, stream.DisposeCount);
        }
        finally
        {
            stream.Release();
            await JoinAfterCancellationAsync(read, cancellation.Token);
        }
    }

    [Fact]
    public async Task CancellationDisposesButStillJoinsIgnoringWriteAndSnapshotsReply()
    {
        using var cancellation = new CancellationTokenSource();
        using var stream = new ScriptedStream(Ready, gateWrite: true);
        using var framing = new SupervisionControlLineFraming(stream);
        await framing.ReadRequestAsync(default);
        var bytes = Encoding.UTF8.GetBytes("{\"ok\":true}");
        var write = framing.WriteResponseAsync(bytes, cancellation.Token);
        try
        {
            await stream.Entered.Task.WaitAsync(Guard);
            Array.Fill(bytes, (byte)'x');
            cancellation.Cancel();
            Assert.False(write.IsCompleted);
            Assert.Equal(1, stream.DisposeCount);
            stream.Release();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => write.WaitAsync(Guard));
            Assert.Equal("{\"ok\":true}\n", Encoding.UTF8.GetString(stream.Written.ToArray()));
        }
        finally
        {
            stream.Release();
            await JoinAfterCancellationAsync(write, cancellation.Token);
        }
    }

    [Fact]
    public async Task ReadAndWriteErrorsAreSanitizedAndDoNotBecomeEofOrSuccess()
    {
        using var readStream = new ScriptedStream(Ready, failRead: true);
        using var readFraming = new SupervisionControlLineFraming(readStream);
        var readError = await Assert.ThrowsAsync<ControlLineException>(() => readFraming.ReadRequestAsync(default));
        Assert.Equal(ControlLineFailure.IoFailed, readError.Failure);
        Assert.DoesNotContain("private-io-canary", readError.ToString());
        using var writeStream = new ScriptedStream(Ready, failWrite: true);
        using var writeFraming = new SupervisionControlLineFraming(writeStream);
        await writeFraming.ReadRequestAsync(default);
        var writeError = await Assert.ThrowsAsync<ControlLineException>(() =>
            writeFraming.WriteResponseAsync(Encoding.UTF8.GetBytes("{\"ok\":true}"), default));
        Assert.Equal(ControlLineFailure.IoFailed, writeError.Failure);
        Assert.Null(writeError.InnerException);
        Assert.Equal(1, writeStream.DisposeCount);
    }

    [Fact]
    public async Task PreparationWriteErrorIsSanitizedAndClosesOwnedStream()
    {
        using var stream = new ScriptedStream(Ready, failWrite: true);
        using var framing = new SupervisionControlLineFraming(stream);
        await framing.ReadRequestAsync(default);

        var error = await Assert.ThrowsAsync<ControlLineException>(() =>
            framing.WritePreparationAsync(120000, default));

        Assert.Equal(ControlLineFailure.IoFailed, error.Failure);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain("private-io-canary", error.ToString());
        Assert.Equal(1, stream.WriteCalls);
        Assert.Equal(1, stream.DisposeCount);
    }

    [Fact]
    public async Task PreCancelledPreparationClosesWithoutWriting()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        using var stream = new ScriptedStream(Ready);
        using var framing = new SupervisionControlLineFraming(stream);
        await framing.ReadRequestAsync(default);

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            framing.WritePreparationAsync(120000, cancellation.Token));

        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.Equal(0, stream.WriteCalls);
        Assert.Equal(1, stream.DisposeCount);
    }

    [Fact]
    public async Task PreCancellationHasNoIoAndActualCloseErrorRejectsCompletedReply()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        using var stream = new ScriptedStream(Ready);
        using var framing = new SupervisionControlLineFraming(stream);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => framing.ReadRequestAsync(cancellation.Token));
        Assert.Equal(0, stream.ReadCalls);
        using var closeStream = new ScriptedStream(Ready, failClose: true);
        using var closeFraming = new SupervisionControlLineFraming(closeStream);
        await closeFraming.ReadRequestAsync(default);
        var error = await Assert.ThrowsAsync<ControlLineException>(() =>
            closeFraming.WriteResponseAsync(Encoding.UTF8.GetBytes("{\"ok\":true}"), default));
        Assert.Equal(ControlLineFailure.Closed, error.Failure);
        Assert.Equal(1, closeStream.DisposeCount);
    }

    [Fact]
    public async Task CancellationStillJoinsReadThatFaultsAfterActualDisposal()
    {
        using var cancellation = new CancellationTokenSource();
        using var stream = new ScriptedStream(Ready, gateRead: true, failRead: true);
        using var framing = new SupervisionControlLineFraming(stream);
        var read = framing.ReadRequestAsync(cancellation.Token);
        try
        {
            await stream.Entered.Task.WaitAsync(Guard);
            cancellation.Cancel();
            Assert.Equal(1, stream.DisposeCount);
            Assert.False(read.IsCompleted);
            stream.Release();
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(Guard));
            Assert.Null(error.InnerException);
            Assert.DoesNotContain("private-io-canary", error.ToString());
        }
        finally
        {
            stream.Release();
            await JoinAfterCancellationAsync(read, cancellation.Token);
        }
    }

    [Fact]
    public async Task InvalidResponseUtf8CannotReachTheOwnedWrite()
    {
        using var stream = new ScriptedStream(Ready);
        using var framing = new SupervisionControlLineFraming(stream);
        await framing.ReadRequestAsync(default);
        var error = await Assert.ThrowsAsync<ControlLineException>(() =>
            framing.WriteResponseAsync(new byte[] { (byte)'{', (byte)'"', 0xff, (byte)'"', (byte)':', (byte)'0', (byte)'}' }, default));
        Assert.Equal(ControlLineFailure.InvalidJson, error.Failure);
        Assert.Equal(0, stream.WriteCalls);
    }

    [Fact]
    public async Task ResponseAndAsyncDisposalJoinConcurrentCloseBeforeReportingItsFailure()
    {
        using var stream = new CloseBarrierStream();
        using var framing = new SupervisionControlLineFraming(stream);
        await framing.ReadRequestAsync(default);
        var closer = Task.Run(framing.Dispose);
        Task? response = null;
        Task? finalClose = null;
        try
        {
            await stream.CloseEntered.Task.WaitAsync(Guard);
            response = framing.WriteResponseAsync(Encoding.UTF8.GetBytes("{\"ok\":true}"), default);
            finalClose = framing.DisposeAsync().AsTask();
            // Both calls reached an already-started close synchronously; neither may publish its outcome yet.
            Assert.False(response.IsCompleted);
            Assert.False(finalClose.IsCompleted);
            stream.ReleaseClose();
            await closer.WaitAsync(Guard);
            var responseError = await Assert.ThrowsAsync<ControlLineException>(() => response.WaitAsync(Guard));
            var closeError = await Assert.ThrowsAsync<ControlLineException>(() => finalClose.WaitAsync(Guard));
            Assert.Equal(ControlLineFailure.Closed, responseError.Failure);
            Assert.Equal(ControlLineFailure.Closed, closeError.Failure);
            Assert.DoesNotContain("private-close-canary", responseError.ToString());
            Assert.Equal(1, stream.CloseCalls);
            Assert.False(stream.CloseTimedOut);
        }
        finally
        {
            stream.ReleaseClose();
            await closer.WaitAsync(Guard);
            await Task.WhenAll(JoinAfterCloseAsync(response), JoinAfterCloseAsync(finalClose));
        }
    }

    [Fact]
    public async Task CancelledReadJoinsBothOriginalOperationAndConcurrentClose()
    {
        using var cancellation = new CancellationTokenSource();
        using var stream = new CloseBarrierStream();
        var transportRead = new ObservedRead();
        using var framing = new SupervisionControlLineFraming(transportRead.ReadAsync,
            (_, _) => ValueTask.CompletedTask, stream.Dispose);
        var read = framing.ReadRequestAsync(cancellation.Token);
        Task? closer = null;
        try
        {
            closer = Task.Run(framing.Dispose);
            await stream.CloseEntered.Task.WaitAsync(Guard);
            cancellation.Cancel();
            Assert.False(read.IsCompleted);
            transportRead.Complete();
            // The framing continuation has returned from processing the read while close remains blocked.
            await transportRead.Resumed.Task.WaitAsync(Guard);
            Assert.False(read.IsCompleted);
            stream.ReleaseClose();
            await closer.WaitAsync(Guard);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(Guard));
            Assert.Equal(1, stream.CloseCalls);
            Assert.False(stream.CloseTimedOut);
        }
        finally
        {
            transportRead.Complete();
            stream.ReleaseClose();
            if (closer is not null) await closer.WaitAsync(Guard);
            await JoinAfterCancellationAsync(read, cancellation.Token);
        }
    }

    [Fact]
    public async Task AsyncDisposalJoinsSuccessfulActualCloseAndReplayDoesNotCloseAgain()
    {
        using var stream = new CloseBarrierStream(failClose: false);
        using var framing = new SupervisionControlLineFraming(stream);
        var closer = Task.Run(framing.Dispose);
        try
        {
            await stream.CloseEntered.Task.WaitAsync(Guard);
            var joined = framing.DisposeAsync().AsTask();
            Assert.False(joined.IsCompleted);
            stream.ReleaseClose();
            await Task.WhenAll(closer, joined).WaitAsync(Guard);
            await framing.DisposeAsync();
            framing.Dispose();
            Assert.Equal(1, stream.CloseCalls);
            Assert.False(stream.CloseTimedOut);
        }
        finally
        {
            stream.ReleaseClose();
            await closer.WaitAsync(Guard);
        }
    }

    private sealed class ObservedRead : IValueTaskSource<int>
    {
        private ManualResetValueTaskSourceCore<int> _source;
        private int _completed;
        internal TaskCompletionSource Resumed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token) => new(this, _source.Version);
        internal void Complete()
        {
            if (Interlocked.Exchange(ref _completed, 1) == 0) _source.SetResult(0);
        }
        public int GetResult(short token) => _source.GetResult(token);
        public ValueTaskSourceStatus GetStatus(short token) => _source.GetStatus(token);
        public void OnCompleted(Action<object?> continuation, object? state, short token,
            ValueTaskSourceOnCompletedFlags flags)
        {
            _source.OnCompleted(_ =>
            {
                try { continuation(state); }
                finally { Resumed.TrySetResult(); }
            }, null, token, flags);
        }
    }

    // When an assertion fails before cancellation or close, releasing the stream can also complete the I/O normally.
    private static async Task JoinAfterCancellationAsync(Task operation, CancellationToken token)
    {
        try { await operation.WaitAsync(Guard); }
        catch (OperationCanceledException error)
        {
            Assert.True(token.IsCancellationRequested);
            Assert.Equal(token, error.CancellationToken);
        }
    }

    private static async Task JoinAfterCloseAsync(Task? operation)
    {
        if (operation is null) return;
        try { await operation.WaitAsync(Guard); }
        catch (ControlLineException error) { Assert.Equal(ControlLineFailure.Closed, error.Failure); }
    }

    private sealed class CloseBarrierStream(bool failClose = true) : Stream
    {
        private readonly MemoryStream _input = new(Ready, writable: false);
        private readonly ManualResetEventSlim _releaseClose = new(false);
        private int _closeCalls;
        private int _closeStarted;
        internal TaskCompletionSource CloseEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool CloseTimedOut { get; private set; }
        internal int CloseCalls => Volatile.Read(ref _closeCalls);
        internal void ReleaseClose() => _releaseClose.Set();
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(_input.Read(buffer.Span));
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Interlocked.Increment(ref _closeCalls);
                if (Interlocked.CompareExchange(ref _closeStarted, 1, 0) == 0)
                {
                    CloseEntered.TrySetResult();
                    CloseTimedOut = !_releaseClose.Wait(Guard);
                    _input.Dispose();
                    if (CloseTimedOut || failClose) throw new IOException("private-close-canary");
                }
            }
            base.Dispose(disposing);
        }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private sealed class ScriptedStream(
        byte[] input, int readChunk = 4096, bool gateRead = false, bool gateWrite = false,
        bool failRead = false, bool failWrite = false, bool failClose = false) : Stream
    {
        private readonly MemoryStream _input = new(input, writable: false);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _disposeCalls;
        private int _disposeStarted;
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal MemoryStream Written { get; } = new();
        internal int ReadBytes { get; private set; }
        internal int ReadCalls { get; private set; }
        private int _writeCalls;
        internal int WriteCalls => Volatile.Read(ref _writeCalls);
        internal int DisposeCount => Volatile.Read(ref _disposeCalls);
        internal int MaximumReadCapacity { get; private set; }
        internal void Release() => _released.TrySetResult();
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ReadCalls++;
            MaximumReadCapacity = Math.Max(MaximumReadCapacity, buffer.Length);
            if (gateRead)
            {
                Entered.TrySetResult();
                await _released.Task.ConfigureAwait(false);
            }
            if (failRead) throw new IOException("private-io-canary");
            var count = _input.Read(buffer.Span[..Math.Min(buffer.Length, readChunk)]);
            ReadBytes += count;
            return count;
        }
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _writeCalls);
            if (gateWrite)
            {
                Entered.TrySetResult();
                await _released.Task.ConfigureAwait(false);
            }
            if (failWrite) throw new IOException("private-io-canary");
            Written.Write(buffer.Span);
        }
        protected override void Dispose(bool disposing)
        {
            // Deliberately do not release a gated operation: the controls must observe that it remains owned.
            if (disposing)
            {
                Interlocked.Increment(ref _disposeCalls);
                if (Interlocked.CompareExchange(ref _disposeStarted, 1, 0) == 0 && failClose)
                    throw new IOException("private-close-canary");
            }
            base.Dispose(disposing);
        }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
