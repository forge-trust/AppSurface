using System.IO.Pipes;
using ForgeTrust.AppSurface.Evidence.Contracts;

namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

/// <summary>Checks the worker-side frame reader's data and lifetime contract.</summary>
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
}
