using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using Xunit;

namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

/// <summary>Detached terminal/output data controls only; no original holder, custody or kernel exit exists.</summary>
public sealed class LinuxN07FailureSettlementTests
{
    private sealed record Data(Guid Generation, LinuxProcessSample Identity, LinuxUnitProperties Terminal,
        LinuxCgroupSample Group, SupervisionOutputReceipt Output);
    private static Data Valid(int code = 2, int status = 6)
    {
        var generation = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var unit = LinuxUnitName.Create(LinuxUnitRole.Worker, generation).Value;
        var group = "/system.slice/" + unit;
        var stdout = new SupervisionOutputStreamReceipt(0, ImmutableArray<byte>.Empty, true, SupervisionOutputFailure.None);
        var bytes = ImmutableArray.CreateRange(Encoding.UTF8.GetBytes(SupervisionN07OwnedCheckpointTests.Frame + "\nprivate-fatal-text-canary"));
        var stderr = new SupervisionOutputStreamReceipt(bytes.Length, bytes, true, SupervisionOutputFailure.None);
        return new(generation, new(new(123, 42, 'S'), new(999, 999, 999, 999), new(987, 987, 987, 987), group),
            new(unit, "loaded", "failed", "failed", group, 0, 123, code, status,
                "999", "987", "exec", "control-group", true, 60_000_000, 10_000_000),
            new(true, false, false, 0, 14, 32),
            new(stdout, stderr, bytes.Length, 8192, SupervisionOutputFailure.None, false, false));
    }
    private static LinuxN07FailureSettlement Encode(Data data, TaskStatus monitor = TaskStatus.Faulted) =>
        LinuxN07FailureSettlement.CreateDetached(data.Generation, data.Identity, data.Terminal, data.Group,
            data.Output, monitor, true, true, true, true, true);

    [Theory]
    [InlineData(1, 0)]
    [InlineData(1, 1)]
    [InlineData(1, 255)]
    [InlineData(2, 6)]
    [InlineData(3, 6)]
    [InlineData(3, 64)]
    public void ActualNormalOrSignalCodeIsNeverRewrittenAsNormalOne(int code, int status)
    {
        using var json = JsonDocument.Parse(Encode(Valid(code, status)).Bytes);
        Assert.Equal(code, json.RootElement.GetProperty("terminal").GetProperty("exec_main_code").GetInt32());
        Assert.Equal(status, json.RootElement.GetProperty("terminal").GetProperty("exec_main_status").GetInt32());
        Assert.False(json.RootElement.GetProperty("native_acceptance").GetBoolean());
    }

    [Theory]
    [InlineData((int)TaskStatus.RanToCompletion, true)]
    [InlineData((int)TaskStatus.Faulted, false)]
    [InlineData((int)TaskStatus.Canceled, false)]
    public void MonitorCompletionDoesNotMasqueradeAsSuccessfulJoin(int status, bool successful)
    {
        using var json = JsonDocument.Parse(Encode(Valid(), (TaskStatus)status).Bytes);
        Assert.True(json.RootElement.GetProperty("monitor").GetProperty("completed").GetBoolean());
        Assert.Equal(successful, json.RootElement.GetProperty("monitor").GetProperty("completed_successfully").GetBoolean());
    }

    [Theory]
    [InlineData((int)TaskStatus.Faulted)]
    [InlineData((int)TaskStatus.Canceled)]
    public void SettledRejectedWorkerCanProjectAnOriginalFailedServer(int serverStatus)
    {
        var settlement = Encode(Valid(1, 1), TaskStatus.RanToCompletion);
        var captured = LinuxN07FailureSettlement.RequireFailedServerCapture((TaskStatus)serverStatus, settlement);
        Assert.Same(settlement, captured);
        using var json = JsonDocument.Parse(LinuxN07FailureEmitter.Encode(captured, new string('a', 64),
            (TaskStatus)serverStatus));
        var root = json.RootElement;
        Assert.False(root.GetProperty("server").GetProperty("completed_successfully").GetBoolean());
        Assert.True(root.GetProperty("failure_settlement").GetProperty("monitor")
            .GetProperty("completed_successfully").GetBoolean());
        Assert.Equal(1, root.GetProperty("failure_settlement").GetProperty("terminal")
            .GetProperty("exec_main_status").GetInt32());
        Assert.False(root.GetProperty("native_acceptance").GetBoolean());
    }

    [Theory]
    [InlineData((int)TaskStatus.Created)]
    [InlineData((int)TaskStatus.WaitingForActivation)]
    [InlineData((int)TaskStatus.Running)]
    [InlineData((int)TaskStatus.RanToCompletion)]
    [InlineData(999)]
    public void SuccessfulOrUnjoinedServerCannotUseFailureProjection(int status) =>
        Assert.Throws<InvalidOperationException>(() =>
            LinuxN07FailureSettlement.RequireFailedServerCapture((TaskStatus)status, Encode(Valid(1, 1))));

    [Fact]
    public void FailedServerWithoutOriginalJoinedSnapshotCannotProject() =>
        Assert.Throws<InvalidOperationException>(() =>
            LinuxN07FailureSettlement.RequireFailedServerCapture(TaskStatus.Faulted, null));

    [Fact]
    public void IncompleteMonitorCannotPublish() =>
        Assert.Throws<InvalidOperationException>(() => Encode(Valid(), TaskStatus.WaitingForActivation));

    [Theory]
    [InlineData("startup")]
    [InlineData("pending stop")]
    [InlineData("unit")]
    [InlineData("group")]
    [InlineData("pipes")]
    public void EachOriginalLifecycleJoinIsRequired(string missing)
    {
        var data = Valid();

        Assert.Throws<InvalidOperationException>(() => LinuxN07FailureSettlement.CreateDetached(
            data.Generation, data.Identity, data.Terminal, data.Group, data.Output, TaskStatus.Faulted,
            startupJoined: missing != "startup", pendingStopJoined: missing != "pending stop",
            unitJoined: missing != "unit", groupJoined: missing != "group", pipesClosed: missing != "pipes"));
    }

    [Fact]
    public void MissingEofOrDiscardedBytesCannotBeCalledFullOutput()
    {
        var data = Valid();
        Assert.Throws<InvalidOperationException>(() => Encode(data with
        { Output = data.Output with { Stderr = data.Output.Stderr with { EndOfStream = false } } }));
        Assert.Throws<InvalidOperationException>(() => Encode(data with
        { Output = data.Output with { Stderr = data.Output.Stderr with { Prefix = ImmutableArray<byte>.Empty } } }));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public void JoinedOutputRejectsASharedCountThatDisagreesWithThePumpCounts(int delta)
    {
        var data = Valid();
        var inconsistent = data.Output with { ReceivedBytes = data.Output.ReceivedBytes + delta };

        Assert.Throws<InvalidOperationException>(() => Encode(data with { Output = inconsistent }));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, -1)]
    [InlineData(1, 256)]
    [InlineData(2, 0)]
    [InlineData(3, 65)]
    public void AmbiguousOrInvalidTerminalRejects(int code, int status) =>
        Assert.Throws<InvalidOperationException>(() => Encode(Valid(code, status)));

    [Theory]
    [InlineData(nameof(LinuxUnitProperties.Id))]
    [InlineData(nameof(LinuxUnitProperties.LoadState))]
    [InlineData(nameof(LinuxUnitProperties.MainPid))]
    [InlineData(nameof(LinuxUnitProperties.ExecMainPid))]
    [InlineData(nameof(LinuxUnitProperties.Type))]
    [InlineData(nameof(LinuxUnitProperties.KillMode))]
    [InlineData(nameof(LinuxUnitProperties.RemainAfterExit))]
    [InlineData(nameof(LinuxUnitProperties.User))]
    [InlineData(nameof(LinuxUnitProperties.Group))]
    [InlineData(nameof(LinuxUnitProperties.ControlGroup))]
    [InlineData(nameof(LinuxUnitProperties.SubState))]
    public void InconsistentFinalUnitSampleCannotBeProjected(string field)
    {
        var data = Valid();
        var terminal = data.Terminal;
        terminal = field switch
        {
            nameof(LinuxUnitProperties.Id) => terminal with { Id = "other.service" },
            nameof(LinuxUnitProperties.LoadState) => terminal with { LoadState = "unloaded" },
            nameof(LinuxUnitProperties.MainPid) => terminal with { MainPid = terminal.ExecMainPid },
            nameof(LinuxUnitProperties.ExecMainPid) => terminal with { ExecMainPid = terminal.ExecMainPid + 1 },
            nameof(LinuxUnitProperties.Type) => terminal with { Type = "oneshot" },
            nameof(LinuxUnitProperties.KillMode) => terminal with { KillMode = "process" },
            nameof(LinuxUnitProperties.RemainAfterExit) => terminal with { RemainAfterExit = false },
            nameof(LinuxUnitProperties.User) => terminal with { User = terminal.Group },
            nameof(LinuxUnitProperties.Group) => terminal with { Group = terminal.User },
            nameof(LinuxUnitProperties.ControlGroup) => terminal with { ControlGroup = "/system.slice/other.service" },
            nameof(LinuxUnitProperties.SubState) => terminal with { SubState = "dead" },
            _ => throw new ArgumentOutOfRangeException(nameof(field)),
        };

        Assert.Throws<InvalidOperationException>(() => Encode(data with { Terminal = terminal }));
    }

    [Theory]
    [InlineData("dead", true)]
    [InlineData("running", false)]
    public void InactiveUnitMustHaveTheDeadSubstate(string substate, bool settled)
    {
        var data = Valid(code: 1, status: 1);
        data = data with { Terminal = data.Terminal with { ActiveState = "inactive", SubState = substate } };

        if (!settled)
        {
            Assert.Throws<InvalidOperationException>(() => Encode(data));
            return;
        }

        using var json = JsonDocument.Parse(Encode(data).Bytes);
        var terminal = json.RootElement.GetProperty("terminal");
        Assert.Equal("inactive", terminal.GetProperty("active_state").GetString());
        Assert.Equal("dead", terminal.GetProperty("sub_state").GetString());
        Assert.False(json.RootElement.GetProperty("native_acceptance").GetBoolean());
    }

    [Theory]
    [InlineData("missing stdout")]
    [InlineData("missing stderr")]
    [InlineData("unset stdout prefix")]
    [InlineData("oversized retained stderr prefix")]
    [InlineData("negative stdout count")]
    [InlineData("excessive shared limit")]
    public void MalformedJoinedObservationsCannotProduceFailureRecords(string defect)
    {
        var data = Valid();
        var output = data.Output;
        var oversized = defect == "oversized retained stderr prefix"
            ? ImmutableArray.CreateRange(new byte[1024 * 1024 + 1]) : ImmutableArray<byte>.Empty;
        output = defect switch
        {
            "missing stdout" => output with { Stdout = null! },
            "missing stderr" => output with { Stderr = null! },
            "unset stdout prefix" => output with { Stdout = output.Stdout with { Prefix = default } },
            "oversized retained stderr prefix" => output with
            {
                Stderr = output.Stderr with { Prefix = oversized, ReceivedBytes = oversized.Length },
                ReceivedBytes = oversized.Length,
                ReceivedByteLimit = oversized.Length,
            },
            "negative stdout count" => output with
            {
                Stdout = output.Stdout with { ReceivedBytes = -1 },
                ReceivedBytes = output.ReceivedBytes - 1,
            },
            "excessive shared limit" => output with { ReceivedByteLimit = long.MaxValue },
            _ => throw new ArgumentOutOfRangeException(nameof(defect)),
        };

        var failure = Assert.Throws<InvalidOperationException>(() => Encode(data with { Output = output }));
        Assert.Equal("N07 failure settlement data rejected.", failure.Message);
        Assert.Null(failure.InnerException);
    }

    [Fact]
    public void HashesFullBytesWithoutEchoAndReturnsCopies()
    {
        var value = Encode(Valid());
        var first = value.Bytes;
        Assert.DoesNotContain("private-fatal-text-canary", Encoding.UTF8.GetString(first));
        Assert.InRange(first.Length, 1, LinuxN07FailureSettlement.MaximumJsonBytes);
        Array.Fill(first, (byte)0);
        Assert.NotEqual(first, value.Bytes);
    }

    [Fact]
    public void PrunedSelectedGroupHasNoInventedInode()
    {
        var data = Valid();
        using var json = JsonDocument.Parse(Encode(data with
        {
            Terminal = data.Terminal with { ActiveState = "inactive", SubState = "dead", ControlGroup = "" },
            Group = new(false, null, null, null, null, null),
        }).Bytes);
        Assert.Equal("inactive", json.RootElement.GetProperty("terminal").GetProperty("active_state").GetString());
        Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("cgroup").GetProperty("inode").ValueKind);
    }

    private static Data WithFullStderr(int length, byte fill = (byte)'x')
    {
        var data = Valid();
        var bytes = Enumerable.Repeat(fill, length).ToArray();
        var prefix = Encoding.UTF8.GetBytes(SupervisionN07OwnedCheckpointTests.Frame + "\n");
        prefix.CopyTo(bytes, 0);
        var stderr = new SupervisionOutputStreamReceipt(length, ImmutableArray.CreateRange(bytes), true, SupervisionOutputFailure.None);
        return data with
        {
            Output = new(data.Output.Stdout, stderr, length, 128 * 1024,
            SupervisionOutputFailure.None, false, false)
        };
    }

    [Fact]
    public void PrivateRawPairRoundTripsActualFullBytesAndOriginalHashes()
    {
        var data = Valid(); var settlement = Encode(data);
        using var raw = JsonDocument.Parse(settlement.SerializePrivateStreams());
        Assert.Equal("issue779-n07-joined-worker-raw-v1", raw.RootElement.GetProperty("schema").GetString());
        Assert.Equal(6, raw.RootElement.EnumerateObject().Count());
        var stdout = raw.RootElement.GetProperty("stdout_base64").GetBytesFromBase64();
        var stderr = raw.RootElement.GetProperty("stderr_base64").GetBytesFromBase64();
        Assert.Empty(stdout); Assert.Equal(data.Output.Stderr.Prefix.ToArray(), stderr);
        Assert.Equal(data.Output.Stderr.ReceivedBytes, raw.RootElement.GetProperty("stderr_bytes").GetInt64());
        LinuxN07FailureSettlement.RequirePrecleanupPrefix(stderr);
        using var facts = JsonDocument.Parse(settlement.Bytes);
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(stderr)),
            facts.RootElement.GetProperty("pumps").GetProperty("stderr").GetProperty("sha256").GetString());
        Assert.False(raw.RootElement.GetProperty("native_authority").GetBoolean());
    }

    [Fact]
    public void PrivateRawCanaryIsPreservedOnlyInDecodedPrivateBytes()
    {
        var settlement = Encode(Valid());
        var encoded = settlement.SerializePrivateStreams();
        Assert.DoesNotContain("private-fatal-text-canary", Encoding.UTF8.GetString(encoded));
        using var raw = JsonDocument.Parse(encoded);
        Assert.Contains("private-fatal-text-canary", Encoding.UTF8.GetString(raw.RootElement.GetProperty("stderr_base64").GetBytesFromBase64()));
        Assert.DoesNotContain("private-fatal-text-canary", Encoding.UTF8.GetString(settlement.Bytes));
    }

    [Fact]
    public void ReturnedRawBytesCannotMutateOriginalSnapshot()
    {
        var settlement = Encode(Valid());
        var first = settlement.SerializePrivateStreams(); var expected = first.ToArray();
        Array.Fill(first, (byte)0);
        Assert.Equal(expected, settlement.SerializePrivateStreams());
    }

    [Fact]
    public void Complete64KiBIncludingNonTextBytesStaysWithin96KiBFrame()
    {
        var data = WithFullStderr(LinuxN07FailureSettlement.MaximumPrivateStderrBytes, 0xfb);
        var encoded = Encode(data).SerializePrivateStreams();
        Assert.InRange(encoded.Length + 1, 1, LinuxN07FailureSettlement.MaximumPrivateRawFrameBytes);
        using var raw = JsonDocument.Parse(encoded);
        Assert.Equal(data.Output.Stderr.Prefix.ToArray(), raw.RootElement.GetProperty("stderr_base64").GetBytesFromBase64());
        Assert.Equal(65536L, raw.RootElement.GetProperty("stderr_bytes").GetInt64());
    }

    [Fact]
    public void Above64KiBIsRejectedWithoutTruncationOrProjection()
    {
        Assert.Throws<InvalidOperationException>(() => Encode(WithFullStderr(LinuxN07FailureSettlement.MaximumPrivateStderrBytes + 1)));
    }

    [Fact]
    public void MissingOrDuplicateActualFrameCannotCreateRawSnapshot()
    {
        var data = Valid();
        foreach (string value in new[] { "{}\n", SupervisionN07OwnedCheckpointTests.Frame + "\n" + SupervisionN07OwnedCheckpointTests.Frame })
        {
            var bytes = ImmutableArray.CreateRange(Encoding.UTF8.GetBytes(value));
            Assert.Throws<InvalidOperationException>(() => Encode(data with
            {
                Output = new(data.Output.Stdout,
                new(bytes.Length, bytes, true, SupervisionOutputFailure.None), bytes.Length, 8192,
                SupervisionOutputFailure.None, false, false)
            }));
        }
    }

    [Fact]
    public void CompleteOutputCannotEstablishSettlementWhileTheOriginalGroupIsPopulated()
    {
        var data = Valid();
        Assert.Throws<InvalidOperationException>(() => Encode(data with { Group = data.Group with { Populated = true } }));
    }

    [Fact]
    public void RawSnapshotRejectsWorkerStdoutEvenWhenBothPumpsReachedEof()
    {
        var data = Valid();
        var output = data.Output with
        {
            Stdout = new SupervisionOutputStreamReceipt(1, [0x2a], true, SupervisionOutputFailure.None),
            ReceivedBytes = data.Output.ReceivedBytes + 1,
        };
        Assert.True(output.Successful);

        Assert.Throws<InvalidOperationException>(() => Encode(data with { Output = output }));
    }

    [Fact]
    public void ACompleteJsonObjectWithoutItsFrameTerminatorDoesNotQualify()
    {
        var prefix = Encoding.UTF8.GetBytes(SupervisionN07OwnedCheckpointTests.Frame);

        Assert.Throws<InvalidOperationException>(() => LinuxN07FailureSettlement.RequirePrecleanupPrefix(prefix));
    }

    [Fact]
    public void CanceledOriginalTokenRejectsRawEncodingWithoutNewClock()
    {
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => Encode(Valid()).SerializePrivateStreams(cancelled.Token));
    }

    [Fact]
    public void ClosedRootLineRemainsBoundedAndNeverCreditsFailedServer()
    {
        var bytes = LinuxN07FailureEmitter.Encode(Encode(Valid()), new string('a', 64), TaskStatus.Faulted);
        Assert.InRange(bytes.Length, 1, LinuxN07FailureEmitter.MaximumJsonBytes);
        using var root = JsonDocument.Parse(bytes);
        Assert.False(root.RootElement.GetProperty("server").GetProperty("completed_successfully").GetBoolean());
        Assert.False(root.RootElement.GetProperty("native_authority").GetBoolean());
        Assert.False(root.RootElement.GetProperty("native_acceptance").GetBoolean());
        Assert.DoesNotContain("private-fatal-text-canary", Encoding.UTF8.GetString(bytes));
    }

    [Fact]
    public async Task FailureTransferWritesRawPairBeforeClosedRootFailure()
    {
        var settlement = Encode(Valid());
        var digest = new string('a', 64);
        using var destination = new StringWriter();

        await LinuxN07FailureEmitter.WriteFramesAsync(settlement, digest, TaskStatus.Faulted, destination, default);

        var raw = Encoding.UTF8.GetString(settlement.SerializePrivateStreams(default));
        var closed = Encoding.UTF8.GetString(LinuxN07FailureEmitter.Encode(settlement, digest, TaskStatus.Faulted));
        Assert.Equal(raw + destination.NewLine + closed + destination.NewLine, destination.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailureTransferRejectsWrongDigestOrUnjoinedServerBeforeWriting(bool invalidDigest)
    {
        var digest = new string(invalidDigest ? 'A' : 'a', 64);
        var status = invalidDigest ? TaskStatus.Faulted : TaskStatus.Running;
        using var destination = new StringWriter();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            LinuxN07FailureEmitter.WriteFramesAsync(Encode(Valid()), digest, status, destination, default));

        Assert.Empty(destination.ToString());
    }

    [Fact]
    public async Task CancellationAfterRawPairPreventsWritingClosedRootFailure()
    {
        var settlement = Encode(Valid());
        using var cleanup = new CancellationTokenSource();
        using var destination = new CancelAfterFirstLine(cleanup);

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            LinuxN07FailureEmitter.WriteFramesAsync(settlement, new string('a', 64), TaskStatus.Faulted, destination, cleanup.Token));

        Assert.Equal(cleanup.Token, error.CancellationToken);
        var raw = Encoding.UTF8.GetString(settlement.SerializePrivateStreams(default));
        Assert.Equal(raw + destination.NewLine, destination.ToString());
    }

    [Fact]
    public async Task CancelledCleanupRejectsNativeTransferBeforePublishing()
    {
        using var cleanup = new CancellationTokenSource();
        cleanup.Cancel();

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            LinuxN07FailureEmitter.WriteAsync(Encode(Valid()), new string('a', 64), TaskStatus.Faulted, cleanup.Token));

        Assert.Equal(cleanup.Token, error.CancellationToken);
    }

    private sealed class CancelAfterFirstLine(CancellationTokenSource owner) : StringWriter
    {
        public override async Task WriteLineAsync(ReadOnlyMemory<char> buffer, CancellationToken cancellationToken = default)
        {
            await base.WriteLineAsync(buffer, cancellationToken);
            owner.Cancel();
        }
    }
}
