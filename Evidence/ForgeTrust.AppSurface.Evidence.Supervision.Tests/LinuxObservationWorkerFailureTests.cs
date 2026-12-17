using System.Collections.Immutable;
using System.Text;

namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

public sealed class LinuxObservationWorkerFailureTests
{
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
        await LinuxEmptyObservationExecution.ReportWorkerFailureAsync(marker, writer.WriteLineAsync, TimeProvider.System, budget);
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
        await LinuxEmptyObservationExecution.ReportWorkerFailureAsync(marker,
            (_, _) => { Step(); return Task.CompletedTask; }, TimeProvider.System, DiagnosticBudget());
        Assert.Equal(failAt, attempts);
    }

    [Fact]
    public async Task MarkerWriteCanRemainPendingOnlyAfterCustodyAndResourceCloses()
    {
        var operations = new List<string>();
        var marker = LinuxEmptyObservationExecution.CaptureWorkerFailureMarker(
            _ => operations.Add("identity"),
            () => { operations.Add("output"); return Receipt("ASEVDOBS:Collect:Io\n"); }, default);
        operations.Add("custody");
        operations.Add("resource-closes");
        var write = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var report = LinuxEmptyObservationExecution.ReportWorkerFailureAsync(marker,
            (_, _) => { operations.Add("write"); return write.Task; }, TimeProvider.System, DiagnosticBudget());

        try
        {
            Assert.Equal(["identity", "output", "custody", "resource-closes", "write"], operations);
            Assert.False(report.IsCompleted);
        }
        finally
        {
            write.TrySetResult();
            await report;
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
