using System.Text;
using System.Text.Json;

namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

/// <summary>Closed detached failure data controls; they create no native owner, lease or acceptance.</summary>
public sealed class LinuxCancellationProjectionFailureTests
{
    private static readonly Guid Generation = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private const string Canary = "/private/canary-output ASEVD410 raw exception text";

    /// <summary>Each closed checkpoint survives encoding without caller text or completion authority.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(11)]
    public void ClosedCheckpointsRemainBoundedFailureData(int value)
    {
        var stage = (LinuxCancellationProjectionStage)value;
        var bytes = LinuxCancellationProjectionFailure.EncodeDetached(Generation, stage,
            new InvalidOperationException(Canary, new IOException(Canary)));
        Assert.InRange(bytes.Length, 1, LinuxCancellationProjectionFailure.MaximumJsonBytes);
        Assert.DoesNotContain(Canary, Encoding.UTF8.GetString(bytes), StringComparison.Ordinal);
        using var json = JsonDocument.Parse(bytes);
        var root = json.RootElement;
        Assert.Equal(8, root.EnumerateObject().Count());
        Assert.Equal("issue779-cancellation-projection-failure-v1", root.GetProperty("schema").GetString());
        Assert.Equal(Generation.ToString("N"), root.GetProperty("generation").GetString());
        Assert.Equal(stage.ToString(), root.GetProperty("stage").GetString());
        Assert.Equal("InvalidOperation", root.GetProperty("error_kind").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("diagnostic_code").ValueKind);
        Assert.True(root.GetProperty("observation_only").GetBoolean());
        Assert.False(root.GetProperty("native_authority").GetBoolean());
        Assert.False(root.GetProperty("native_acceptance").GetBoolean());
    }

    /// <summary>Error family derives from the actual caught type, never a code-looking message or inner error.</summary>
    [Theory]
    [InlineData(0, "Admission", "ASEVD410")]
    [InlineData(1, "Cancelled", null)]
    [InlineData(2, "Io", null)]
    [InlineData(3, "InvalidOperation", null)]
    [InlineData(4, "Unknown", null)]
    public void ActualErrorTypeControlsTheClosedFamily(int value, string kind, string? code)
    {
        Exception error = value switch
        {
            0 => LinuxSystemdBackend.InvalidControl(),
            1 => new OperationCanceledException(Canary),
            2 => new IOException(Canary),
            3 => new InvalidOperationException(Canary, LinuxSystemdBackend.InvalidControl()),
            _ => new Exception(Canary),
        };
        var bytes = LinuxCancellationProjectionFailure.EncodeDetached(Generation,
            LinuxCancellationProjectionStage.SignalProvenance, error);
        using var json = JsonDocument.Parse(bytes);
        Assert.Equal(kind, json.RootElement.GetProperty("error_kind").GetString());
        Assert.Equal(code, json.RootElement.GetProperty("diagnostic_code").GetString());
        Assert.DoesNotContain(Canary, Encoding.UTF8.GetString(bytes), StringComparison.Ordinal);
    }

    /// <summary>Missing generation/error and unknown checkpoints reject with fixed text and no inner exception.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void MalformedMetadataCannotEnterTheDiagnostic(int value)
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            LinuxCancellationProjectionFailure.EncodeDetached(value == 0 ? Guid.Empty : Generation,
                value == 1 ? (LinuxCancellationProjectionStage)99 : LinuxCancellationProjectionStage.OriginalCustody,
                value == 2 ? null! : new Exception(Canary)));
        Assert.Equal("ASEVD410: Cancellation projection diagnostic data rejected.", error.Message);
        Assert.Null(error.InnerException);
    }

    [Fact]
    public async Task MissingJoinedSettlementFallsBackToTheJoinedPumpRecord()
    {
        using var diagnostic = new MemoryStream();
        using var pumps = new MemoryStream();
        var streams = new Queue<Stream>([diagnostic, pumps]);
        var missing = new IOException("Joined settlement is unavailable.");
        var recorded = new List<Exception>();
        var operations = new List<string>();

        await LinuxEmptyObservationExecution.WriteCancellationFailureRecordsAsync(
            () => { operations.Add("describe failure"); return "diagnostic"u8.ToArray(); },
            [
                () => { operations.Add("capture settlement"); throw missing; },
                () => { operations.Add("capture pumps"); return "pump record"u8.ToArray(); },
            ],
            () => operations.Add("recheck owner"), recorded.Add, streams.Dequeue, CancellationToken.None);

        Assert.Equal([
            "recheck owner", "describe failure", "recheck owner",
            "recheck owner", "capture settlement", "recheck owner", "capture pumps", "recheck owner",
        ], operations);
        Assert.Same(missing, Assert.Single(recorded));
        Assert.Equal("diagnostic\n", Encoding.UTF8.GetString(diagnostic.ToArray()));
        Assert.Equal("pump record\n", Encoding.UTF8.GetString(pumps.ToArray()));
    }

    [Fact]
    public async Task PartialSettlementWriteDisallowsAnotherPayload()
    {
        using var diagnostic = new MemoryStream();
        var error = new IOException("Partial settlement write.");
        using var settlement = new PartialWriteStream(error);
        var streams = new Queue<Stream>([diagnostic, settlement]);
        var recorded = new List<Exception>();

        await LinuxEmptyObservationExecution.WriteCancellationFailureRecordsAsync(
            () => "diagnostic"u8.ToArray(),
            [() => "settlement record"u8.ToArray(), () => throw new Xunit.Sdk.XunitException("Unexpected pump capture.")],
            () => { }, recorded.Add, streams.Dequeue, CancellationToken.None);

        Assert.Same(error, Assert.Single(recorded));
        Assert.Equal("diagnostic\n", Encoding.UTF8.GetString(diagnostic.ToArray()));
        Assert.Equal("s", Encoding.UTF8.GetString(settlement.ToArray()));
    }

    [Fact]
    public async Task FailedSmallDiagnosticStillAllowsTheJoinedSettlement()
    {
        var error = new IOException("Partial diagnostic write.");
        using var diagnostic = new PartialWriteStream(error);
        using var settlement = new MemoryStream();
        var streams = new Queue<Stream>([diagnostic, settlement]);
        var recorded = new List<Exception>();

        await LinuxEmptyObservationExecution.WriteCancellationFailureRecordsAsync(
            () => "diagnostic"u8.ToArray(),
            [() => "settlement record"u8.ToArray(), () => throw new Xunit.Sdk.XunitException("Unexpected pump capture.")],
            () => { }, recorded.Add, streams.Dequeue, CancellationToken.None);

        Assert.Same(error, Assert.Single(recorded));
        Assert.Equal("d", Encoding.UTF8.GetString(diagnostic.ToArray()));
        Assert.Equal("settlement record\n", Encoding.UTF8.GetString(settlement.ToArray()));
    }

    [Fact]
    public async Task EmptyFallbackListLeavesOnlyTheSmallDiagnostic()
    {
        using var diagnostic = new MemoryStream();
        var recorded = new List<Exception>();

        await LinuxEmptyObservationExecution.WriteCancellationFailureRecordsAsync(
            () => "diagnostic"u8.ToArray(), [], () => { }, recorded.Add, () => diagnostic, CancellationToken.None);

        Assert.Empty(recorded);
        Assert.Equal("diagnostic\n", Encoding.UTF8.GetString(diagnostic.ToArray()));
    }

    [Fact]
    public async Task CancellationRecordsAreWrittenInOrderBeforeTheFinalBound()
    {
        using var output = new StringWriter();
        var stages = new List<LinuxCancellationProjectionStage>();
        await LinuxEmptyObservationExecution.WriteCancellationRecordsAsync(
            "signal", () => "kernel"u8.ToArray(), "joined"u8.ToArray(), stages.Add, () => output, default);

        Assert.Equal($"signal{output.NewLine}kernel{output.NewLine}joined{output.NewLine}", output.ToString());
        Assert.Equal([LinuxCancellationProjectionStage.SignalWrite, LinuxCancellationProjectionStage.KernelWrite,
            LinuxCancellationProjectionStage.JoinedStreamWrite, LinuxCancellationProjectionStage.FinalBound], stages);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task PartialCancellationRecordWriteStopsAtTheOriginalFailingStage(int failedWrite)
    {
        var fault = new IOException("Incomplete diagnostic write.");
        using var output = new InterruptedRecordWriter(failedWrite, fault);
        var stage = LinuxCancellationProjectionStage.Unknown;
        var records = new[] { "signal", "kernel", "joined" };
        var phases = new[] { LinuxCancellationProjectionStage.SignalWrite, LinuxCancellationProjectionStage.KernelWrite,
            LinuxCancellationProjectionStage.JoinedStreamWrite };

        var observed = await Assert.ThrowsAsync<IOException>(() => LinuxEmptyObservationExecution.WriteCancellationRecordsAsync(
            records[0], () => Encoding.UTF8.GetBytes(records[1]), Encoding.UTF8.GetBytes(records[2]),
            current => stage = current, () => output, default));

        Assert.Same(fault, observed);
        Assert.Equal(phases[failedWrite - 1], stage);
        Assert.Equal(failedWrite, output.Attempts);
        var completed = string.Concat(records.Take(failedWrite - 1).Select(record => record + output.NewLine));
        Assert.Equal(completed + records[failedWrite - 1][0], output.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationBeforeJoinedWriteOrFinalBoundPreservesTheOriginalToken(bool afterJoinedWrite)
    {
        using var output = new StringWriter();
        using var cancellation = new CancellationTokenSource();
        var cancelAt = afterJoinedWrite ? LinuxCancellationProjectionStage.FinalBound
            : LinuxCancellationProjectionStage.JoinedStreamWrite;
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => LinuxEmptyObservationExecution.WriteCancellationRecordsAsync(
                "signal", () => "kernel"u8.ToArray(), "joined"u8.ToArray(), current =>
                {
                    if (current == cancelAt) cancellation.Cancel();
                }, () => output, cancellation.Token));

        Assert.Equal(cancellation.Token, error.CancellationToken);
        var completed = $"signal{output.NewLine}kernel{output.NewLine}";
        Assert.Equal(afterJoinedWrite ? completed + "joined" + output.NewLine : completed, output.ToString());
    }

    [Fact]
    public async Task DiagnosticOutputPreservesRecordBoundariesAndFlushesOnRequest()
    {
        using var lifetime = new CancellationTokenSource();
        using var output = new ObservedDiagnosticStream(lifetime.Token);

        await LinuxObservationDiagnosticOutput.WriteLineAsync(output, "first"u8.ToArray(), lifetime.Token);
        Assert.Equal(0, output.FlushCount);
        await LinuxObservationDiagnosticOutput.WriteLineAndFlushAsync(output, "second"u8.ToArray(), lifetime.Token);

        Assert.Equal("first\nsecond\n", Encoding.UTF8.GetString(output.ToArray()));
        Assert.Equal(1, output.FlushCount);
        Assert.True(output.CanWrite);
    }

    [Fact]
    public async Task DiagnosticOutputDoesNotFlushAfterTheLineTerminatorFails()
    {
        using var lifetime = new CancellationTokenSource();
        var failure = new IOException("Could not write line terminator.");
        using var output = new ObservedDiagnosticStream(lifetime.Token, failure);

        var actual = await Assert.ThrowsAsync<IOException>(() => LinuxObservationDiagnosticOutput
            .WriteLineAndFlushAsync(output, "record"u8.ToArray(), lifetime.Token).AsTask());

        Assert.Same(failure, actual);
        Assert.Equal("record", Encoding.UTF8.GetString(output.ToArray()));
        Assert.Equal(0, output.FlushCount);
        Assert.True(output.CanWrite);
    }

    private sealed class ObservedDiagnosticStream(CancellationToken expectedToken, IOException? terminatorFailure = null)
        : MemoryStream
    {
        internal int FlushCount { get; private set; }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Assert.Equal(expectedToken, cancellationToken);
            if (terminatorFailure is not null && buffer.Span.SequenceEqual("\n"u8))
                return ValueTask.FromException(terminatorFailure);
            return base.WriteAsync(buffer, cancellationToken);
        }

        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            Assert.Equal(expectedToken, cancellationToken);
            FlushCount++;
            return base.FlushAsync(cancellationToken);
        }
    }

    private sealed class PartialWriteStream(IOException error) : MemoryStream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Write(buffer.Span[..1]);
            return ValueTask.FromException(error);
        }
    }

    private sealed class InterruptedRecordWriter(int failedWrite, IOException error) : StringWriter
    {
        internal int Attempts { get; private set; }

        public override Task WriteLineAsync(string? value)
        {
            if (++Attempts != failedWrite) return base.WriteLineAsync(value);
            if (value is { Length: > 0 }) Write(value[0]);
            return Task.FromException(error);
        }

        public override Task WriteLineAsync(ReadOnlyMemory<char> value, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return WriteLineAsync(value.ToString());
        }
    }
}
