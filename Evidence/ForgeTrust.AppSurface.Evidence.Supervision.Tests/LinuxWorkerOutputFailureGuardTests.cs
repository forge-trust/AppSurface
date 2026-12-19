using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Supervision;

namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

/// <summary>Checks the worker's non-blocking fail-closed view of its original output join task.</summary>
public sealed class LinuxWorkerOutputFailureGuardTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task PendingOriginalCollectorIsNotAwaitedAndJoinedSuccessRemainsUsable()
    {
        using var stdout = new GatedEofStream();
        using var stderr = new MemoryStream();
        var collected = new SupervisionOutputCollector().CollectAsync(stdout, stderr, default);
        Task? guard = null;
        try
        {
            await stdout.Entered.Task.WaitAsync(Guard);

            guard = Task.Run(() => LinuxWorkerProcess.RequireCollectorTaskNotFailed(collected));
            await guard.WaitAsync(Guard);
            Assert.False(collected.IsCompleted);

            stdout.Release();
            var receipt = await collected.WaitAsync(Guard);
            Assert.True(receipt.Successful);
            LinuxWorkerProcess.RequireCollectorTaskNotFailed(collected);
        }
        finally
        {
            stdout.Release();
            await collected.WaitAsync(Guard);
            if (guard is not null) await guard.WaitAsync(Guard);
        }
    }

    [Fact]
    public async Task JoinedReadFailureCannotPassTheWorkerOutputGuard()
    {
        using var stdout = new ThrowingReadStream();
        using var stderr = new MemoryStream();
        var collected = new SupervisionOutputCollector().CollectAsync(stdout, stderr, default);
        var receipt = await collected.WaitAsync(Guard);

        Assert.False(receipt.Successful);
        Assert.Equal(SupervisionOutputFailure.ReadFailed, receipt.Failure);
        var error = Assert.Throws<EvidenceAdmissionException>(() =>
            LinuxWorkerProcess.RequireCollectorTaskNotFailed(collected));
        Assert.Equal("ASEVD410", error.Code);
        Assert.Null(error.InnerException);
    }

    [Fact]
    public async Task FaultedOrCancelledJoinTaskIsRejectedWithoutLeakingItsFailure()
    {
        var faulted = Task.FromException<SupervisionOutputReceipt>(new IOException("private-output-canary"));
        var faultError = Assert.Throws<EvidenceAdmissionException>(() =>
            LinuxWorkerProcess.RequireCollectorTaskNotFailed(faulted));
        Assert.Equal("ASEVD410", faultError.Code);
        Assert.Null(faultError.InnerException);
        var original = await Assert.ThrowsAsync<IOException>(async () => await faulted);
        Assert.Equal("private-output-canary", original.Message);

        var cancellation = new CancellationToken(canceled: true);
        var cancelled = Task.FromCanceled<SupervisionOutputReceipt>(cancellation);
        var cancelError = Assert.Throws<EvidenceAdmissionException>(() =>
            LinuxWorkerProcess.RequireCollectorTaskNotFailed(cancelled));
        Assert.Equal("ASEVD410", cancelError.Code);
        Assert.Null(cancelError.InnerException);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await cancelled);
    }

    private sealed class GatedEofStream : MemoryStream
    {
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void Release() => _released.TrySetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            await _released.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return 0;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) Release();
            base.Dispose(disposing);
        }
    }

    private sealed class ThrowingReadStream : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(new IOException("private-output-canary"));
    }
}
