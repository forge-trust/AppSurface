using System.Collections.Immutable;
using System.Text;

namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

public sealed class LinuxObservationWorkerFailureTests
{
    [Fact]
    public void StalledCallbackRequiresTheOriginalEntryAndGraceFailureWithoutDisposal()
    {
        const string entry = "ASEVDOBS-ENTERED:N11\n";
        const string failure = "Process terminated. Owned Evidence callback or write remained active after its bounded grace.\n";
        const string disposed = "ASEVDOBS-DISPOSED:N11";

        Assert.True(Matches(entry + failure));
        Assert.False(Matches(failure));
        Assert.False(Matches("other\n" + entry + failure));
        Assert.False(Matches(entry + "Process terminated. Evidence stopping budget exhausted.\n"));
        Assert.False(Matches(entry + disposed + "\n" + failure));
        Assert.False(Matches(entry + failure + disposed));

        static bool Matches(string stderr) =>
            LinuxObservationWorkerFailure.HasStalledCallbackDiagnostic(Encoding.UTF8.GetBytes(stderr));
    }

    [Fact]
    public void MarkerRequiresACompleteNonemptyPrefixWithinTheDiagnosticLimit()
    {
        const string marker = "ASEVDOBS:Collect:Io";
        var atLimit = (marker + "\n").PadRight(2048, 'x');
        Assert.Null(LinuxObservationWorkerFailure.Read(null));
        Assert.Null(LinuxObservationWorkerFailure.Read(Receipt("")));
        Assert.Equal(marker, LinuxObservationWorkerFailure.Read(Receipt(atLimit)));
        Assert.Null(LinuxObservationWorkerFailure.Read(Receipt(atLimit + "x")));
    }

    [Theory]
    [InlineData("ASEVDOBS:Collect:Io\n", "ASEVDOBS:Collect:Io")]
    [InlineData("unrelated output\nASEVDOBS:Exit:Admission\nprivate details\n", "ASEVDOBS:Exit:Admission")]
    [InlineData("ASEVDOBS:Collect:UnknownPath\n", null)]
    [InlineData("ASEVDOBS:Collect:Io", null)]
    [InlineData("ASEVDOBS:Collect:Io\nASEVDOBS:Exit:Admission\n", null)]
    public void ReadsOnlyExactClosedMarkersFromJoinedOutput(string text, string? expected)
    {
        var output = Receipt(text);
        var error = output.Stderr;
        var length = error.Prefix.Length;
        Assert.Equal(expected, LinuxObservationWorkerFailure.Read(output));
        Assert.Null(LinuxObservationWorkerFailure.Read(output with { Stderr = error with { EndOfStream = false } }));
        Assert.Null(LinuxObservationWorkerFailure.Read(output with
        {
            ReceivedBytes = length + 1,
            Stderr = error with { ReceivedBytes = length + 1 },
        }));
    }

    [Theory]
    [InlineData("private details\nASEVDOBS:Collect:Io\n", "ASEVDOBS:Collect:Io")]
    [InlineData("ASEVDOBS:Collect:private details\n", null)]
    public async Task ReportsOnlyTheClosedMarkerAfterCheckingIdentity(string text, string? expected)
    {
        using var writer = new StringWriter();
        using var lifetime = new SupervisionTeardownDeadline(TimeProvider.System);
        lifetime.Begin(TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(30));
        var borrowed = lifetime.Token;
        var operations = new List<string>();
        var marker = LinuxEmptyObservationExecution.CaptureWorkerFailureMarker(
            token => { Assert.Equal(borrowed, token); operations.Add("identity"); },
            () => { operations.Add("output"); return Receipt(text); }, borrowed);
        var errors = new List<Exception>();
        var closer = new LinuxEmptyObservationExecution.ResourceCloser(_ => { }, errors.Add);
        var budget = closer.CloseExecutionResources(TimeProvider.System, lifetime.SampleRemaining,
            null, null, lifetime, null, null);
        Assert.Empty(errors);
        Assert.True(borrowed.IsCancellationRequested);
        await LinuxEmptyObservationExecution.ReportWorkerDiagnosticAsync(marker, writer.WriteLineAsync, TimeProvider.System, budget);
        Assert.Equal(["identity", "output"], operations);
        Assert.Equal(expected is null ? "" : expected + writer.NewLine, writer.ToString());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task ReportingStopsAtTheFirstFaultWithoutMaskingTheWorkerFailure(int failAt)
    {
        var attempts = 0;
        void Step()
        {
            if (++attempts == failAt) throw new IOException("private details");
        }
        var marker = LinuxEmptyObservationExecution.CaptureWorkerFailureMarker(_ => Step(),
            () => { Step(); return Receipt("ASEVDOBS:Collect:Io\n"); }, default);
        await LinuxEmptyObservationExecution.ReportWorkerDiagnosticAsync(marker,
            (_, _) => { Step(); return Task.CompletedTask; }, TimeProvider.System, DiagnosticBudget());
        Assert.Equal(failAt, attempts);
    }

    [Fact]
    public async Task MarkerWriteStartsOnlyAfterTheOriginalCleanupJoins()
    {
        var marker = LinuxEmptyObservationExecution.CaptureWorkerFailureMarker(
            _ => { }, () => Receipt("ASEVDOBS:Collect:Io\n"), default);
        var cleanup = new TaskCompletionSource<(long, TimeSpan)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var writeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var write = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var report = LinuxEmptyObservationExecution.ReportAfterCleanupAsync(cleanup.Task, marker,
            (_, _) => { writeStarted.TrySetResult(); return write.Task; }, TimeProvider.System).AsTask();

        try
        {
            Assert.False(writeStarted.Task.IsCompleted);
            Assert.False(report.IsCompleted);
            cleanup.TrySetResult(DiagnosticBudget());
            await writeStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(report.IsCompleted);
        }
        finally
        {
            cleanup.TrySetResult(DiagnosticBudget());
            write.TrySetResult();
            await report;
        }
    }

    [Fact]
    public async Task SynchronousDiagnosticWriteCannotBlockTheResultPastTheBudget()
    {
        var clock = new DiagnosticClock();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var report = LinuxEmptyObservationExecution.ReportWorkerDiagnosticAsync("ASEVDOBS:Collect:Io",
            (_, _) =>
            {
                entered.TrySetResult();
                release.Wait(TimeSpan.FromSeconds(5));
                return Task.CompletedTask;
            }, clock, (0, TimeSpan.FromSeconds(30))).AsTask();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            clock.Expire();
            await report.WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally { release.Set(); }
    }

    private sealed class DiagnosticClock : TimeProvider
    {
        private TimerCallback? _callback;
        private object? _state;
        public override long GetTimestamp() => 0;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _callback = callback;
            _state = state;
            return new Timer();
        }
        internal void Expire() => _callback!(_state);

        private sealed class Timer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private static (long StartedAt, TimeSpan Remaining) DiagnosticBudget() =>
        (TimeProvider.System.GetTimestamp(), TimeSpan.FromSeconds(30));

    private static SupervisionOutputReceipt Receipt(string text)
    {
        var bytes = ImmutableArray.Create(Encoding.ASCII.GetBytes(text));
        var empty = new SupervisionOutputStreamReceipt(0, [], true, SupervisionOutputFailure.None);
        var error = empty with { ReceivedBytes = bytes.Length, Prefix = bytes };
        return new SupervisionOutputReceipt(empty, error, bytes.Length, 4096,
            SupervisionOutputFailure.None, false, false);
    }
}
