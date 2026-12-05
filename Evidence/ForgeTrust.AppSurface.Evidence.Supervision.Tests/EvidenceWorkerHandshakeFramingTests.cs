using System.IO.Pipes;
using ForgeTrust.AppSurface.Evidence.Contracts;

namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

/// <summary>Checks the worker-side frame readers' data and lifetime contracts.</summary>
public sealed class EvidenceWorkerHandshakeFramingTests
{
    [Fact]
    public async Task TwoPhasesWrittenTogetherAreConsumedAsSeparateFrames()
    {
        using var reader = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.None);
        using var writer = new AnonymousPipeClientStream(PipeDirection.Out, reader.ClientSafePipeHandle);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await writer.WriteAsync("{\"ok\":true,\"phase\":\"pre-admission\",\"remaining_job_ms\":2500}\n{\"ok\":true,\"phase\":\"admission-start\"}\n"u8.ToArray(),
            deadline.Token);
        writer.Dispose();

        var preparation = await EvidenceLinuxWorkerSupervisor.ReadHandshakeFrameAsync(
            reader, () => true, deadline.Token);
        Assert.Equal(TimeSpan.FromMilliseconds(2500),
            EvidenceLinuxWorkerSupervisor.ParseWorkerPreparationAllowance(preparation));

        var admission = await EvidenceLinuxWorkerSupervisor.ReadHandshakeFrameAsync(
            reader, () => true, deadline.Token);
        EvidenceLinuxWorkerSupervisor.ValidateWorkerAdmissionStart(admission);
        Assert.Equal(0, await reader.ReadAsync(new byte[1].AsMemory(), deadline.Token));
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(2, 1)]
    public async Task FailedTransportCheckStopsReadingAtTheCurrentByte(int rejectCheck, int bytesRead)
    {
        using var input = new MemoryStream("{\"ok\":true}\n"u8.ToArray());
        var checks = 0;

        var failure = await Assert.ThrowsAsync<EvidenceAdmissionException>(() =>
            EvidenceLinuxWorkerSupervisor.ReadHandshakeFrameAsync(input, () => ++checks < rejectCheck, default));

        Assert.Equal("ASEVD402", failure.Code);
        Assert.Equal(rejectCheck, checks);
        Assert.Equal(bytesRead, input.Position);
    }

    [Theory]
    [InlineData(8)]
    [InlineData(64 * 1024)]
    public async Task UnterminatedFrameRejectsAtEofOrAtTheByteLimit(int payloadLength)
    {
        using var input = new MemoryStream(Enumerable.Repeat((byte)' ', payloadLength).ToArray());

        var failure = await Assert.ThrowsAsync<EvidenceAdmissionException>(() =>
            EvidenceLinuxWorkerSupervisor.ReadHandshakeFrameAsync(input, () => true, default));

        Assert.Equal("ASEVD402", failure.Code);
        Assert.Equal(payloadLength, input.Position);
    }

    [Fact]
    public async Task CancelledPhaseChecksNoTransportAndReadsNoBytes()
    {
        using var input = new MemoryStream("{\"ok\":true}\n"u8.ToArray());
        using var caller = new CancellationTokenSource();
        caller.Cancel();

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            EvidenceLinuxWorkerSupervisor.ReadHandshakeFrameAsync(input,
                () => throw new InvalidOperationException("Cancelled phases must not read the transport."), caller.Token));

        Assert.Equal(caller.Token, error.CancellationToken);
        Assert.Equal(0, input.Position);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public async Task ControlResponseEnforcesItsByteLimitAcrossMultipleReads(int excess, bool accepted)
    {
        const int limit = 3 * 1024 * 1024;
        var frame = new byte[limit + excess + 1];
        frame.AsSpan().Fill((byte)' ');
        "{\"ok\":true,\"value\":17}"u8.CopyTo(frame);
        frame[^1] = (byte)'\n';
        using var input = new MemoryStream(frame);

        if (accepted)
        {
            var response = await EvidenceLinuxWorkerSupervisor.ReadControlResponseAsync(input, default);

            Assert.Equal(17, response.GetProperty("value").GetInt32());
        }
        else
        {
            var failure = await Assert.ThrowsAsync<EvidenceAdmissionException>(() =>
                EvidenceLinuxWorkerSupervisor.ReadControlResponseAsync(input, default));

            Assert.Equal("ASEVD420", failure.Code);
            Assert.Contains("byte limit", failure.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("", "ASEVD402")]
    [InlineData("{\"ok\":true}", "ASEVD402")]
    [InlineData("{\"ok\":false}\n", "ASEVD420")]
    public async Task ControlResponseRequiresATerminatedSuccessfulAcknowledgement(string frame, string code)
    {
        using var input = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(frame));

        var failure = await Assert.ThrowsAsync<EvidenceAdmissionException>(() =>
            EvidenceLinuxWorkerSupervisor.ReadControlResponseAsync(input, default));

        Assert.Equal(code, failure.Code);
    }
}
