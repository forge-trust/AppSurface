using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using ForgeTrust.AppSurface.Evidence.Contracts;
using LinuxResourceLimit = ForgeTrust.AppSurface.Evidence.Supervision.LinuxProtectedDeployment.LinuxResourceLimit;

namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

/// <summary>Metadata and kernel-record grammar controls; these tests issue no retained deployment or admission.</summary>
public sealed class LinuxProtectedDeploymentTests
{
    [Fact]
    public void CancelledOpenPreservesCallerTokenBeforeOpeningProtectedInput()
    {
        using var caller = new CancellationTokenSource();
        caller.Cancel();

        var cancellation = Assert.Throws<OperationCanceledException>(() =>
            EvidenceProtectedLaunchInput.Open("/run/protected/input.json", caller.Token));

        Assert.Equal(caller.Token, cancellation.CancellationToken);
    }

    [Fact]
    public void ProtectedInputClosesOnlyOnceAndRejectsFurtherReads()
    {
        var deadline = new LinuxInputDeadline(TimeProvider.System.GetTimestamp(), TimeSpan.FromMinutes(1));
        var lifetime = new EvidenceProtectedLaunchInput.Lifetime(deadline);
        Assert.Equal(deadline, lifetime.Deadline);
        Assert.InRange(lifetime.Remaining, TimeSpan.FromTicks(1), deadline.Allowance);
        Assert.True(lifetime.TryClose());
        Assert.Throws<EvidenceAdmissionException>(() => lifetime.Remaining);
        Assert.False(lifetime.TryClose());
    }

    [Fact]
    public void ExpiredInputStaysRejectedAndCanStillClose()
    {
        var elapsed = new LinuxInputDeadline(0, TimeSpan.FromTicks(1));
        var lifetime = new EvidenceProtectedLaunchInput.Lifetime(elapsed);
        Assert.Throws<EvidenceAdmissionException>(() => lifetime.Remaining);
        Assert.Throws<EvidenceAdmissionException>(() => lifetime.Remaining);
        Assert.True(lifetime.TryClose());
        Assert.Throws<EvidenceAdmissionException>(() => LinuxProtectedDeployment.RequireDigest("measured", null));
    }

    [Fact]
    public void LastChildMustFitBothTheNodeAndUtf8Budgets()
    {
        var prefix = string.Concat(Enumerable.Repeat(new string('a', 255) + "/", 15));
        var name = new string('é', 128);
        var last = LinuxProtectedDeployment.MaximumNodes - 1;
        Assert.Equal(prefix + name, LinuxProtectedDeployment.ChildName(last, prefix, name));
        Assert.Throws<EvidenceAdmissionException>(() => LinuxProtectedDeployment.ChildName(last, prefix, name + "x"));
        Assert.Throws<EvidenceAdmissionException>(() => LinuxProtectedDeployment.ChildName(last + 1, "", "x"));
    }

    [Fact]
    public void SufficientDescriptorLimitIsReadOnceAndNeverLowered()
    {
        var reads = 0;
        int Read(int resource, out LinuxResourceLimit sample)
        {
            Assert.Equal(7, resource); // RLIMIT_NOFILE on Linux x64.
            reads++;
            sample = new() { Current = 32_768, Maximum = 65_536 };
            return 0;
        }

        LinuxProtectedDeployment.ApplyOpenFileLimit(Read,
            (int _, in LinuxResourceLimit _) => throw new InvalidOperationException("Unexpected setrlimit"));
        Assert.Equal(1, reads);
    }

    [Theory]
    [InlineData("initial read", 1, 0)]
    [InlineData("hard limit too low", 1, 0)]
    [InlineData("write", 1, 1)]
    [InlineData("second read", 2, 1)]
    [InlineData("soft limit unchanged", 2, 1)]
    [InlineData("hard limit changed", 2, 1)]
    [InlineData(null, 2, 1)]
    public void DescriptorIncreaseRequiresSuccessfulReadbackAndAnUnchangedHardLimit(
        string? failure, int expectedReads, int expectedWrites)
    {
        const ulong hard = 65_536;
        var reads = 0;
        var writes = 0;
        int Read(int resource, out LinuxResourceLimit sample)
        {
            Assert.Equal(7, resource);
            reads++;
            if (reads == 1)
            {
                sample = new() { Current = 1024, Maximum = failure == "hard limit too low" ? 4096UL : hard };
                return failure == "initial read" ? -1 : 0;
            }

            Assert.Equal(1, writes);
            sample = new()
            {
                Current = failure == "soft limit unchanged" ? 1024UL : LinuxProtectedDeployment.MinimumOpenFileSoftLimit,
                Maximum = failure == "hard limit changed" ? hard - 1 : hard,
            };
            return failure == "second read" ? -1 : 0;
        }

        int Write(int resource, in LinuxResourceLimit requested)
        {
            Assert.Equal(7, resource);
            Assert.Equal(1, reads);
            Assert.Equal(LinuxProtectedDeployment.MinimumOpenFileSoftLimit, requested.Current);
            Assert.Equal(hard, requested.Maximum);
            writes++;
            return failure == "write" ? -1 : 0;
        }

        if (failure is null)
            LinuxProtectedDeployment.ApplyOpenFileLimit(Read, Write);
        else
            Assert.Equal("ASEVD402", Assert.Throws<EvidenceAdmissionException>(() =>
                LinuxProtectedDeployment.ApplyOpenFileLimit(Read, Write)).Code);
        Assert.Equal(expectedReads, reads);
        Assert.Equal(expectedWrites, writes);
    }

    [Fact]
    public void OpenFileSoftLimitPlanFitsTwoTreesWithinTheExistingHardLimit()
    {
        var required = LinuxProtectedDeployment.MinimumOpenFileSoftLimit;

        Assert.Equal(18_946UL, required);
        Assert.Null(LinuxProtectedDeployment.RequiredOpenFileSoftLimitIncrease(required, required));
        Assert.Null(LinuxProtectedDeployment.RequiredOpenFileSoftLimitIncrease(required + 1, ulong.MaxValue));
        Assert.Equal((ulong?)required, LinuxProtectedDeployment.RequiredOpenFileSoftLimitIncrease(1024, required));
        Assert.Throws<EvidenceAdmissionException>(() =>
            LinuxProtectedDeployment.RequiredOpenFileSoftLimitIncrease(1024, required - 1));
        Assert.Throws<EvidenceAdmissionException>(() =>
            LinuxProtectedDeployment.RequiredOpenFileSoftLimitIncrease(required + 1, required));
    }

    [Fact]
    public void TreeBudgetRejectsOverflowBeforeChargingTheNextFile()
    {
        const long limit = 1L << 30;
        Assert.Equal(limit, LinuxProtectedDeployment.CountFile(limit - 1, 1));
        Assert.Throws<EvidenceAdmissionException>(() => LinuxProtectedDeployment.CountFile(limit, 1));
        Assert.Throws<EvidenceAdmissionException>(() => LinuxProtectedDeployment.CountFile(1, ulong.MaxValue));
        Assert.Throws<EvidenceAdmissionException>(() => LinuxProtectedDeployment.CountFile(-1, 1));
        Assert.Throws<EvidenceAdmissionException>(() => LinuxProtectedDeployment.CountFile(limit + 1, 1));
    }

    [Fact]
    public void InventoriedToolMustRemainExecutableForAllIdentities()
    {
        var tool = File() with { Mode = 0x81ed };
        LinuxProtectedDeployment.RequireExecutable(tool);
        foreach (var mask in new[] { 0x40, 0x08, 0x01 })
        {
            var changed = tool with { Mode = (ushort)(tool.Mode & ~mask) };
            Assert.Throws<EvidenceAdmissionException>(() => LinuxProtectedDeployment.RequireExecutable(changed));
            var error = Assert.Throws<EvidenceAdmissionException>(() =>
                changed.RequireSameObject(tool, LinuxProtectedDeployment.InvalidDeployment));
            Assert.Equal("ASEVD402", error.Code);
        }
    }

    [Fact]
    public void StatxSamplePreservesIdentityPermissionsAndBothTimestamps()
    {
        // The Linux x64 statx layout supplies distinct ctime and mtime values for custody rechecks.
        Span<byte> sample = stackalloc byte[256];
        sample.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(sample[16..], 2);
        BinaryPrimitives.WriteUInt32LittleEndian(sample[20..], 103);
        BinaryPrimitives.WriteUInt32LittleEndian(sample[24..], 204);
        BinaryPrimitives.WriteUInt16LittleEndian(sample[28..], 0x81a4);
        BinaryPrimitives.WriteUInt64LittleEndian(sample[32..], 0x1_0000_0001);
        BinaryPrimitives.WriteUInt64LittleEndian(sample[40..], 0x2_0000_0002);
        BinaryPrimitives.WriteInt64LittleEndian(sample[96..], 123);
        BinaryPrimitives.WriteUInt32LittleEndian(sample[104..], 456);
        BinaryPrimitives.WriteInt64LittleEndian(sample[112..], -789);
        BinaryPrimitives.WriteUInt32LittleEndian(sample[120..], 987);
        BinaryPrimitives.WriteUInt32LittleEndian(sample[136..], 8);
        BinaryPrimitives.WriteUInt32LittleEndian(sample[140..], 17);

        var statx = MemoryMarshal.Read<EvidenceLinuxFileSystem.Statx>(sample);

        Assert.Equal(new LinuxProtectedMetadata(DeviceMajor: 8, DeviceMinor: 17, Inode: 0x1_0000_0001,
            Uid: 103, Gid: 204, Mode: 0x81a4, LinkCount: 2, Length: 0x2_0000_0002,
            ChangeSeconds: 123, ChangeNanoseconds: 456, ModifySeconds: -789, ModifyNanoseconds: 987),
            LinuxProtectedMetadata.From(statx));
    }

    [Fact]
    public void OrdinaryProtectedMetadataAcceptsOnlyTheExpectedTypeAndSharedAccess()
    {
        Directory().Require(true, true, 0);
        File().Require(false, true, 10);
        (Directory() with { Mode = 0x41c0 }).Require(true, false, 0); // Private root 0700.
        (File() with { Mode = 0x8180 }).Require(false, false, 10); // Private root 0600.
        Reject(Directory() with { Mode = 0x41c0 }, true, true, 0);
        Reject(File() with { Mode = 0x8180 }, false, true, 10);
    }

    [Fact]
    public void SearchOnlyAncestorsDoNotRequireDirectoryInventoryReadAccess()
    {
        var searchOnly = Directory() with { Mode = 0x41c9 }; // Root 0711 outer directory.
        searchOnly.RequireAncestor(true);
        Assert.Throws<EvidenceAdmissionException>(() => searchOnly.Require(true, true, 0));
        (Directory() with { Mode = 0x41c0 }).RequireAncestor(false);
        Assert.Throws<EvidenceAdmissionException>(() => (Directory() with { Mode = 0x41c0 }).RequireAncestor(true));
        Assert.Throws<EvidenceAdmissionException>(() => (searchOnly with { Uid = 1 }).RequireAncestor(true));
        Assert.Throws<EvidenceAdmissionException>(() => (searchOnly with { Inode = 0 }).RequireAncestor(true));
        Assert.Throws<EvidenceAdmissionException>(() => (searchOnly with { Mode = 0x81c9 }).RequireAncestor(true));
        Assert.Throws<EvidenceAdmissionException>(() => (searchOnly with { Mode = 0x41db }).RequireAncestor(true));
        Assert.Throws<EvidenceAdmissionException>(() => (searchOnly with { Mode = 0x4189 }).RequireAncestor(true));
        var churn = searchOnly with { Length = 8192, LinkCount = 3, ChangeSeconds = 2, ModifySeconds = 2 };
        churn.RequireAncestor(true);
        Assert.True(churn.SameAncestorAs(searchOnly));
        Assert.False((churn with { Inode = 4 }).SameAncestorAs(searchOnly));
        Assert.False((churn with { Gid = 4 }).SameAncestorAs(searchOnly));
        Assert.False((churn with { Mode = 0x41ed }).SameAncestorAs(searchOnly));
    }

    [Fact]
    public void InputDeadlineChecksActualMonotonicExpiryAndCancellationWithoutIo()
    {
        var now = TimeProvider.System.GetTimestamp();
        new LinuxInputDeadline(now, TimeSpan.FromSeconds(30)).Check(default);
        Assert.Throws<EvidenceAdmissionException>(() => new LinuxInputDeadline(now, TimeSpan.Zero).Check(default));
        Assert.Throws<EvidenceAdmissionException>(() => new LinuxInputDeadline(now, TimeSpan.FromHours(1) + TimeSpan.FromTicks(1)).Check(default));
        Assert.Throws<EvidenceAdmissionException>(() => new LinuxInputDeadline(0, TimeSpan.FromTicks(1)).Check(default));
        var future = now + 60 * TimeProvider.System.TimestampFrequency;
        Assert.Throws<EvidenceAdmissionException>(() => new LinuxInputDeadline(future, TimeSpan.FromSeconds(30)).Check(default));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => new LinuxInputDeadline(now, TimeSpan.FromSeconds(30)).Check(cancelled.Token));
    }

    [Theory]
    [InlineData(0x41ff)] // Directory 0777.
    [InlineData(0x43ed)] // Directory sticky 0755 is still root/untrusted-unwritable.
    [InlineData(0x45ed)] // setgid.
    [InlineData(0x49ed)] // setuid.
    [InlineData(0x81a4)] // File supplied where a directory is required.
    [InlineData(0x40ed)] // Owner cannot read/search.
    public void DirectoryMetadataRejectsUnsafePolicies(int mode)
    {
        var value = Directory() with { Mode = (ushort)mode };
        if (mode == 0x43ed) value.Require(true, true, 0);
        else Reject(value, true, true, 0);
    }

    [Theory]
    [InlineData(0x81b4)] // group write.
    [InlineData(0x81a6)] // other write.
    [InlineData(0x91a4)] // FIFO.
    [InlineData(0x61a4)] // Block device.
    [InlineData(0xa1a4)] // Symlink.
    [InlineData(0x41ed)] // Directory.
    [InlineData(0x88a4)] // Setuid and owner read absent.
    public void FileMetadataRejectsUnsafeTypesAndModes(int mode) =>
        Reject(File() with { Mode = (ushort)mode }, false, true, 10);

    [Fact]
    public void FileBoundsOwnerAndLinksAreCheckedIndependently()
    {
        Reject(File() with { Uid = 1 }, false, true, 10);
        Reject(File() with { Inode = 0 }, false, true, 10);
        Reject(File() with { LinkCount = 0 }, false, true, 10);
        Reject(File() with { LinkCount = 2 }, false, true, 10);
        Reject(File() with { Length = 0 }, false, true, 10);
        Reject(File() with { Length = 11 }, false, true, 10);
        Reject(File(), false, true, 0);
        Reject(File(), false, true, -1);
        (File() with { Length = 10 }).Require(false, true, 10);
        Reject(Directory() with { Uid = 1 }, true, true, 0);
        Reject(Directory() with { Inode = 0 }, true, true, 0);
    }

    [Fact]
    public void BoundedReadDecisionAcceptsRegularFileAtCallerAndCanonicalLimits()
    {
        var maximum = (long)EvidenceCanonicalJson.MaximumInputBytes;

        Assert.True(LinuxProtectedNode.IsBoundedReadAllowed(false, 1, 1));
        Assert.True(LinuxProtectedNode.IsBoundedReadAllowed(false, (ulong)maximum - 1, maximum));
        Assert.True(LinuxProtectedNode.IsBoundedReadAllowed(false, (ulong)maximum, maximum));
    }

    [Fact]
    public void BoundedReadDecisionRejectsDirectoriesInvalidLimitsAndOversizedFiles()
    {
        var maximum = (long)EvidenceCanonicalJson.MaximumInputBytes;

        Assert.False(LinuxProtectedNode.IsBoundedReadAllowed(true, 1, 1));
        Assert.False(LinuxProtectedNode.IsBoundedReadAllowed(false, 1, 0));
        Assert.False(LinuxProtectedNode.IsBoundedReadAllowed(false, 1, -1));
        Assert.False(LinuxProtectedNode.IsBoundedReadAllowed(false, 1, maximum + 1));
        Assert.False(LinuxProtectedNode.IsBoundedReadAllowed(false, (ulong)maximum + 1, maximum));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("/")]
    [InlineData("relative")]
    [InlineData("/one//two")]
    [InlineData("/one/./two")]
    [InlineData("/one/../two")]
    [InlineData("/one/two/")]
    [InlineData("/one/canary\n")]
    [InlineData("/one/canary\\name")]
    [InlineData("/one/canary:name")]
    public void UnsafeAbsoluteSyntaxRejectsBeforeAnyNativeOpen(string? path)
    {
        var error = Assert.Throws<EvidenceAdmissionException>(() => LinuxProtectedDeployment.ValidateAbsolute(path!));
        Assert.Equal("ASEVD402", error.Code);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain("canary", error.Message);
    }

    [Fact]
    public void AbsoluteSyntaxChecksUtf8AndComponentLimits()
    {
        LinuxProtectedDeployment.ValidateAbsolute("/run/protected/input.json");
        LinuxProtectedDeployment.ValidateAbsolute("/" + new string('a', 255));
        Assert.Throws<EvidenceAdmissionException>(() => LinuxProtectedDeployment.ValidateAbsolute("/bad/\ud800"));
        Assert.Throws<EvidenceAdmissionException>(() => LinuxProtectedDeployment.ValidateAbsolute("/" + new string('a', 256)));
        Assert.Throws<EvidenceAdmissionException>(() => LinuxProtectedDeployment.ValidateAbsolute("/" + string.Join('/', Enumerable.Repeat(new string('a', 255), 17))));
    }

    [Fact]
    public void AbsoluteSyntaxAcceptsTheTotalUtf8LimitAndRejectsOneByteMore()
    {
        var exactLimit = "/" + string.Join('/', Enumerable.Repeat(new string('a', 255), 16));
        var overLimit = "/" + string.Join('/', Enumerable.Repeat(new string('a', 240), 17));

        Assert.Equal(4096, Encoding.UTF8.GetByteCount(exactLimit));
        Assert.Equal(4097, Encoding.UTF8.GetByteCount(overLimit));
        LinuxProtectedDeployment.ValidateAbsolute(exactLimit);

        var error = Assert.Throws<EvidenceAdmissionException>(() => LinuxProtectedDeployment.ValidateAbsolute(overLimit));
        Assert.Equal("ASEVD402", error.Code);
    }

    [Fact]
    public void RejectedLaunchInputHasOnlyTheClosedDeploymentDiagnostic()
    {
        var failure = Assert.Throws<EvidenceAdmissionException>(() =>
            EvidenceProtectedLaunchInput.Open("relative-request.json", CancellationToken.None));

        Assert.Equal("ASEVD402", failure.Code);
        Assert.StartsWith("ASEVD402: The protected deployment or launch input is unavailable or changed.", failure.Message,
            StringComparison.Ordinal);
        Assert.Null(failure.InnerException);
        Assert.DoesNotContain("relative-request.json", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LaunchWindowEnforcesTheOriginalPositiveOneHourMaximum()
    {
        EvidenceProtectedLaunchInput.RequireLaunchWindow(TimeSpan.FromHours(1), TimeSpan.Zero);
        EvidenceProtectedLaunchInput.RequireLaunchWindow(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(29));

        Assert.Throws<EvidenceAdmissionException>(() =>
            EvidenceProtectedLaunchInput.RequireLaunchWindow(TimeSpan.Zero, TimeSpan.Zero));
        Assert.Throws<EvidenceAdmissionException>(() =>
            EvidenceProtectedLaunchInput.RequireLaunchWindow(TimeSpan.FromHours(1) + TimeSpan.FromTicks(1), TimeSpan.Zero));
        Assert.Throws<EvidenceAdmissionException>(() =>
            EvidenceProtectedLaunchInput.RequireLaunchWindow(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public void ExecutingImageMustMatchBothProtectedRuntimeAndEntryPaths()
    {
        EvidenceProtectedLaunchInput.RequireExecutingImage("/runtime/dotnet", "/tool/app.dll",
            "/runtime/dotnet", "/tool/app.dll");

        Assert.Throws<EvidenceAdmissionException>(() =>
            EvidenceProtectedLaunchInput.RequireExecutingImage("/runtime/dotnet", "/tool/app.dll",
                "/runtime/other", "/tool/app.dll"));
        Assert.Throws<EvidenceAdmissionException>(() =>
            EvidenceProtectedLaunchInput.RequireExecutingImage("/runtime/dotnet", "/tool/app.dll",
                "/runtime/dotnet", "/tool/other.dll"));
        Assert.Throws<EvidenceAdmissionException>(() =>
            EvidenceProtectedLaunchInput.RequireExecutingImage("/runtime/dotnet", "/tool/app.dll", null, null));
    }

    [Fact]
    public void SelectedInputPathsMustBeStrictDescendantsOfTheirProtectedRoot()
    {
        Assert.Equal("entry.dll", EvidenceProtectedLaunchInput.Relative("/tool", "/tool/entry.dll"));
        Assert.Equal("nested/entry.dll", EvidenceProtectedLaunchInput.Relative("/tool", "/tool/nested/entry.dll"));

        Assert.Throws<EvidenceAdmissionException>(() => EvidenceProtectedLaunchInput.Relative("/tool", "/toolkit/entry.dll"));
        Assert.Throws<EvidenceAdmissionException>(() => EvidenceProtectedLaunchInput.Relative("/tool", "/outside/entry.dll"));
        Assert.Throws<EvidenceAdmissionException>(() => EvidenceProtectedLaunchInput.Relative("/tool", "/tool"));
    }

    [Fact]
    public void DeclaredDiffReaderPreservesAbsenceAndUsesTheDeclaredDigest()
    {
        Assert.Null(EvidenceProtectedLaunchInput.ReadDeclaredDiffBytes(null, null,
            (_, _) => throw new InvalidOperationException("Absent diff must not be read.")));

        var readPath = string.Empty;
        var readDigest = string.Empty;
        var expected = new byte[] { 1, 2, 3 };
        var actual = EvidenceProtectedLaunchInput.ReadDeclaredDiffBytes("/tool/change.diff", "expected-digest",
            (path, digest) =>
            {
                readPath = path;
                readDigest = digest;
                return expected;
            });

        Assert.Same(expected, actual);
        Assert.Equal("/tool/change.diff", readPath);
        Assert.Equal("expected-digest", readDigest);
        Assert.Throws<EvidenceAdmissionException>(() => EvidenceProtectedLaunchInput.ReadDeclaredDiffBytes(
            "/tool/change.diff", null, (_, _) => expected));
    }

    [Fact]
    public void SelectedBytesMustMatchTheirAuthenticatedDigest()
    {
        var bytes = Encoding.UTF8.GetBytes("protected input");
        EvidenceProtectedLaunchInput.RequireSelectedDigest(bytes, EvidenceDigest.Sha256(bytes));

        Assert.Throws<EvidenceAdmissionException>(() =>
            EvidenceProtectedLaunchInput.RequireSelectedDigest(bytes, new string('0', 64)));
    }

    [Fact]
    public void KernelDirectoryGrammarReturnsSortedDetachedNamesAndIgnoresDots()
    {
        var bytes = Block(".", "..", "z.dll", "a.dll");
        var names = LinuxDirectoryData.Parse(bytes);
        Array.Fill(bytes, (byte)0);
        Assert.Equal(["a.dll", "z.dll"], names);
        Assert.Throws<NotSupportedException>(() => ((IList<string>)names)[0] = "canary");
        Assert.Empty(LinuxDirectoryData.Parse([]));
    }

    [Theory]
    [InlineData("canary/name")]
    [InlineData("canary\\name")]
    [InlineData("canary:name")]
    [InlineData("canary\n")]
    public void KernelDirectoryNamesRejectUnsafeCharacters(string name)
    {
        var error = Assert.Throws<EvidenceAdmissionException>(() => LinuxDirectoryData.Parse(Block(name)));
        Assert.Equal("ASEVD402", error.Code);
        Assert.DoesNotContain("canary", error.Message);
    }

    [Fact]
    public void KernelDirectoryRecordBoundsDuplicatesAndUtf8FailClosed()
    {
        Assert.Throws<EvidenceAdmissionException>(() => LinuxDirectoryData.Parse(new byte[19]));
        Assert.Throws<EvidenceAdmissionException>(() => LinuxDirectoryData.Parse(new byte[32 * 1024 + 1]));
        Assert.Throws<EvidenceAdmissionException>(() => LinuxDirectoryData.Parse(Block("same", "same")));
        Assert.Throws<EvidenceAdmissionException>(() => LinuxDirectoryData.Parse(Block(new string('a', 256))));
        var bytes = Block("one");
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(16), 23);
        Assert.Throws<EvidenceAdmissionException>(() => LinuxDirectoryData.Parse(bytes));
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(16), 32);
        Assert.Throws<EvidenceAdmissionException>(() => LinuxDirectoryData.Parse(bytes));
        bytes = Block("one");
        Array.Fill(bytes, (byte)65, 19, bytes.Length - 19);
        Assert.Throws<EvidenceAdmissionException>(() => LinuxDirectoryData.Parse(bytes));
        bytes = Block("one"); bytes[19] = 0;
        Assert.Throws<EvidenceAdmissionException>(() => LinuxDirectoryData.Parse(bytes));
        bytes = Block("one"); bytes[19] = 0xff;
        Assert.Throws<EvidenceAdmissionException>(() => LinuxDirectoryData.Parse(bytes));
    }

    [Fact]
    public void KernelInventoryReadsTheCompleteDirectoryAtTheNameLimit()
    {
        var blocks = new Queue<byte[]>([Block(".", "c"), Block("b", ".."), Block("a"), []]);
        var buffer = new byte[128];

        var inventory = LinuxDirectoryData.ReadNames(buffer, maximumNames: 3, target =>
        {
            Assert.Same(buffer, target);
            var next = blocks.Dequeue();
            next.CopyTo(target, 0);
            return next.Length;
        }, LinuxProtectedDeployment.InvalidDeployment);

        Assert.Empty(blocks);
        Assert.Equal(["a", "b", "c"], inventory);
    }

    [Theory]
    [InlineData(2, "first")]
    [InlineData(1, "extra")]
    public void KernelInventoryRejectsDuplicatesAndExcessNamesAcrossBlocks(int maximumNames, string nextName)
    {
        var blocks = new Queue<byte[]>([Block("first"), Block(nextName), []]);
        var rejection = LinuxWorkspaceLayout.Invalid();

        var error = Assert.Throws<EvidenceAdmissionException>(() =>
            LinuxDirectoryData.ReadNames(new byte[128], maximumNames, target =>
            {
                var next = blocks.Dequeue();
                next.CopyTo(target, 0);
                return next.Length;
            }, () => rejection));

        Assert.Same(rejection, error);
        Assert.Single(blocks);
    }

    [Fact]
    public void KernelInventoryPreservesAnInterruptedRead()
    {
        var firstBlock = Block("first");
        using var cancellation = new CancellationTokenSource();
        var reads = 0;

        var error = Assert.Throws<OperationCanceledException>(() => LinuxDirectoryData.ReadNames(
            new byte[128], maximumNames: 3, target =>
            {
                cancellation.Token.ThrowIfCancellationRequested();
                reads++;
                firstBlock.CopyTo(target, 0);
                cancellation.Cancel();
                return firstBlock.Length;
            }, LinuxWorkspaceLayout.Invalid));

        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.Equal(1, reads);
    }

    private static LinuxProtectedMetadata Directory() => new(1, 1, 2, 0, 0, 0x41ed, 2, 4096, 1, 0, 1, 0);
    private static LinuxProtectedMetadata File() => new(1, 1, 3, 0, 0, 0x81a4, 1, 1, 1, 0, 1, 0);
    private static void Reject(LinuxProtectedMetadata value, bool directory, bool sharedRead, long maximumBytes) =>
        Assert.Throws<EvidenceAdmissionException>(() => value.Require(directory, sharedRead, maximumBytes));

    private static byte[] Block(params string[] names)
    {
        using var output = new MemoryStream();
        foreach (var name in names)
        {
            var encoded = Encoding.UTF8.GetBytes(name);
            var length = (19 + encoded.Length + 1 + 7) / 8 * 8;
            var record = new byte[length];
            BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(16), checked((ushort)length));
            encoded.CopyTo(record, 19);
            output.Write(record);
        }
        return output.ToArray();
    }
}
