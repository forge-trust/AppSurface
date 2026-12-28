using System.Runtime.InteropServices;
using CliFx.Infrastructure;
using ForgeTrust.AppSurface.Evidence.Validation;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Aspire.Tests;

[Collection("Native evidence program")]
public sealed class ValidationProcessCancellationTests
{
    [Fact]
    public async Task Termination_SuppressesEverySignalAndCancelsOnceAcrossConcurrentRequests()
    {
        var cancellation = new ValidationProcessCancellation();
        var callbackCount = 0;
        using var callback = cancellation.Token.Register(() => Interlocked.Increment(ref callbackCount));
        var signals = Enumerable.Range(0, 16).Select(_ => new PosixSignalContext(PosixSignal.SIGTERM)).ToArray();

        Parallel.ForEach(signals, cancellation.HandleTermination);

        Assert.All(signals, signal => Assert.True(signal.Cancel));
        Assert.True(cancellation.Token.IsCancellationRequested);
        Assert.Equal(1, callbackCount);
        Assert.False(await cancellation.CompleteAsync());
    }

    [Fact]
    public async Task Termination_ContainsCallbackFailuresAndStillNotifiesOtherCallbacks()
    {
        var cancellation = new ValidationProcessCancellation();
        var notified = false;
        using var observer = cancellation.Token.Register(() => notified = true);
        using var failure = cancellation.Token.Register(() => throw new InvalidOperationException());
        var signal = new PosixSignalContext(PosixSignal.SIGTERM);

        cancellation.HandleTermination(signal);
        var repeated = new PosixSignalContext(PosixSignal.SIGTERM);
        cancellation.HandleTermination(repeated);

        Assert.True(signal.Cancel);
        Assert.True(repeated.Cancel);
        Assert.True(cancellation.Token.IsCancellationRequested);
        Assert.True(notified);
        var failed = await cancellation.CompleteAsync();
        Assert.True(failed);
        using var error = new StringWriter();
        Assert.Equal(1, Program.CompletionExitCode(0, failed, error));
        Assert.Contains("Cleanup may be incomplete", error.ToString(), StringComparison.Ordinal);
        Assert.Equal(130, Program.CompletionExitCode(130, failed, TextWriter.Null));
        Assert.Equal(0, Program.CompletionExitCode(0, false, TextWriter.Null));
    }

    [Fact]
    public async Task Completion_JoinsRunningCallbacksAndSuppressesFurtherSignals()
    {
        var cancellation = new ValidationProcessCancellation();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var callback = cancellation.Token.Register(() =>
        {
            started.SetResult();
            release.Wait();
        });
        var handling = Task.Run(() => cancellation.HandleTermination(new PosixSignalContext(PosixSignal.SIGTERM)));
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var completion = cancellation.CompleteAsync();
            Assert.False(completion.IsCompleted);

            var repeated = new PosixSignalContext(PosixSignal.SIGTERM);
            cancellation.HandleTermination(repeated);
            Assert.True(repeated.Cancel);
            release.Set();

            await handling.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(await completion.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            release.Set();
            await handling.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public async Task Completion_IgnoresCancellationRequestedAfterTheCommandFinishes()
    {
        var cancellation = new ValidationProcessCancellation();
        Assert.False(await cancellation.CompleteAsync());

        var signal = new PosixSignalContext(PosixSignal.SIGTERM);
        cancellation.HandleTermination(signal);

        Assert.True(signal.Cancel);
        Assert.False(cancellation.Token.IsCancellationRequested);
    }

    [Fact]
    public async Task Termination_CancelsARunningCommandThroughItsExistingToken()
    {
        var cancellation = new ValidationProcessCancellation();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var console = new FakeInMemoryConsole();
        var root = Path.GetTempPath();
        var output = TestPathUtils.PathUnder(root, "appsurface-cancellation-" + Guid.NewGuid().ToString("N"));
        var command = Program.RunAsync(["collect-coverage", "--repository", root,
            "--dotnet", TestDotnetHost.ResolveExisting(), "--output", output], cancellation.Token, (_, token) =>
        {
            started.TrySetResult();
            return Task.Delay(Timeout.InfiniteTimeSpan, token);
        }, console);

        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var signal = new PosixSignalContext(PosixSignal.SIGTERM);
            cancellation.HandleTermination(signal);

            Assert.True(signal.Cancel);
            Assert.Equal(EvidenceValidationCliApp.CancelledExitCode, await command.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Contains("Validation cancelled", console.ReadErrorString(), StringComparison.Ordinal);
            Assert.False(Directory.Exists(output));
        }
        finally
        {
            cancellation.HandleTermination(new PosixSignalContext(PosixSignal.SIGTERM));
        }
    }
}
