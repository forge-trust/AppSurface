using System.Collections.Immutable;
using System.Text;

namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

public sealed class LinuxObservationWorkerFailureTests
{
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
        using var lifetime = new CancellationTokenSource();
        var operations = new List<string>();
        await LinuxEmptyObservationExecution.ReportWorkerFailureAsync(
            token => { Assert.Equal(lifetime.Token, token); operations.Add("identity"); },
            () => { operations.Add("output"); return Receipt(text); },
            writer.WriteLineAsync, lifetime.Token);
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
        await LinuxEmptyObservationExecution.ReportWorkerFailureAsync(_ => Step(),
            () => { Step(); return Receipt("ASEVDOBS:Collect:Io\n"); },
            (_, _) => { Step(); return Task.CompletedTask; }, default);
        Assert.Equal(failAt, attempts);
    }

    private static SupervisionOutputReceipt Receipt(string text)
    {
        var bytes = ImmutableArray.Create(Encoding.ASCII.GetBytes(text));
        var empty = new SupervisionOutputStreamReceipt(0, [], true, SupervisionOutputFailure.None);
        var error = empty with { ReceivedBytes = bytes.Length, Prefix = bytes };
        return new SupervisionOutputReceipt(empty, error, bytes.Length, 4096,
            SupervisionOutputFailure.None, false, false);
    }
}
