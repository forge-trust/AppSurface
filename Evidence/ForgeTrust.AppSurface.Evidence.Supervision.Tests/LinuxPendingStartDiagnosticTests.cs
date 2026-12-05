using System.IO.Pipes;
using System.Text.Json;
using ForgeTrust.AppSurface.Evidence.Contracts;

namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

/// <summary>Tests fixed pending-start diagnostics and the lifetime of the actual write-and-wait task.</summary>
public sealed class LinuxPendingStartDiagnosticTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(5);
    private const string SelectedJob = "/org/freedesktop/systemd1/job/37";

    [Fact]
    public async Task N15FrameIsFlushedBeforeTheOriginalOperationCanJoin()
    {
        var worker = LinuxUnitName.Create(LinuxUnitRole.Worker, Guid.NewGuid());
        var frame = LinuxSystemdBackend.EncodeN15StartReply(worker, SelectedJob);
        using var reader = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.None);
        using var writer = new AnonymousPipeClientStream(PipeDirection.Out, reader.ClientSafePipeHandle);
        using var lines = new StreamReader(reader, leaveOpen: true);
        using var stage = new CancellationTokenSource();
        using var deadline = new CancellationTokenSource(Guard);
        var pending = LinuxObservationDiagnosticOutput.WriteLineAndWaitForCancellationAsync(writer, frame, stage.Token);

        try
        {
            var line = Assert.IsType<string>(await lines.ReadLineAsync(deadline.Token).AsTask().WaitAsync(Guard));
            using var record = JsonDocument.Parse(line);
            Assert.Equal(4, record.RootElement.EnumerateObject().Count());
            Assert.Equal("N15", record.RootElement.GetProperty("case_name").GetString());
            Assert.Equal("start-transient-unit-reply", record.RootElement.GetProperty("phase").GetString());
            Assert.Equal(worker.Value, record.RootElement.GetProperty("unit").GetString());
            Assert.Equal(SelectedJob, record.RootElement.GetProperty("job_path").GetString());
            Assert.False(pending.IsCompleted);
        }
        finally
        {
            stage.Cancel();
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(Guard));
            Assert.Equal(stage.Token, error.CancellationToken);
        }

        Assert.False(writer.SafePipeHandle.IsClosed);
    }

    [Fact]
    public void N15FrameEncodingRejectsOversizedReplyData()
    {
        var worker = LinuxUnitName.Create(LinuxUnitRole.Worker, Guid.NewGuid());
        var reply = "/org/freedesktop/systemd1/job/" + new string('0', 8192);

        var failure = Assert.Throws<EvidenceAdmissionException>(() => LinuxSystemdBackend.EncodeN15StartReply(worker, reply));

        Assert.Equal("ASEVD410", failure.Code);
        Assert.Null(failure.InnerException);
    }
}
