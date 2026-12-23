using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

/// <summary>Detached codecs only; fixture metadata and stream bytes create no Linux owner or admission.</summary>
public sealed class LinuxSlotNegativeObservationTests
{
    private const string Allocation = "{\"schema\":\"evidence-allocation-failure-v1\",\"phase\":\"Allocation\",\"operation\":\"CreateSlot\",\"stageOutcome\":\"Failed\",\"terminalCode\":\"StageFailed\",\"errorClass\":\"Io\",\"nativeErrno\":17}";
    private static readonly LinuxProtectedMetadata Parent = new(8, 1, 100, 65010, 65011, 0x41c0, 2, 64, 0, 0, 0, 0);
    private static readonly LinuxProtectedMetadata Slot = Parent with { Inode = 101 };
    private static readonly LinuxProtectedMetadata Sentinel = Parent with { Inode = 102, Mode = 0x8180, LinkCount = 1, Length = 28 };
    private static readonly LinuxProtectedMetadata Target = Parent with { Inode = 103, Uid = 65012, Gid = 65014, Mode = 0x41c8 };
    private static readonly LinuxProtectedMetadata Link = Parent with { Inode = 104, Uid = 0, Gid = 0, Mode = 0xa1ff, LinkCount = 1, Length = 14 };

    [Theory]
    [InlineData("N05", "setup")]
    [InlineData("N05", "post_join")]
    [InlineData("N06", "setup")]
    [InlineData("N06", "post_join")]
    public void FixedInspectionIsBoundedAndCarriesObservedObjectsOnly(string caseId, string phase)
    {
        var bytes = Inspection(caseId, phase);
        Assert.InRange(bytes.Length, 1, 1024);
        using var json = JsonDocument.Parse(bytes);
        Assert.Equal(phase, json.RootElement.GetProperty("phase").GetString());
        Assert.Equal(100UL, json.RootElement.GetProperty("parent").GetProperty("inode").GetUInt64());
        Assert.False(json.RootElement.TryGetProperty("native_authority", out _));
        Assert.False(json.RootElement.TryGetProperty("native_acceptance", out _));
    }

    [Theory]
    [InlineData("N01", "setup")]
    [InlineData("N05", "changed")]
    [InlineData("n05", "setup")]
    public void InspectionRejectsOpenCaseOrPhase(string caseId, string phase) =>
        Assert.Throws<InvalidOperationException>(() => Inspection(caseId, phase));

    [Fact]
    public void InspectionRejectsMissingIdentityPolicyAndDigest()
    {
        foreach (var parent in new[] { Parent with { Inode = 0 }, Parent with { Uid = 0 }, Parent with { Gid = 0 }, Parent with { Mode = 0x41ff } })
            Assert.Throws<InvalidOperationException>(() => LinuxSlotNegativeObservation.EncodeInspection("N05", "setup", parent, Slot, Sentinel, new('a', 64)));
        LinuxProtectedMetadata[] invalidSlots =
        [
            Slot with { Inode = 0 },
            Slot with { Inode = Parent.Inode },
            Slot with { Mode = 0x41c8 },
            Slot with { Uid = Target.Uid },
            Slot with { Gid = Target.Gid },
        ];
        foreach (var slot in invalidSlots)
            Assert.Throws<InvalidOperationException>(() =>
                LinuxSlotNegativeObservation.EncodeInspection("N05", "setup", Parent, slot, Sentinel, new('a', 64)));

        LinuxProtectedMetadata[] invalidSentinels =
        [
            Sentinel with { Inode = 0 },
            Sentinel with { LinkCount = 2 },
            Sentinel with { Length = 0 },
            Sentinel with { Length = 129 },
            Sentinel with { Mode = 0x8184 },
            Sentinel with { Uid = 0 },
            Sentinel with { Gid = 0 },
        ];
        foreach (var sentinel in invalidSentinels)
            Assert.Throws<InvalidOperationException>(() =>
                LinuxSlotNegativeObservation.EncodeInspection("N05", "setup", Parent, Slot, sentinel, new('a', 64)));
        Assert.Throws<InvalidOperationException>(() => LinuxSlotNegativeObservation.EncodeInspection(
            "N06", "setup", Parent, Link, Sentinel with { Uid = 0, Gid = 0 }, "canary", Target));
        Assert.Throws<InvalidOperationException>(() => LinuxSlotNegativeObservation.EncodeInspection("N05", "setup", Parent, Slot, Sentinel, new('a', 64), Target));
        Assert.Throws<InvalidOperationException>(() => LinuxSlotNegativeObservation.EncodeInspection("N06", "setup", Parent, Link with { Length = 13 }, Sentinel with { Uid = 0, Gid = 0 }, new('a', 64), Target));
    }

    [Fact]
    public void SymlinkInspectionRejectsUnboundTargetAndOwnershipFacts()
    {
        var rootSentinel = Sentinel with { Uid = 0, Gid = 0 };
        var digest = new string('a', 64);
        LinuxProtectedMetadata?[] invalidTargets =
        [
            null,
            Target with { Inode = 0 },
            Target with { Mode = 0x41c0 },
            Target with { Uid = 0 },
            Target with { Gid = 0 },
        ];
        foreach (var target in invalidTargets)
            Assert.Throws<InvalidOperationException>(() =>
                LinuxSlotNegativeObservation.EncodeInspection("N06", "post_join", Parent, Link, rootSentinel, digest, target));

        LinuxProtectedMetadata[] invalidLinks =
        [
            Link with { Mode = 0x41c0 },
            Link with { Uid = Parent.Uid },
            Link with { Gid = Parent.Gid },
            Link with { LinkCount = 2 },
        ];
        foreach (var link in invalidLinks)
            Assert.Throws<InvalidOperationException>(() =>
                LinuxSlotNegativeObservation.EncodeInspection("N06", "post_join", Parent, link, rootSentinel, digest, Target));

        foreach (var sentinel in new[] { rootSentinel with { Uid = Parent.Uid }, rootSentinel with { Gid = Parent.Gid } })
            Assert.Throws<InvalidOperationException>(() =>
                LinuxSlotNegativeObservation.EncodeInspection("N06", "post_join", Parent, Link, sentinel, digest, Target));
    }

    [Theory]
    [InlineData('0')]
    [InlineData('9')]
    [InlineData('f')]
    public void InspectionPreservesCanonicalDigestBoundaries(char digit)
    {
        var digest = new string(digit, 64);
        using var inspection = JsonDocument.Parse(LinuxSlotNegativeObservation.EncodeInspection(
            "N05", "post_join", Parent, Slot, Sentinel, digest));
        Assert.Equal(digest, inspection.RootElement.GetProperty("sha256").GetString());
    }

    [Theory]
    [InlineData('/')]
    [InlineData(':')]
    [InlineData('A')]
    [InlineData('g')]
    public void InspectionRejectsNoncanonicalDigestCharactersAtFixedLength(char digit) =>
        Assert.Throws<InvalidOperationException>(() => LinuxSlotNegativeObservation.EncodeInspection(
            "N05", "post_join", Parent, Slot, Sentinel, new string(digit, 64)));

    [Theory]
    [InlineData("N05")]
    [InlineData("N06")]
    public void JoinedOutputPreservesExactRawFailureWithoutAuthority(string caseId)
    {
        var stderr = Allocation + "\n" + LinuxSlotNegativeObservation.WorkerTerminal;
        using var raw = JsonDocument.Parse(LinuxSlotNegativeObservation.EncodeJoinedOutput(caseId, Output(stderr)));
        Assert.Equal($"issue779-{caseId.ToLowerInvariant()}-joined-worker-raw-v1", raw.RootElement.GetProperty("schema").GetString());
        Assert.False(raw.RootElement.GetProperty("native_authority").GetBoolean());
        Assert.Empty(raw.RootElement.GetProperty("stdout_base64").GetBytesFromBase64());
        Assert.Equal(Encoding.UTF8.GetBytes(stderr), raw.RootElement.GetProperty("stderr_base64").GetBytesFromBase64());
    }

    [Theory]
    [InlineData("missing-eof")]
    [InlineData("pump-error")]
    [InlineData("count-mismatch")]
    [InlineData("quota")]
    [InlineData("signal-error")]
    [InlineData("truncated")]
    [InlineData("nonempty-stdout")]
    [InlineData("inconsistent-stdout")]
    [InlineData("missing-stdout-prefix")]
    [InlineData("missing-stderr-prefix")]
    [InlineData("empty-stderr")]
    [InlineData("oversized-stderr")]
    public void IncompleteOrFailedStreamIsNeverCredited(string defect)
    {
        var output = Output();
        output = defect switch
        {
            "missing-eof" => output with { Stderr = output.Stderr with { EndOfStream = false } },
            "pump-error" => output with { Failure = SupervisionOutputFailure.ReadFailed },
            "count-mismatch" => output with { ReceivedBytes = output.ReceivedBytes + 1 },
            "quota" => output with { QuotaExceeded = true },
            "signal-error" => output with { StopSignalFailed = true },
            "truncated" => output with { Stderr = output.Stderr with { Prefix = output.Stderr.Prefix.RemoveAt(0) } },
            "nonempty-stdout" => output with { Stdout = new(1, [1], true, SupervisionOutputFailure.None), ReceivedBytes = output.ReceivedBytes + 1 },
            "inconsistent-stdout" => output with { Stdout = output.Stdout with { Prefix = [1] } },
            "missing-stdout-prefix" => output with { Stdout = output.Stdout with { Prefix = default } },
            "missing-stderr-prefix" => output with { Stderr = output.Stderr with { Prefix = default } },
            "empty-stderr" => Output(string.Empty),
            "oversized-stderr" => Output(new string('x', LinuxSlotNegativeObservation.MaximumWorkerBytes + 1)),
            _ => throw new ArgumentOutOfRangeException(nameof(defect)),
        };
        Assert.Throws<InvalidOperationException>(() => LinuxSlotNegativeObservation.EncodeJoinedOutput("N05", output));
    }

    [Fact]
    public void JoinedOutputRequiresASelectedSlotCaseAndAReceipt()
    {
        Assert.Throws<InvalidOperationException>(() => LinuxSlotNegativeObservation.EncodeJoinedOutput("N04", Output()));
        Assert.Throws<InvalidOperationException>(() => LinuxSlotNegativeObservation.EncodeJoinedOutput("N05", null!));
    }

    [Theory]
    [InlineData("missing-delimiter")]
    [InlineData("overlong-first-line")]
    [InlineData("carriage-return")]
    [InlineData("nonobject")]
    public void JoinedOutputRequiresBoundedLineFramingAndAnAllocationObject(string defect)
    {
        var stderr = defect switch
        {
            "missing-delimiter" => Allocation,
            "overlong-first-line" => new string(' ', 1024) + Allocation + "\n" + LinuxSlotNegativeObservation.WorkerTerminal,
            "carriage-return" => Allocation + "\r\n" + LinuxSlotNegativeObservation.WorkerTerminal,
            "nonobject" => "[]\n" + LinuxSlotNegativeObservation.WorkerTerminal,
            _ => throw new ArgumentOutOfRangeException(nameof(defect)),
        };

        var error = Assert.Throws<InvalidOperationException>(() =>
            LinuxSlotNegativeObservation.EncodeJoinedOutput("N05", Output(stderr)));
        Assert.Equal("ASEVD410: Private slot observation rejected.", error.Message);
        Assert.Null(error.InnerException);
    }

    [Theory]
    [InlineData("wrong-operation")]
    [InlineData("duplicate")]
    [InlineData("duplicate-replacing-field")]
    [InlineData("unknown-replacing-field")]
    [InlineData("extra")]
    [InlineData("wrong-terminal")]
    [InlineData("malformed")]
    [InlineData("wrong-errno")]
    public void MalformedOrDifferentFailureCannotSubstituteForAllocatorRejection(string defect)
    {
        var allocation = defect switch
        {
            "wrong-operation" => Allocation.Replace("CreateSlot", "OpenSlot", StringComparison.Ordinal),
            "duplicate" => Allocation.Replace("{", "{\"schema\":\"canary\",", StringComparison.Ordinal),
            "extra" => Allocation.Replace("{", "{\"canary\":true,", StringComparison.Ordinal),
            "malformed" => "canary-private-path",
            "wrong-errno" => Allocation.Replace("17", "0", StringComparison.Ordinal),
            "duplicate-replacing-field" => Allocation.Replace("\"phase\"", "\"schema\"", StringComparison.Ordinal),
            "unknown-replacing-field" => Allocation.Replace("\"phase\"", "\"other\"", StringComparison.Ordinal),
            "wrong-terminal" => Allocation,
            _ => throw new ArgumentOutOfRangeException(nameof(defect)),
        };
        var terminal = defect == "wrong-terminal" ? "ASEVD402: canary\n" : LinuxSlotNegativeObservation.WorkerTerminal;
        var error = Assert.Throws<InvalidOperationException>(() => LinuxSlotNegativeObservation.EncodeJoinedOutput("N06", Output(allocation + "\n" + terminal)));
        Assert.Null(error.InnerException);
        Assert.DoesNotContain("canary", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("schema", "\"unrecognized\"")]
    [InlineData("phase", "\"Activation\"")]
    [InlineData("stageOutcome", "\"Passed\"")]
    [InlineData("terminalCode", "\"DeadlineExceeded\"")]
    [InlineData("errorClass", "\"InvalidInput\"")]
    [InlineData("nativeErrno", "false")]
    [InlineData("nativeErrno", "13")]
    [InlineData("nativeErrno", "null")]
    [InlineData("nativeErrno", "2147483648")]
    public void JoinedOutputRejectsOtherFailureShapesDespiteAValidTerminalLine(string field, string value)
    {
        var allocation = JsonNode.Parse(Allocation)!.AsObject();
        allocation[field] = JsonNode.Parse(value);
        var receipt = Output(allocation.ToJsonString() + "\n" + LinuxSlotNegativeObservation.WorkerTerminal);

        var error = Assert.Throws<InvalidOperationException>(() =>
            LinuxSlotNegativeObservation.EncodeJoinedOutput("N06", receipt));

        Assert.Equal("ASEVD410: Private slot observation rejected.", error.Message);
        Assert.Null(error.InnerException);
    }

    private static byte[] Inspection(string caseId, string phase) =>
        LinuxSlotNegativeObservation.EncodeInspection(caseId, phase, Parent, caseId == "N06" ? Link : Slot,
            caseId == "N06" ? Sentinel with { Uid = 0, Gid = 0 } : Sentinel, new('a', 64), caseId == "N06" ? Target : null);

    private static SupervisionOutputReceipt Output(string? content = null)
    {
        var bytes = Encoding.UTF8.GetBytes(content ?? Allocation + "\n" + LinuxSlotNegativeObservation.WorkerTerminal);
        return new(new(0, [], true, SupervisionOutputFailure.None),
            new(bytes.Length, bytes.ToImmutableArray(), true, SupervisionOutputFailure.None), bytes.Length,
            65536, SupervisionOutputFailure.None, false, false);
    }
}
