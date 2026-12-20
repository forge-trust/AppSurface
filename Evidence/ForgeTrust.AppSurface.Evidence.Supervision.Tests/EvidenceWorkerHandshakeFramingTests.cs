using ForgeTrust.AppSurface.Evidence.Contracts;

namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

/// <summary>Checks worker-side framing, broker continuity and stream lifetime without granting admission.</summary>
public sealed class EvidenceWorkerHandshakeFramingTests
{
    [Theory]
    [InlineData(123, 456)]
    [InlineData(0, 0)]
    public async Task ChangedOrInvalidBrokerRejectsBeforeSerializingOrWriting(int brokerPid, int peerPid)
    {
        using var stream = new MemoryStream();
        var failure = await Assert.ThrowsAsync<EvidenceAdmissionException>(() =>
            EvidenceLinuxWorkerSupervisor.WriteControlRequestAsync<object>(stream, brokerPid, peerPid, null!, default));

        Assert.Equal("ASEVD402", failure.Code);
        Assert.Contains("The protected broker identity changed.", failure.Message, StringComparison.Ordinal);
        Assert.Equal(0, stream.Length);
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("wait")]
    [InlineData("exit")]
    public async Task EachControlConnectionRequiresTheBrokerPinnedAtHandshake(string operation)
    {
        const int broker = 123;
        const int replacementPid = 456;
        var request = new { op = operation };
        using var original = new MemoryStream();
        await EvidenceLinuxWorkerSupervisor.WriteControlRequestAsync(original, broker, broker, request, default);
        Assert.Equal($"{{\"op\":\"{operation}\"}}\n", System.Text.Encoding.UTF8.GetString(original.ToArray()));

        // N04: a previous exchange cannot authorize the peer on a new connection.
        using var replacement = new MemoryStream();
        var failure = await Assert.ThrowsAsync<EvidenceAdmissionException>(() =>
            EvidenceLinuxWorkerSupervisor.WriteControlRequestAsync(replacement, broker, replacementPid, request, default));
        Assert.Equal("ASEVD402", failure.Code);
        Assert.Equal(0, replacement.Length);
        Assert.DoesNotContain(replacementPid.ToString(System.Globalization.CultureInfo.InvariantCulture),
            failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ControlRequestLimitIncludesTheTerminatorAndRejectsBeforePartialWrites()
    {
        using var stream = new MemoryStream();
        const int limit = 64 * 1024;
        var payload = new string('a', limit - 3); // JSON string quotes and the final LF.
        await EvidenceLinuxWorkerSupervisor.WriteControlRequestAsync(stream, 123, 123, payload, default);
        Assert.Equal(limit, stream.Length);
        Assert.Equal((byte)'\n', stream.ToArray()[^1]);

        var failure = await Assert.ThrowsAsync<EvidenceAdmissionException>(() =>
            EvidenceLinuxWorkerSupervisor.WriteControlRequestAsync(stream, 123, 123, payload + "a", default));
        Assert.Equal("ASEVD402", failure.Code);
        Assert.Equal(limit, stream.Length);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task HandshakeLineLimitIncludesTheTerminator(int excess)
    {
        var frame = new byte[64 * 1024 + excess];
        frame.AsSpan().Fill((byte)' ');
        "{\"ok\":true}"u8.CopyTo(frame);
        frame[^1] = (byte)'\n';
        using var input = new MemoryStream(frame);
        var reader = new EvidenceLinuxWorkerHandshakeFrameReader(input, () => true);
        if (excess == 0)
            Assert.True((await reader.ReadAsync(default)).GetProperty("ok").GetBoolean());
        else
            Assert.Equal("ASEVD402", (await Assert.ThrowsAsync<EvidenceAdmissionException>(() => reader.ReadAsync(default))).Code);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BufferedAdmissionFrameStillRequiresTheOriginalPeer(bool originalPeerRemains)
    {
        using var reader = new CountingReadStream(
            "{\"ok\":true,\"phase\":\"pre-admission\",\"remaining_job_ms\":2500}\n{\"ok\":true,\"phase\":\"admission-start\"}\n"u8.ToArray());
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var peerMatches = true;
        var frameReader = new EvidenceLinuxWorkerHandshakeFrameReader(reader, () => peerMatches);

        var preparation = await frameReader.ReadAsync(deadline.Token);
        Assert.Equal(TimeSpan.FromMilliseconds(2500),
            EvidenceLinuxWorkerSupervisor.ParseWorkerPreparationAllowance(preparation));

        Assert.Equal(reader.Length, reader.Position);
        peerMatches = originalPeerRemains;
        if (originalPeerRemains)
        {
            var admission = await frameReader.ReadAsync(deadline.Token);
            EvidenceLinuxWorkerSupervisor.ValidateWorkerAdmissionStart(admission);
        }
        else
        {
            var failure = await Assert.ThrowsAsync<EvidenceAdmissionException>(() =>
                frameReader.ReadAsync(deadline.Token));
            Assert.Equal("ASEVD402", failure.Code);
        }
        Assert.Equal(1, reader.ReadCount);
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(2, 12)]
    [InlineData(3, 12)]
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
        const int limit = 64 * 1024;
        using var input = new CountingReadStream(Enumerable.Repeat((byte)' ', payloadLength).ToArray(),
            rejectReadAtEnd: payloadLength == limit);
        var frameReader = new EvidenceLinuxWorkerHandshakeFrameReader(input, () => true);

        var failure = await Assert.ThrowsAsync<EvidenceAdmissionException>(() =>
            frameReader.ReadAsync(default));

        Assert.Equal("ASEVD402", failure.Code);
        Assert.Equal(payloadLength, input.Position);
        if (payloadLength < limit) Assert.Equal(2, input.ReadCount);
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

    private sealed class CountingReadStream(byte[] bytes, bool rejectReadAtEnd = false) : MemoryStream(bytes)
    {
        internal int ReadCount { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (rejectReadAtEnd && Position == Length)
                throw new InvalidOperationException("The reader attempted a read after reaching the byte limit.");
            ReadCount++;
            return base.ReadAsync(buffer, cancellationToken);
        }
    }
}
