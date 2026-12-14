using ForgeTrust.AppSurface.Evidence.Contracts;

namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

/// <summary>Checks the worker-side frame readers' data and lifetime contracts.</summary>
public sealed class EvidenceWorkerHandshakeFramingTests
{
    [Fact]
    public async Task TwoPhasesWrittenTogetherAreConsumedAsSeparateFrames()
    {
        using var reader = new CountingReadStream(
            "{\"ok\":true,\"phase\":\"pre-admission\",\"remaining_job_ms\":2500}\n{\"ok\":true,\"phase\":\"admission-start\"}\n"u8.ToArray());
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var frameReader = new EvidenceLinuxWorkerHandshakeFrameReader(reader, () => true);

        var preparation = await frameReader.ReadAsync(deadline.Token);
        Assert.Equal(TimeSpan.FromMilliseconds(2500),
            EvidenceLinuxWorkerSupervisor.ParseWorkerPreparationAllowance(preparation));

        var admission = await frameReader.ReadAsync(deadline.Token);
        EvidenceLinuxWorkerSupervisor.ValidateWorkerAdmissionStart(admission);
        Assert.Equal(1, reader.ReadCount);
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(2, 12)]
    public async Task FailedTransportCheckStopsAtTheCurrentReadBoundary(int rejectCheck, int bytesRead)
    {
        using var input = new MemoryStream("{\"ok\":true}\n"u8.ToArray());
        var checks = 0;
        var frameReader = new EvidenceLinuxWorkerHandshakeFrameReader(input, () => ++checks < rejectCheck);

        var failure = await Assert.ThrowsAsync<EvidenceAdmissionException>(() => frameReader.ReadAsync(default));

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
        var frameReader = new EvidenceLinuxWorkerHandshakeFrameReader(input, () => true);

        var failure = await Assert.ThrowsAsync<EvidenceAdmissionException>(() =>
            frameReader.ReadAsync(default));

        Assert.Equal("ASEVD402", failure.Code);
        Assert.Equal(payloadLength, input.Position);
    }

    [Fact]
    public async Task CancelledPhaseChecksNoTransportAndReadsNoBytes()
    {
        using var input = new MemoryStream("{\"ok\":true}\n"u8.ToArray());
        using var caller = new CancellationTokenSource();
        caller.Cancel();
        var frameReader = new EvidenceLinuxWorkerHandshakeFrameReader(input,
            () => throw new InvalidOperationException("Cancelled phases must not read the transport."));

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            frameReader.ReadAsync(caller.Token));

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

    private sealed class CountingReadStream(byte[] bytes) : MemoryStream(bytes)
    {
        internal int ReadCount { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ReadCount++;
            return base.ReadAsync(buffer, cancellationToken);
        }
    }
}
