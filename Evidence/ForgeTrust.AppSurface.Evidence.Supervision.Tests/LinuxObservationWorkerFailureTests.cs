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
        var bytes = ImmutableArray.Create(Encoding.ASCII.GetBytes(text));
        var empty = new SupervisionOutputStreamReceipt(0, [], true, SupervisionOutputFailure.None);
        var error = empty with { ReceivedBytes = bytes.Length, Prefix = bytes };
        var output = new SupervisionOutputReceipt(empty, error, bytes.Length, 4096,
            SupervisionOutputFailure.None, false, false);

        Assert.Equal(expected, LinuxObservationWorkerFailure.Read(output));
        Assert.Null(LinuxObservationWorkerFailure.Read(output with { Stderr = error with { EndOfStream = false } }));
        Assert.Null(LinuxObservationWorkerFailure.Read(output with
        {
            ReceivedBytes = bytes.Length + 1,
            Stderr = error with { ReceivedBytes = bytes.Length + 1 },
        }));
    }
}
