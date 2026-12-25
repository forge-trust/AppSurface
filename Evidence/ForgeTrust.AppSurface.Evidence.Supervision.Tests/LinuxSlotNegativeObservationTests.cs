using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ForgeTrust.AppSurface.Evidence.Contracts;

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
        Assert.Throws<InvalidOperationException>(() => LinuxSlotNegativeObservation.EncodeJoinedOutput("N10", Output()));
        Assert.Throws<InvalidOperationException>(() => LinuxSlotNegativeObservation.EncodeJoinedOutput("N04", Output()));
        Assert.Throws<InvalidOperationException>(() => LinuxSlotNegativeObservation.EncodeJoinedOutput("N05", null!));
    }

    private const string BrokerOutput = "ASEVDOBS-READY:N04\nASEVDOBS-PEER:125\nASEVDOBS:Cleanup:Admission\n"
        + "ASEVD402: The protected broker identity changed. Fix: use an explicit mode and supported protected worker. See start-here/evidencehost.md.\n";

    [Fact]
    public async Task BrokerFailurePreservesTheJoinedPeerAndOriginalDiagnostic()
    {
        using var stream = new MemoryStream();
        var failure = await Assert.ThrowsAsync<EvidenceAdmissionException>(() =>
            EvidenceLinuxWorkerSupervisor.WriteControlRequestAsync(stream, 123, 125, new { op = "stop" }, default));
        Assert.Equal(0, stream.Length);
        var stderr = LinuxSlotNegativeObservation.BrokerReady + LinuxSlotNegativeObservation.BrokerPeerPrefix
            + "125\nASEVDOBS:Cleanup:Admission\n" + failure.Message + "\n";
        Assert.Equal(BrokerOutput, stderr);
        var output = Output(stderr);
        Assert.Equal("ASEVDOBS:Cleanup:Admission", LinuxObservationWorkerFailure.Read(output));
        using var raw = JsonDocument.Parse(LinuxSlotNegativeObservation.EncodeJoinedOutput("N04", output));
        Assert.Equal("issue779-n04-joined-worker-raw-v1", raw.RootElement.GetProperty("schema").GetString());
        Assert.Equal(Encoding.ASCII.GetBytes(BrokerOutput), raw.RootElement.GetProperty("stderr_base64").GetBytesFromBase64());
        Assert.Throws<InvalidOperationException>(() => LinuxSlotNegativeObservation.EncodeJoinedOutput("N07", output));
    }

    [Theory]
    [InlineData("125", "")]
    [InlineData("125", "0")]
    [InlineData("125", "0125")]
    [InlineData("125", " 125")]
    [InlineData("125", "2147483648")]
    [InlineData("125", "125\nASEVDOBS-PEER:125")]
    [InlineData("READY:N04", "READY:N03")]
    [InlineData("Cleanup:Admission", "Allocate:Io")]
    [InlineData("ASEVD402", "ASEVD409")]
    [InlineData(".\n", ".")]
    public void BrokerFailureRejectsIncompleteOrDifferentResults(string original, string replacement)
    {
        var stderr = BrokerOutput.Replace(original, replacement, StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => LinuxSlotNegativeObservation.EncodeJoinedOutput("N04", Output(stderr)));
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

    private static readonly LinuxRunAccountSnapshot Accounts = new(65010, 65011, 65012, 65013, 65014);

    [Theory]
    [InlineData("N04", null, 0)]
    [InlineData("N07", "replacement", 0)]
    [InlineData("N08", null, 2)]
    [InlineData("N09", "slot", 2)]
    public void CheckpointBindsTheOriginalParentAndExpectedSecondDirectory(string caseId, string? role, int signal)
    {
        foreach (var phase in new[] { "setup", "post_join" })
        {
            var bytes = LinuxSlotNegativeObservation.EncodeCheckpoint(caseId, phase, Accounts,
                Parent, role is null ? null : Slot, phase == "setup" ? 0 : signal);
            Assert.InRange(bytes.Length, 1, LinuxSlotNegativeObservation.MaximumInspectionBytes);
            using var document = JsonDocument.Parse(bytes);
            var frame = document.RootElement;
            Assert.Equal("issue779-slot-lifecycle-inspection-v1", frame.GetProperty("schema").GetString());
            Assert.Equal(caseId, frame.GetProperty("control").GetString());
            Assert.Equal(phase, frame.GetProperty("phase").GetString());
            Assert.Equal(phase == "setup" ? 0 : signal, frame.GetProperty("signal").GetInt32());
            Assert.Equal(new uint[] { 65010, 65011, 65012, 65013, 65014 }, frame.GetProperty("accounts").Deserialize<uint[]>());
            Assert.Equal(Parent.Inode, frame.GetProperty("parent").GetProperty("inode").GetUInt64());
            foreach (var name in new[] { "replacement", "slot" })
                if (name == role) Assert.Equal(Slot.Inode, frame.GetProperty(name).GetProperty("inode").GetUInt64());
                else Assert.Equal(JsonValueKind.Null, frame.GetProperty(name).ValueKind);
        }
    }

    [Fact]
    public void CheckpointRejectsUnknownPhasesAliasesAndUnboundDirectories()
    {
        static void Reject(string id, string phase, LinuxRunAccountSnapshot accounts, LinuxProtectedMetadata parent,
            LinuxProtectedMetadata? other, int signal = 0) => Assert.Throws<InvalidOperationException>(() =>
                LinuxSlotNegativeObservation.EncodeCheckpoint(id, phase, accounts, parent, other, signal));

        Reject("N04", "setup", Accounts, Parent, Slot);
        Reject("N04", "post_join", Accounts, Parent, null, 2);
        Reject("N05", "setup", Accounts, Parent, Slot);
        Reject("N07", "unknown", Accounts, Parent, Slot);
        Reject("N08", "setup", Accounts, Parent, Slot);
        Reject("N09", "post_join", Accounts, Parent, null, 2);
        Reject("N09", "post_join", Accounts, Parent, Slot);
        Reject("N08", "setup", Accounts, Parent, null, 2);
        Reject("N07", "post_join", Accounts, Parent, Slot, 2);
        Reject("N07", "setup", Accounts with { ResultsGid = Accounts.SubjectGid }, Parent, Slot);
        Reject("N07", "setup", Accounts, Parent, Parent);
        Reject("N09", "setup", Accounts, Parent, Slot with { DeviceMajor = 4 });
        Reject("N09", "setup", Accounts, Parent, Slot with { DeviceMinor = 9 });
        foreach (var invalid in new[] { Parent with { Inode = 0 }, Parent with { LinkCount = 0 },
                     Parent with { Uid = 0 }, Parent with { Gid = 0 }, Parent with { Mode = 0x41ff } })
        {
            Reject("N08", "setup", Accounts, invalid, null);
            Reject("N09", "post_join", Accounts, Parent, invalid, 2);
        }
    }

    [Fact]
    public void OnlyTheParentIdentityCheckCanQualifySubstitution()
    {
        var diagnostic = Allocation.Replace("CreateSlot", "CheckParentIdentity", StringComparison.Ordinal)
            .Replace(":17", ":null", StringComparison.Ordinal);
        var stderr = diagnostic + "\n" + LinuxSlotNegativeObservation.WorkerTerminal;
        using var raw = JsonDocument.Parse(LinuxSlotNegativeObservation.EncodeJoinedOutput("N07", Output(stderr)));
        Assert.Equal(Encoding.UTF8.GetBytes(stderr), raw.RootElement.GetProperty("stderr_base64").GetBytesFromBase64());
        foreach (var wrong in new[] { stderr.Replace("CheckParentIdentity", "OpenParent", StringComparison.Ordinal),
                     stderr.Replace(":null", ":17", StringComparison.Ordinal), Allocation + "\n" + LinuxSlotNegativeObservation.WorkerTerminal })
            Assert.Throws<InvalidOperationException>(() => LinuxSlotNegativeObservation.EncodeJoinedOutput("N07", Output(wrong)));
    }

    [Theory]
    [InlineData("N08", "BeforeAllocation", "None")]
    [InlineData("N09", "BeforeActivation", "Completed")]
    public void CallerCancellationRequiresTheOriginalPhaseAndClosedWorker(string id, string phase, string operation)
    {
        var first = Encoding.UTF8.GetString(LinuxAllocationCancellation.PhaseFrame(id));
        var allocation = JsonSerializer.Serialize(new
        {
            schema = "evidence-allocation-failure-v1",
            phase,
            operation,
            stageOutcome = "Cancelled",
            terminalCode = "CallerCancelled",
            errorClass = "Cancelled",
            nativeErrno = (int?)null
        });
        var close = $"ASEVDOBS-CLOSED:{id}\n";
        var stderr = first + allocation + "\nASEVDOBS:Allocate:Cancelled\n" + close
            + LinuxSlotNegativeObservation.AllocationRejected;
        using var raw = JsonDocument.Parse(LinuxSlotNegativeObservation.EncodeJoinedOutput(id, Output(stderr)));
        Assert.Equal(Encoding.UTF8.GetBytes(stderr), raw.RootElement.GetProperty("stderr_base64").GetBytesFromBase64());

        foreach (var wrong in new[] { stderr[first.Length..], first + stderr,
                     stderr.Replace(close, "", StringComparison.Ordinal), stderr.Replace(close, close + close, StringComparison.Ordinal),
                     stderr.Replace("CallerCancelled", "DeadlineExceeded", StringComparison.Ordinal),
                     stderr.Replace("Allocate:Cancelled", "Allocate:Io", StringComparison.Ordinal),
                     stderr.Replace(operation, "CreateSlot", StringComparison.Ordinal),
                     stderr.Replace("nativeErrno\":null", "nativeErrno\":0", StringComparison.Ordinal) })
            Assert.Throws<InvalidOperationException>(() => LinuxSlotNegativeObservation.EncodeJoinedOutput(id, Output(wrong)));
        Assert.Throws<InvalidOperationException>(() =>
            LinuxSlotNegativeObservation.EncodeJoinedOutput(id == "N08" ? "N09" : "N08", Output(stderr)));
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
