using System.Globalization;
using System.Text;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Testing;
using Microsoft.Win32.SafeHandles;

namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

/// <summary>
/// Portable proc grammar/continuity controls; these construct no retained live identity or admission.
/// </summary>
public sealed class LinuxProcessIdentityTests
{
    private static readonly Guid RunId = Guid.Parse("e65e3be5-0cc6-4d68-8fdc-33f172c8b510");
    private static readonly LinuxUnitName Worker = LinuxUnitName.Create(LinuxUnitRole.Worker, RunId);
    private static readonly LinuxUnitName Owner = LinuxUnitName.Create(LinuxUnitRole.Owner, RunId);

    [Fact]
    public void CancelledInspectionAllowsARecheckWhileNativeFailureIsPermanent()
    {
        var state = new LinuxProcessIdentity.InspectionLifetime();
        using var caller = new CancellationTokenSource();
        var interrupted = Assert.Throws<OperationCanceledException>(() => state.Recheck(caller.Token,
            (ref LinuxControlFailureStage _) => caller.Cancel()));
        Assert.Equal(caller.Token, interrupted.CancellationToken);
        Assert.Null(state.FirstFailure);

        var checks = 0;
        void Inspect(ref LinuxControlFailureStage stage)
        {
            checks++;
            stage = LinuxControlFailureStage.ProcessInitialContinuity;
            if (checks > 1) throw new IOException("private-canary");
        }
        state.Recheck(default, Inspect);
        Reject(() => state.Recheck(default, Inspect));
        Reject(() => state.Recheck(default, Inspect));
        Assert.Equal(2, checks);
        Assert.Equal(LinuxControlFailureStage.ProcessInitialContinuity, state.FirstFailure?.Stage);
        using var retained = new MemoryStream();
        state.Close([retained]);
        Assert.False(retained.CanRead);
    }

    [Fact]
    public void CloseFailureStillClosesRemainingDescriptorsAndRejectsFurtherInspection()
    {
        var state = new LinuxProcessIdentity.InspectionLifetime();
        using var retained = new MemoryStream();
        Reject(() => state.Close([retained, new FaultingCloser()]));
        Assert.False(retained.CanRead);
        state.Close([new FaultingCloser()]);
        Reject(() => state.Recheck(default, (ref LinuxControlFailureStage _) => Assert.Fail("Already closed")));
        Assert.Equal(LinuxControlFailureStage.ProcessState, state.FirstFailure?.Stage);
    }

    private sealed class FaultingCloser : IDisposable
    {
        public void Dispose() => throw new IOException();
    }

    [Fact]
    public void CompleteStatusRetainsAllFourIdsAndDetachesInput()
    {
        var bytes = Status();
        var ids = LinuxProcessData.ParseStatus(bytes);
        Array.Fill(bytes, (byte)0);
        Assert.Equal(new LinuxProcessIds(65010, 65010, 65010, 65010), ids.Uids);
        Assert.Equal(new LinuxProcessIds(65011, 65011, 65011, 65011), ids.Gids);
        Assert.True(ids.Uids.AllEqual(65010));
        Assert.False(ids.Gids.AllEqual(65010));
    }

    [Fact]
    public void TruncatedUtf8InUnusedProcessNamesDoesNotChangeStrictIdentityFields()
    {
        var ids = LinuxProcessData.ParseStatus(TruncateNameAtUtf8Boundary(Status()));
        var stat = LinuxProcessData.ParseStat(TruncateNameAtUtf8Boundary(Stat()));

        Assert.Equal(new LinuxProcessIds(65010, 65010, 65010, 65010), ids.Uids);
        Assert.Equal(new LinuxProcessIds(65011, 65011, 65011, 65011), ids.Gids);
        Assert.Equal(new LinuxProcessStat(123, 987654, 'S'), stat);

        var invalidUid = Status();
        var uidOffset = invalidUid.AsSpan().IndexOf(Bytes("65010"));
        Assert.True(uidOffset >= 0);
        invalidUid[uidOffset] = 0xff;
        Reject(() => LinuxProcessData.ParseStatus(invalidUid));
    }

    [Theory]
    [InlineData("Uid:\t65010 65010 65010 65010\n")]
    [InlineData("Gid:\t65011 65011 65011 65011\n")]
    [InlineData("UID:\t65010 65010 65010 65010\n")]
    [InlineData("gid:\t65011 65011 65011 65011\n")]
    public void DuplicateAndCaseAliasedIdentityRowsReject(string extra) =>
        Reject(() => LinuxProcessData.ParseStatus([.. Status(), .. Bytes(extra)]));

    [Fact]
    public void StatusAllowsHorizontalPaddingButDoesNotCountItAsAnotherId()
    {
        var ids = LinuxProcessData.ParseStatus(Status(uids: " 65010\t65010 65010 65010 \t"));
        Assert.True(ids.Uids.AllEqual(65010));
        Reject(() => LinuxProcessData.ParseStatus(Status(uids: "65010 65010 65010 \t")));
    }

    [Theory]
    [InlineData("65010 65010 65010")]
    [InlineData("65010 65010 65010 65010 65010")]
    [InlineData("-1 65010 65010 65010")]
    [InlineData("+65010 65010 65010 65010")]
    [InlineData("4294967296 65010 65010 65010")]
    [InlineData("65010.0 65010 65010 65010")]
    [InlineData("65010\u00a065010 65010 65010")]
    public void WrongTupleShapeOrNonDecimalIdsReject(string row) =>
        Reject(() => LinuxProcessData.ParseStatus(Status(uids: row)));

    [Theory]
    [InlineData("")]
    [InlineData("Uid:\t1 1 1 1\n")]
    [InlineData("Gid:\t1 1 1 1\n")]
    [InlineData("Uid:\t1 1 1 1\nGid:\t1 1 1 1")]
    [InlineData("Uid:\t1 1 1 1\r\nGid:\t1 1 1 1\n")]
    [InlineData("canary-without-a-field-separator\nUid:\t1 1 1 1\nGid:\t1 1 1 1\n")]
    public void MissingTruncatedOrMalformedStatusRejects(string text) =>
        Reject(() => LinuxProcessData.ParseStatus(Bytes(text)));

    [Fact]
    public void StatusCountsEncodedBytesBeforeDecodeAndBoundsRows()
    {
        var text = new StringBuilder(Encoding.UTF8.GetString(Status()));
        while (text.Length < LinuxProcessData.MaximumStatusBytes)
        {
            var remaining = LinuxProcessData.MaximumStatusBytes - text.Length;
            var size = Math.Min(8000, remaining);
            Assert.True(size >= 8);
            text.Append("Extra:\t").Append('x', size - 8).Append('\n');
        }
        var exact = Bytes(text.ToString());
        Assert.Equal(LinuxProcessData.MaximumStatusBytes, exact.Length);
        Assert.True(LinuxProcessData.ParseStatus(exact).Uids.AllEqual(65010));
        Reject(() => LinuxProcessData.ParseStatus([.. exact, (byte)'\n']));
        Reject(() => LinuxProcessData.ParseStatus([0xff, (byte)'\n']));
        Reject(() => LinuxProcessData.ParseStatus(Bytes("Uid:\t1 1 1 1\0\nGid:\t1 1 1 1\n")));
        Reject(() => LinuxProcessData.ParseStatus([.. Status(), .. Bytes(string.Concat(
            Enumerable.Repeat("Extra:\t0\n", 512)))]));
    }

    [Fact]
    public void StatUsesFinalClosingParenthesisAndAcceptsSignedUnrelatedFields()
    {
        var bytes = Stat(comm: "private-canary ) name ( nested )\nline", childUserTicks: "-1");
        var parsed = LinuxProcessData.ParseStat(bytes);
        Array.Fill(bytes, (byte)0);
        Assert.Equal(new LinuxProcessStat(123, 987654, 'S'), parsed);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("+123")]
    [InlineData("2147483648")]
    public void StatRejectsInvalidPid(string pid) =>
        Reject(() => LinuxProcessData.ParseStat(Bytes(Encoding.UTF8.GetString(Stat()).Replace("123 (", pid + " ("))));

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("+987654")]
    [InlineData("18446744073709551616")]
    [InlineData("canary")]
    public void StatRejectsWrongStartTime(string start) =>
        Reject(() => LinuxProcessData.ParseStat(Stat(start: start)));

    [Theory]
    [InlineData("")]
    [InlineData("123\n")]
    [InlineData("123 \n")]
    [InlineData("123 (worker\n")]
    [InlineData("123 (worker)\n")]
    [InlineData("123 (worker)\tS 0\n")]
    public void StatRequiresAnExplicitCommandBoundary(string text) =>
        Reject(() => LinuxProcessData.ParseStat(Bytes(text)));

    [Theory]
    [InlineData("?")]
    [InlineData("SS")]
    public void StatRequiresASingleKnownProcessState(string state) =>
        Reject(() => LinuxProcessData.ParseStat(Stat(state: state)));

    [Theory]
    [InlineData("-", "0")]
    [InlineData("-9223372036854775809", "0")]
    [InlineData("0", "18446744073709551616")]
    public void StatRejectsInvalidOrOverflowingUnrelatedFields(string childUserTicks, string rssLimit) =>
        Reject(() => LinuxProcessData.ParseStat(Stat(childUserTicks: childUserTicks, rssLimit: rssLimit)));

    [Theory]
    [InlineData("-9223372036854775808", "0")]
    [InlineData("0", "18446744073709551615")]
    public void StatAcceptsNumericBoundariesInOpaqueFields(string childUserTicks, string rssLimit)
    {
        var sample = LinuxProcessData.ParseStat(Stat(childUserTicks: childUserTicks, rssLimit: rssLimit));

        Assert.Equal(new LinuxProcessStat(123, 987654, 'S'), sample);
    }

    [Fact]
    public void StatRejectsIncompleteRecordAndMalformedTailWithoutEchoingComm()
    {
        var complete = Encoding.UTF8.GetString(Stat(comm: "private-canary"));
        Reject(() => LinuxProcessData.ParseStat(Bytes(complete[..^1])));
        Reject(() => LinuxProcessData.ParseStat(Bytes(complete[..complete.LastIndexOf(' ')] + "\n")));
        Reject(() => LinuxProcessData.ParseStat(Bytes(complete.Replace("(private-canary)", "private-canary)"))));
        Reject(() => LinuxProcessData.ParseStat(Bytes(complete.Replace(") S ", ") S  "))));
        Reject(() => LinuxProcessData.ParseStat(Bytes(complete.Replace(" 0 ", " not-numeric "))));
        Reject(() => LinuxProcessData.ParseStat(new byte[LinuxProcessData.MaximumStatBytes + 1]));
        Reject(() => LinuxProcessData.ParseStat([0xff, (byte)'\n']));
    }

    [Theory]
    [InlineData("")]
    [InlineData("0::/system.slice/worker.service")]
    [InlineData("1:name=systemd:/system.slice/worker.service\n")]
    [InlineData("0::/system.slice/worker.service\n0::/system.slice/worker.service\n")]
    [InlineData("0::/system.slice/worker.service\n1:cpu:/system.slice/worker.service\n")]
    [InlineData("0::/system.slice//worker.service\n")]
    [InlineData("0::/system.slice/../worker.service\n")]
    [InlineData("0::/system.slice/./worker.service\n")]
    [InlineData("0::/system.slice/canary:worker.service\n")]
    [InlineData("0::/system.slice/canary\\worker.service\n")]
    [InlineData("0::/system.slice/worker\t.service\n")]
    [InlineData("0::/system.slice/worker\u0001.service\n")]
    [InlineData("0::/system.slice/worker.service\r\n")]
    public void UnifiedCgroupRequiresOneCompleteCanonicalRow(string text) =>
        Reject(() => LinuxProcessData.ParseCgroup(Bytes(text)));

    [Fact]
    public void ValidWorkerTupleRequiresExactUnitAndEveryUidGidPosition()
    {
        var sample = Sample();
        LinuxProcessData.RequireExpected(sample, 123, 65010, 65011, Worker, LinuxProcessSamplingRole.Worker);
        foreach (var ids in new[]
        {
            new LinuxProcessIds(0, 65010, 65010, 65010), new LinuxProcessIds(65010, 0, 65010, 65010),
            new LinuxProcessIds(65010, 65010, 0, 65010), new LinuxProcessIds(65010, 65010, 65010, 0),
        })
            Reject(() => RequireWorker(sample with { Uids = ids }));
        foreach (var ids in new[]
        {
            new LinuxProcessIds(0, 65011, 65011, 65011), new LinuxProcessIds(65011, 0, 65011, 65011),
            new LinuxProcessIds(65011, 65011, 0, 65011), new LinuxProcessIds(65011, 65011, 65011, 0),
        })
            Reject(() => RequireWorker(sample with { Gids = ids }));
        Reject(() => RequireWorker(sample with { ControlGroup = sample.ControlGroup + "/child" }));
        Reject(() => RequireWorker(sample with { ControlGroup = "/system.slice/" + Owner.Value }));
        Reject(() => RequireWorker(sample with { Stat = sample.Stat with { Pid = 124 } }));
        Reject(() => RequireWorker(sample with { Stat = sample.Stat with { StartTimeTicks = 0 } }));
        Reject(() => LinuxProcessData.ParseCgroup(new byte[LinuxProcessData.MaximumCgroupBytes + 1]));
        Reject(() => LinuxProcessData.ParseCgroup([0xff, (byte)'\n']));
    }

    private static LinuxProcessSample OwnerSample()
    {
        var ids = LinuxProcessData.ParseStatus(Status("0 0 0 0", "0 0 0 0"));
        return Sample() with { Uids = ids.Uids, Gids = ids.Gids, ControlGroup = "/system.slice/" + Owner.Value };
    }

    [Fact]
    public void OwnerDeathDuringCleanupPermanentlyRejectsTheOriginalIdentity()
    {
        var owner = OwnerSample();
        var lifetime = new LinuxProcessIdentity.InspectionLifetime();
        var guard = new LinuxOwnerActivationFailureGuard();
        void Inspect(LinuxProcessSample sample) => lifetime.Recheck(default, (ref LinuxControlFailureStage stage) =>
            LinuxProcessData.RequireExpected(sample, 123, 0, 0, Owner, LinuxProcessSamplingRole.Owner, ref stage));

        // N13: the retained PID, start time and cgroup can all still match after death.
        Inspect(owner);
        var dead = owner with { Stat = owner.Stat with { State = 'Z' } };
        Reject(() => guard.RunRecheck(default, duringCleanup: true, () => Inspect(dead)));
        Assert.Equal(LinuxControlFailureStage.ProcessExpectedLiveState, lifetime.FirstFailure?.Stage);
        Assert.Throws<EvidenceAdmissionException>(guard.RequireOpenForWork);
        Assert.Throws<EvidenceAdmissionException>(guard.RequireOpenForCleanup);
        Reject(() => Inspect(owner));
    }

    [Fact]
    public void RootOwnerIsExplicitAndCannotBeSelectedAsWorker()
    {
        var owner = OwnerSample();
        LinuxProcessData.RequireExpected(owner, 123, 0, 0, Owner, LinuxProcessSamplingRole.Owner);
        Reject(() => LinuxProcessData.RequireExpected(owner, 123, 0, 0, Owner, LinuxProcessSamplingRole.Worker));
        Reject(() => LinuxProcessData.RequireExpected(owner, 123, 65010, 65011, Owner, LinuxProcessSamplingRole.Owner));
        Reject(() => LinuxProcessData.RequireSelection(123, 0, 65011, Owner, LinuxProcessSamplingRole.Owner));
        Reject(() => LinuxProcessData.RequireSelection(123, 0, 65011, Worker, LinuxProcessSamplingRole.Worker));
        Reject(() => LinuxProcessData.RequireSelection(123, 65010, 0, Worker, LinuxProcessSamplingRole.Worker));
        Reject(() => LinuxProcessData.RequireSelection(0, 65010, 65011, Worker, LinuxProcessSamplingRole.Worker));
        Reject(() => LinuxProcessData.RequireSelection(123, uint.MaxValue, 65011,
            Worker, LinuxProcessSamplingRole.Worker));
        Reject(() => LinuxProcessData.RequireSelection(123, 65010, uint.MaxValue,
            Worker, LinuxProcessSamplingRole.Worker));
        Reject(() => LinuxProcessData.RequireSelection(123, 65010, 65011,
            LinuxUnitName.Create(LinuxUnitRole.Producer, RunId), LinuxProcessSamplingRole.Worker));
        Reject(() => LinuxProcessData.RequireSelection(123, 65010, 65011, Worker, (LinuxProcessSamplingRole)42));
    }

    [Fact]
    public void SelectionRejectsPidOutsideLinuxPidRangeAndMissingUnit()
    {
        Reject(() => LinuxProcessData.RequireSelection((uint)int.MaxValue + 1, 65010, 65011,
            Worker, LinuxProcessSamplingRole.Worker));
        Reject(() => LinuxProcessData.RequireSelection(123, 65010, 65011,
            null!, LinuxProcessSamplingRole.Worker));
    }

    [Theory]
    [InlineData('Z')]
    [InlineData('X')]
    [InlineData('x')]
    [InlineData('?')]
    public void DeadOrUnknownStatesCannotSatisfyLiveSample(char state) =>
        Reject(() => RequireWorker(Sample() with { Stat = new LinuxProcessStat(123, 987654, state) }));

    [Fact]
    public void CoherentSamplesAllowSchedulingChangesButRejectReusedPidOrChangedIdsAndGroup()
    {
        var before = Sample();
        var after = before with { Stat = before.Stat with { State = 'R' } };
        RequireWorker(after);
        LinuxProcessData.RequireSameIdentity(before, after);
        Reject(() => LinuxProcessData.RequireSameIdentity(before, after with
        { Stat = after.Stat with { StartTimeTicks = after.Stat.StartTimeTicks + 1 } }));
        Reject(() => LinuxProcessData.RequireSameIdentity(before, after with { Stat = after.Stat with { Pid = 124 } }));
        Reject(() => LinuxProcessData.RequireSameIdentity(before, after with { Uids = new(1, 1, 1, 1) }));
        Reject(() => LinuxProcessData.RequireSameIdentity(before, after with { Gids = new(1, 1, 1, 1) }));
        Reject(() => LinuxProcessData.RequireSameIdentity(before,
            after with { ControlGroup = before.ControlGroup + "/child" }));
    }

    [Fact]
    public void TwoStatReadsRequireTheSamePidAndStartTimeButAllowSchedulingChanges()
    {
        var first = new LinuxProcessStat(123, 987654, 'S');
        LinuxProcessData.RequireStatReadContinuity(first, first with { State = 'R' });

        Reject(() => LinuxProcessData.RequireStatReadContinuity(first, first with { Pid = 124 }));
        Reject(() => LinuxProcessData.RequireStatReadContinuity(first, first with { StartTimeTicks = 987655 }));
    }

    [Theory]
    [InlineData(true, 0x81a4)]
    [InlineData(false, 0x416d)]
    public void ProcNodeTypeRejectsTheOtherSampledFileOrDirectoryKind(bool directory, int mode)
    {
        var error = Assert.Throws<EvidenceAdmissionException>(() =>
            LinuxProcessData.RequireProcNodeType((ushort)mode, directory));

        Assert.Equal("ASEVD402", error.Code);
        Assert.Null(error.InnerException);
    }

    [Fact]
    public void ProcNodeAcceptsRegularFilesAndDirectoriesWithoutConstrainingPermissions()
    {
        LinuxProcessData.RequireProcNodeType(0x41c0, directory: true);
        LinuxProcessData.RequireProcNodeType(0x81a4, directory: false);
        LinuxProcessData.RequireProcInode(1);
        Reject(() => LinuxProcessData.RequireProcInode(0));
    }

    [Fact]
    public void ReadRoundSamplesBoundedProcRecordsIntoDetachedFacts()
    {
        using var status = OpenSample(Status());
        using var stat = OpenSample(Stat());
        using var cgroup = OpenSample(Bytes("0::/system.slice/" + Worker.Value + "\n"));
        SafeFileHandle[] handles =
        [
            status.SafeFileHandle,
            status.SafeFileHandle,
            status.SafeFileHandle,
            stat.SafeFileHandle,
            cgroup.SafeFileHandle,
        ];
        var stage = LinuxControlFailureStage.Unknown;

        var sample = LinuxProcessIdentity.ReadRound(handles, CancellationToken.None, ref stage);

        Assert.Equal(Sample(), sample);
        Assert.Equal(LinuxControlFailureStage.ProcessReadContinuity, stage);
    }

    [Fact]
    public void ReadRoundReportsTheFailedProcRecordCheckpointWithoutLeakingInput()
    {
        using var status = OpenSample(Status());
        using var stat = OpenSample(Stat());
        using var cgroup = OpenSample(Bytes("0::/system.slice/../private-canary\n"));
        SafeFileHandle[] handles =
        [
            status.SafeFileHandle,
            status.SafeFileHandle,
            status.SafeFileHandle,
            stat.SafeFileHandle,
            cgroup.SafeFileHandle,
        ];
        var stage = LinuxControlFailureStage.Unknown;
        EvidenceAdmissionException? failure = null;

        try
        {
            LinuxProcessIdentity.ReadRound(handles, CancellationToken.None, ref stage);
        }
        catch (EvidenceAdmissionException error)
        {
            failure = error;
        }

        var rejected = failure ?? throw new InvalidOperationException("Malformed cgroup data unexpectedly passed.");
        Assert.Equal("ASEVD402", rejected.Code);
        Assert.Null(rejected.InnerException);
        Assert.DoesNotContain("private-canary", rejected.ToString(), StringComparison.Ordinal);
        Assert.Equal(LinuxControlFailureStage.ProcessCgroupParse, stage);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(LinuxProcessData.MaximumStatBytes - 1)]
    [InlineData(LinuxProcessData.MaximumStatBytes)]
    public void PositionalReadReturnsEveryByteThroughEofAtOrBelowLimit(int length)
    {
        var expected = new byte[length];
        for (var index = 0; index < expected.Length; index++)
            expected[index] = (byte)(index % 251);
        using var file = OpenSample();
        file.Write(expected);
        file.Flush();

        var read = LinuxProcessIdentity.ReadBounded(file.SafeFileHandle, LinuxProcessData.MaximumStatBytes,
            CancellationToken.None);

        Assert.Equal(expected, read);
        Assert.Equal(length, file.Position);
    }

    [Fact]
    public void PositionalReadRejectsTheFirstByteBeyondTheLimit()
    {
        using var file = OpenSample();
        file.SetLength(LinuxProcessData.MaximumStatBytes + 1);

        Reject(() => LinuxProcessIdentity.ReadBounded(file.SafeFileHandle,
            LinuxProcessData.MaximumStatBytes, CancellationToken.None));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(LinuxProcessData.MaximumStatusBytes + 1)]
    [InlineData(int.MaxValue)]
    public void PositionalReadRejectsAnInvalidLimitBeforeAllocatingOrReading(int maximum)
    {
        using var handle = new SafeFileHandle(new IntPtr(-1), ownsHandle: false);

        Assert.Throws<ArgumentOutOfRangeException>("maximum", () =>
            LinuxProcessIdentity.ReadBounded(handle, maximum, CancellationToken.None));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CancelledCapturePreservesTheOriginalTokenBeforeSampling(bool owner)
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var pid = (uint)Environment.ProcessId;

        var error = Assert.ThrowsAny<OperationCanceledException>(() => owner
            ? LinuxProcessIdentity.CaptureOwner(pid, Owner, cancellation.Token)
            : LinuxProcessIdentity.CaptureWorker(pid, 65010, 65011, Worker, cancellation.Token));

        Assert.Equal(cancellation.Token, error.CancellationToken);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void InvalidCaptureSelectionIsSanitizedAtTheNativeBoundary(bool owner)
    {
        var error = Assert.Throws<EvidenceAdmissionException>(() => owner
            ? LinuxProcessIdentity.CaptureOwner(0, Owner, CancellationToken.None)
            : LinuxProcessIdentity.CaptureWorker(0, 65010, 65011, Worker, CancellationToken.None));

        Assert.Equal("ASEVD402", error.Code);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain("private-canary", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void CancelledReadPreservesTheOriginalTokenWithoutReadingTheDescriptor()
    {
        using var handle = new SafeFileHandle(new IntPtr(-1), ownsHandle: false);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var error = Assert.ThrowsAny<OperationCanceledException>(() =>
            LinuxProcessIdentity.ReadBounded(handle, LinuxProcessData.MaximumStatBytes, cancellation.Token));

        Assert.Equal(cancellation.Token, error.CancellationToken);
    }

    private static FileStream OpenSample() =>
        new(TestPathUtils.PathUnder(Path.GetTempPath(), "appsurface-proc-sample-" + Guid.NewGuid().ToString("N")),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, bufferSize: 4096, FileOptions.DeleteOnClose);

    private static FileStream OpenSample(byte[] contents)
    {
        var file = OpenSample();
        file.Write(contents);
        file.Flush();
        return file;
    }

    private static void RequireWorker(LinuxProcessSample sample) =>
        LinuxProcessData.RequireExpected(sample, 123, 65010, 65011, Worker, LinuxProcessSamplingRole.Worker);

    private static LinuxProcessSample Sample()
    {
        var ids = LinuxProcessData.ParseStatus(Status());
        return new(LinuxProcessData.ParseStat(Stat()), ids.Uids, ids.Gids,
            LinuxProcessData.ParseCgroup(Bytes("0::/system.slice/" + Worker.Value + "\n")));
    }

    private static byte[] Status(string uids = "65010 65010 65010 65010", string gids = "65011 65011 65011 65011") =>
        Bytes("Name:\tdotnet\nState:\tS (sleeping)\nUid:\t" + uids + "\nGid:\t" + gids + "\nGroups:\t\n");

    private static byte[] Stat(string comm = "dotnet", string start = "987654", string state = "S",
        string childUserTicks = "0", string rssLimit = "0")
    {
        var fields = Enumerable.Repeat("0", 50).ToArray();
        fields[0] = state;
        fields[13] = childUserTicks; // Field 16, cutime (%ld).
        fields[19] = start;
        fields[22] = rssLimit; // Field 25, rsslim (%lu).
        return Bytes(123u.ToString(CultureInfo.InvariantCulture)
            + " (" + comm + ") " + string.Join(' ', fields) + "\n");
    }

    private static byte[] TruncateNameAtUtf8Boundary(byte[] record)
    {
        var name = Bytes("dotnet");
        var offset = record.AsSpan().IndexOf(name);
        Assert.True(offset >= 0);
        var truncated = new byte[record.Length - name.Length + 1];
        record.AsSpan(0, offset).CopyTo(truncated);
        truncated[offset] = 0xc3;
        record.AsSpan(offset + name.Length).CopyTo(truncated.AsSpan(offset + 1));
        return truncated;
    }

    private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);
    private static void Reject(Action action)
    {
        var error = Assert.Throws<EvidenceAdmissionException>(action);
        Assert.Equal("ASEVD402", error.Code);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain("canary", error.ToString());
    }
}
