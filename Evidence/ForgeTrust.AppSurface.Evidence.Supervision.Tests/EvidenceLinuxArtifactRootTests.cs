using System.Buffers;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Observation.Qualification;
using ForgeTrust.AppSurface.Testing;
using Microsoft.Win32.SafeHandles;

namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

public sealed class EvidenceLinuxArtifactRootTests
{
    [Theory]
    [InlineData("")]
    [InlineData("relative-directory")]
    public void DirectoryOperationsRejectUnqualifiedPathsBeforeAccessingTheFilesystem(string path)
    {
        Assert.Equal("directoryPath", Assert.ThrowsAny<ArgumentException>(
            () => EvidenceLinuxArtifactRoot.InspectDirectoryIdentity(path)).ParamName);
        Assert.Equal("parentPath", Assert.ThrowsAny<ArgumentException>(
            () => EvidenceLinuxArtifactRoot.Allocate(path, default, "artifacts", 0, 0)).ParamName);
    }

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("slot/another")]
    [InlineData("slot\\another")]
    [InlineData("slot:another")]
    [InlineData("slot\0another")]
    [InlineData("slot\u007fanother")]
    public void AllocationRejectsUnsafeSlotNamesBeforeOpeningTheParentDirectory(string slotName)
    {
        var operation = EvidenceLinuxArtifactAllocationOperation.None;
        var error = Assert.Throws<ArgumentException>(() => EvidenceLinuxArtifactRoot.Allocate(
            Path.GetTempPath(), default, slotName, 0, 0, out operation));

        Assert.Equal("slotName", error.ParamName);
        Assert.Equal(EvidenceLinuxArtifactAllocationOperation.ValidateArguments, operation);
    }

    [Fact]
    public void AllocationRejectsOverlongParentPathsByUtf8Length()
    {
        var path = TestPathUtils.PathUnder(Path.GetTempPath(), new string('é', 2048));
        var operation = EvidenceLinuxArtifactAllocationOperation.None;
        var error = Assert.Throws<ArgumentException>(() => EvidenceLinuxArtifactRoot.Allocate(
            path, default, "artifacts", 0, 0, out operation));

        Assert.Equal("parentPath", error.ParamName);
        Assert.Equal(EvidenceLinuxArtifactAllocationOperation.ValidateArguments, operation);
    }

    [UnsupportedArtifactPlatformFact]
    public void UnsupportedPlatformRejectsValidPathsBeforeOpeningNativeHandles()
    {
        var directory = Path.GetTempPath();
        var operation = EvidenceLinuxArtifactAllocationOperation.None;

        Assert.Throws<PlatformNotSupportedException>(() =>
            EvidenceLinuxArtifactRoot.InspectDirectoryIdentity(directory));
        Assert.Throws<PlatformNotSupportedException>(() => EvidenceLinuxArtifactRoot.Allocate(
            directory, default, "artifacts", 0, 0, out operation));

        Assert.Equal(EvidenceLinuxArtifactAllocationOperation.CheckPlatform, operation);
    }

    [Fact]
    public void FilePolicyRejectsSubstitutionAndPrivilegeChangesAtEitherInspection()
    {
        var sample = new EvidenceLinuxFileSystem.Statx { Uid = 42, Gid = 43, Mode = 0x8180, Nlink = 1 };
        EvidenceLinuxArtifactRoot.RequireFilePolicy(sample, 42, 43, "unsafe");
        foreach (var changed in new[]
        {
            sample with { Uid = 43 }, sample with { Gid = 42 }, sample with { Mode = 0x4180 },
            sample with { Mode = 0x8184 }, sample with { Mode = 0x8980 }, sample with { Nlink = 2 },
        })
            Assert.Throws<IOException>(() => EvidenceLinuxArtifactRoot.RequireFilePolicy(changed, 42, 43, "unsafe"));
    }

    [Theory]
    [InlineData(96)]  // ctime seconds
    [InlineData(104)] // ctime nanoseconds
    [InlineData(112)] // mtime seconds
    [InlineData(120)] // mtime nanoseconds
    public void VerificationRejectsEveryTimestampFieldChangeAcrossTheRead(int offset)
    {
        Span<byte> bytes = stackalloc byte[256];
        bytes.Clear();
        var before = MemoryMarshal.Read<EvidenceLinuxFileSystem.Statx>(bytes);
        EvidenceLinuxArtifactRoot.RequireUnchangedTimes(before, before);
        bytes[offset] = 1;
        var after = MemoryMarshal.Read<EvidenceLinuxFileSystem.Statx>(bytes);
        Assert.Throws<IOException>(() => EvidenceLinuxArtifactRoot.RequireUnchangedTimes(before, after));
    }

    [Fact]
    public void FileSizeValidationAcceptsTheLimitAndRejectsTheFirstOversizedValue()
    {
        const long maximumFileBytes = 256L * 1024 * 1024;

        EvidenceLinuxArtifactRoot.ValidateFileSize(0);
        EvidenceLinuxArtifactRoot.ValidateFileSize(maximumFileBytes);

        var error = Assert.Throws<InvalidDataException>(() =>
            EvidenceLinuxArtifactRoot.ValidateFileSize(maximumFileBytes + 1));

        Assert.Equal("Artifact exceeds the per-file byte limit.", error.Message);
    }

    [Fact]
    public void TotalSizeValidationAcceptsTheLimitAndRejectsTheFirstOverflow()
    {
        const long maximumTotalBytes = 256L * 1024 * 1024;

        EvidenceLinuxArtifactRoot.ValidateTotalSize(0, maximumTotalBytes);
        EvidenceLinuxArtifactRoot.ValidateTotalSize(maximumTotalBytes - 3, 3);

        var error = Assert.Throws<InvalidDataException>(() =>
            EvidenceLinuxArtifactRoot.ValidateTotalSize(maximumTotalBytes - 2, 3));

        Assert.Equal("Artifact storage limit exceeded.", error.Message);
    }

    [LinuxX64ArtifactFact]
    public void DirectoryInspectionRejectsUnsafeAbsolutePathComponents()
    {
        foreach (var path in new[] { "/tmp//protected", "/tmp/./protected", "/tmp/../protected" })
        {
            var error = Assert.Throws<ArgumentException>(() =>
                EvidenceLinuxArtifactRoot.InspectDirectoryIdentity(path));

            Assert.Equal("path", error.ParamName);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(160 * 1024 + 7)]
    public async Task RetainedBytesVerifyTheWholeExtentWithoutMovingTheHandlePosition(int length)
    {
        using var file = OpenRetainedSample();
        var contents = new byte[length];
        if (length > 0) contents[^1] = 17;
        file.Write(contents);
        file.Flush();
        file.Position = length == 0 ? 1 : 7;
        var originalPosition = file.Position;

        await EvidenceLinuxArtifactRoot.RequireRetainedBytesAsync(file.SafeFileHandle, length,
            Digest(contents).ToLowerInvariant(), default);

        Assert.Equal(originalPosition, file.Position);
    }

    [Theory]
    [InlineData(-1, "Artifact exceeds its expected length.")]
    [InlineData(0, "Artifact SHA-256 does not match.")]
    [InlineData(1, "Artifact ended before its expected length.")]
    public async Task RetainedBytesRejectGrowthTruncationAndDigestMismatch(int lengthDelta, string message)
    {
        using var file = OpenRetainedSample();
        var contents = new byte[160 * 1024 + 7];
        file.Write(contents);
        file.Flush();
        contents[^1] = 17; // The supplied digest describes different bytes from the original handle.

        var error = await Assert.ThrowsAsync<IOException>(() =>
            EvidenceLinuxArtifactRoot.RequireRetainedBytesAsync(file.SafeFileHandle, contents.Length + lengthDelta,
                Digest(contents), default).AsTask());

        Assert.Equal(message, error.Message);
    }

    [LinuxX64ArtifactFact]
    public async Task WritesAndVerifiesIndependentNestedArtifacts()
    {
        using var parent = new ParentDirectory();
        await using var root = parent.Allocate("artifacts");
        byte[] first = [10, 20, 30, 40];
        byte[] second = [90, 80, 70];

        Assert.Equal(parent.Identity, EvidenceLinuxArtifactRoot.InspectDirectoryIdentity(parent.ParentPath));
        Assert.Matches("^linux:[0-9a-f]{8}:[0-9a-f]{8}:[0-9a-f]{16}:[0-9a-f]{8}:[0-9a-f]{8}$",
            root.Identity.ToString());

        await root.WriteAsync("run/first.bin", first, CancellationToken.None);
        await root.WriteAsync("run/nested/second.bin", second, CancellationToken.None);
        await root.VerifyAsync("run/first.bin", first.Length, Digest(first), CancellationToken.None);
        await root.VerifyAsync("run/nested/second.bin", second.Length, Digest(second), CancellationToken.None);

        var firstPath = TestPathUtils.PathUnder(parent.ParentPath, "artifacts", "run", "first.bin");
        var secondPath = TestPathUtils.PathUnder(parent.ParentPath, "artifacts", "run", "nested", "second.bin");
        Assert.Equal(first, await File.ReadAllBytesAsync(firstPath));
        Assert.Equal(second, await File.ReadAllBytesAsync(secondPath));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, GetUnixFileMode(firstPath));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
            GetUnixFileMode(TestPathUtils.PathUnder(parent.ParentPath, "artifacts", "run", "nested")));
    }

    [LinuxX64ArtifactFact]
    public async Task ArtifactTraversalRetainsOnlyTheRootDirectoryAcrossSuccessAndFailure()
    {
        using var parent = new ParentDirectory();
        await using var root = parent.Allocate("artifacts");
        var slot = TestPathUtils.PathUnder(parent.ParentPath, "artifacts");
        var first = TestPathUtils.PathUnder(slot, "run");
        var second = TestPathUtils.PathUnder(first, "nested");
        byte[] contents = [1, 2, 3];

        await root.WriteAsync("run/nested/item.bin", contents, CancellationToken.None);
        await root.VerifyAsync("run/nested/item.bin", contents.Length, Digest(contents), CancellationToken.None);
        AssertDirectoryOwnership();

        await Assert.ThrowsAsync<IOException>(() =>
            root.WriteAsync("run/nested/item.bin/blocked", contents, CancellationToken.None).AsTask());
        await root.WriteAsync("direct.bin", contents, CancellationToken.None);
        await root.VerifyAsync("direct.bin", contents.Length, Digest(contents), CancellationToken.None);
        AssertDirectoryOwnership();

        void AssertDirectoryOwnership()
        {
            // Other tests can open files concurrently. Match only directories unique to this allocation.
            var targets = OpenDescriptorTargets().Where(target => target == slot || target == first || target == second);
            Assert.Equal(slot, Assert.Single(targets));
        }
    }

    private static IEnumerable<string?> OpenDescriptorTargets() =>
        new DirectoryInfo("/proc/self/fd").EnumerateFileSystemInfos().Select(entry => entry.LinkTarget);

    [LinuxX64ArtifactFact]
    public async Task FailedExclusiveWriteKeepsItsQuotaReservationAndPreCreationRejectionDoesNotAddMore()
    {
        using var parent = new ParentDirectory();
        await using var root = parent.Allocate("artifacts");
        using var source = new FailingWriteBuffer();
        var contents = source.Contents;
        var failedPath = TestPathUtils.PathUnder(parent.ParentPath, "artifacts", "failed.bin");

        await Assert.ThrowsAsync<IOException>(() => root.WriteAsync("failed.bin", contents, CancellationToken.None).AsTask());

        Assert.True(File.Exists(failedPath));
        Assert.Equal(0, new FileInfo(failedPath).Length);
        Assert.Equal(contents.Length, root.ReservedBytes);
        Assert.Throws<InvalidDataException>(() => EvidenceLinuxArtifactRoot.ValidateTotalSize(
            root.ReservedBytes, 256L * 1024 * 1024 - contents.Length + 1));

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var rejectedPath = TestPathUtils.PathUnder(parent.ParentPath, "artifacts", "cancelled.bin");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => root.WriteAsync("cancelled.bin", new byte[] { 4 }, cancelled.Token).AsTask());
        Assert.False(File.Exists(rejectedPath));
        Assert.Equal(contents.Length, root.ReservedBytes);

        await Assert.ThrowsAsync<IOException>(() => root.WriteAsync("failed.bin", new byte[] { 4 }, CancellationToken.None).AsTask());
        Assert.Equal(contents.Length, root.ReservedBytes);
        await root.WriteAsync("healthy.bin", new byte[] { 5 }, CancellationToken.None);
        Assert.Equal(contents.Length + 1, root.ReservedBytes);
    }

    [LinuxX64ArtifactFact]
    public async Task VerificationRejectsWrongLengthAndDigestWithoutChangingTheArtifact()
    {
        using var parent = new ParentDirectory();
        await using var root = parent.Allocate("artifacts");
        byte[] contents = [1, 3, 5, 7, 9];
        var digest = Digest(contents);

        await root.WriteAsync("reports/result.bin", contents, CancellationToken.None);

        await Assert.ThrowsAsync<IOException>(async () => await root.VerifyAsync(
            "reports/result.bin", contents.Length + 1, digest, CancellationToken.None));
        await Assert.ThrowsAsync<IOException>(async () => await root.VerifyAsync(
            "reports/result.bin", contents.Length, new string('0', 64), CancellationToken.None));
        await root.VerifyAsync("reports/result.bin", contents.Length, digest, CancellationToken.None);
        Assert.Equal(contents, await File.ReadAllBytesAsync(
            TestPathUtils.PathUnder(parent.ParentPath, "artifacts", "reports", "result.bin")));
    }

    [LinuxX64ArtifactFact]
    public async Task EmptyArtifactRequiresItsOwnRecordedPathAndDigest()
    {
        using var parent = new ParentDirectory();
        await using var root = parent.Allocate("artifacts");
        var digest = Digest([]).ToLowerInvariant();

        await root.WriteAsync("empty.bin", ReadOnlyMemory<byte>.Empty, CancellationToken.None);
        await root.VerifyAsync("empty.bin", 0, digest, CancellationToken.None);

        await Assert.ThrowsAsync<IOException>(async () =>
            await root.VerifyAsync("unwritten.bin", 0, digest, CancellationToken.None));
        var invalidLength = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await root.VerifyAsync("empty.bin", -1, digest, CancellationToken.None));
        var invalidDigest = await Assert.ThrowsAsync<ArgumentException>(async () =>
            await root.VerifyAsync("empty.bin", 0, new string('z', 64), CancellationToken.None));
        Assert.Equal("expectedLength", invalidLength.ParamName);
        Assert.Equal("expectedSha256", invalidDigest.ParamName);
        Assert.Empty(await File.ReadAllBytesAsync(TestPathUtils.PathUnder(parent.ParentPath, "artifacts", "empty.bin")));
    }

    [LinuxX64ArtifactFact]
    public async Task DuplicateWritesAndSlotCollisionsPreserveTheOriginalAllocation()
    {
        using var parent = new ParentDirectory();
        await using var root = parent.Allocate("exclusive", out var operation);
        byte[] original = [6, 2, 6, 4];
        byte[] duplicate = [0, 0, 0];

        Assert.Equal(EvidenceLinuxArtifactAllocationOperation.Completed, operation);
        await root.WriteAsync("nested/value.bin", original, CancellationToken.None);
        await Assert.ThrowsAsync<IOException>(async () => await root.WriteAsync(
            "nested/value.bin", duplicate, CancellationToken.None));

        await AssertSlotAlreadyExistsAsync(parent, "exclusive");

        await root.VerifyAsync("nested/value.bin", original.Length, Digest(original), CancellationToken.None);
        Assert.Equal(original, await File.ReadAllBytesAsync(
            TestPathUtils.PathUnder(parent.ParentPath, "exclusive", "nested", "value.bin")));
    }

    [LinuxX64ArtifactFact]
    public async Task AllocationRejectsAnOccupiedSlotWithoutAdoptingOrReplacingIt()
    {
        using var parent = new ParentDirectory();
        var slot = TestPathUtils.PathUnder(parent.ParentPath, LinuxWorkspaceLayout.ArtifactSlot);
        // N05: seed a policy-compatible directory independently of the allocator.
        CreatePrivateDirectory(slot);

        await AssertSlotCollisionPreservesDirectoryAsync(parent, slot);
    }

    [LinuxX64ArtifactFact]
    public async Task AllocationRejectsASymlinkAtTheSlotWithoutChangingTheLinkOrItsTarget()
    {
        using var target = new ParentDirectory();
        using var parent = new ParentDirectory();
        var slot = TestPathUtils.PathUnder(parent.ParentPath, LinuxWorkspaceLayout.ArtifactSlot);
        // N06: the parent is genuine, but the slot points outside it.
        Directory.CreateSymbolicLink(slot, target.ParentPath);

        await AssertSlotCollisionPreservesDirectoryAsync(parent, target.ParentPath);

        Assert.Equal(target.ParentPath, new DirectoryInfo(slot).LinkTarget);
    }

    private static async Task AssertSlotCollisionPreservesDirectoryAsync(ParentDirectory parent, string directory)
    {
        var identity = EvidenceLinuxArtifactRoot.InspectDirectoryIdentity(directory);
        var sentinel = TestPathUtils.PathUnder(directory, "allocation-sentinel");
        byte[] original = [6, 5, 4, 3];
        await File.WriteAllBytesAsync(sentinel, original);

        await AssertSlotAlreadyExistsAsync(parent, LinuxWorkspaceLayout.ArtifactSlot);

        Assert.Equal(identity, EvidenceLinuxArtifactRoot.InspectDirectoryIdentity(directory));
        Assert.Equal(sentinel, Assert.Single(Directory.EnumerateFileSystemEntries(directory)));
        Assert.Equal(original, await File.ReadAllBytesAsync(sentinel));
    }

    private static async Task AssertSlotAlreadyExistsAsync(ParentDirectory parent, string slotName)
    {
        const int alreadyExists = 17; // Linux EEXIST
        var operation = EvidenceLinuxArtifactAllocationOperation.None;
        var error = await Assert.ThrowsAsync<IOException>(async () =>
        {
            await using var unexpected = parent.Allocate(slotName, out operation);
        });

        Assert.Equal(EvidenceLinuxArtifactAllocationOperation.CreateSlot, operation);
        Assert.Equal(alreadyExists, Assert.IsType<Win32Exception>(error.InnerException).NativeErrorCode);
    }

    [LinuxX64ArtifactFact]
    public async Task AfterAFileBlocksDirectoryCreationOtherNestedWritesStillSucceed()
    {
        using var parent = new ParentDirectory();
        await using var root = parent.Allocate("artifacts");
        byte[] original = [2, 7, 1];
        byte[] neighbor = [8, 2, 8];

        await root.WriteAsync("run/payload.bin", original, CancellationToken.None);
        await Assert.ThrowsAsync<IOException>(async () =>
            await root.WriteAsync("run/payload.bin/child.bin", neighbor, CancellationToken.None));

        await root.WriteAsync("run/neighbor.bin", neighbor, CancellationToken.None);
        await root.VerifyAsync("run/payload.bin", original.Length, Digest(original), CancellationToken.None);
        await root.VerifyAsync("run/neighbor.bin", neighbor.Length, Digest(neighbor), CancellationToken.None);
    }

    [LinuxX64ArtifactFact]
    public async Task AnExtendedArtifactNoLongerMatchesItsRecordedLength()
    {
        using var parent = new ParentDirectory();
        await using var root = parent.Allocate("artifacts");
        byte[] contents = [1, 2, 3];
        const string fileName = "result.bin";
        var path = TestPathUtils.PathUnder(parent.ParentPath, "artifacts", fileName);

        await root.WriteAsync(fileName, contents, CancellationToken.None);
        await File.AppendAllTextAsync(path, "trailing");

        var error = await Assert.ThrowsAsync<IOException>(async () =>
            await root.VerifyAsync(fileName, contents.Length, Digest(contents), CancellationToken.None));

        Assert.Equal("Retained artifact identity, link count, owner, mode or size changed.", error.Message);
    }

    [LinuxX64ArtifactFact]
    public async Task VerificationRejectsAnIdenticalCopyAtTheRetainedArtifactName()
    {
        using var parent = new ParentDirectory();
        await using var root = parent.Allocate("artifacts");
        const string fileName = "result.bin";
        byte[] contents = [1, 2, 3];
        await root.WriteAsync(fileName, contents, CancellationToken.None);
        var path = TestPathUtils.PathUnder(parent.ParentPath, "artifacts", fileName);
        var original = TestPathUtils.PathUnder(parent.ParentPath, "original.bin");
        File.Move(path, original);
        File.Copy(original, path);

        var error = await Assert.ThrowsAsync<IOException>(async () =>
            await root.VerifyAsync(fileName, contents.Length, Digest(contents), CancellationToken.None));

        Assert.Equal("Artifact name no longer identifies its retained file.", error.Message);
        Assert.Equal(contents, await File.ReadAllBytesAsync(original));
        Assert.Equal(contents, await File.ReadAllBytesAsync(path));
        File.Move(original, path, overwrite: true);
        await root.VerifyAsync(fileName, contents.Length, Digest(contents), CancellationToken.None);
    }

    [LinuxX64ArtifactFact]
    public async Task VerificationRejectsAnAdditionalHardLinkUntilItIsRemoved()
    {
        using var parent = new ParentDirectory();
        await using var root = parent.Allocate("artifacts");
        const string fileName = "result.bin";
        byte[] contents = [4, 7, 2];
        var digest = Digest(contents);
        await root.WriteAsync(fileName, contents, CancellationToken.None);
        var path = TestPathUtils.PathUnder(parent.ParentPath, "artifacts", fileName);
        var link = TestPathUtils.PathUnder(parent.ParentPath, "second-name.bin");
        if (CreateHardLink(path, link) != 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError());

        var error = await Assert.ThrowsAsync<IOException>(async () =>
            await root.VerifyAsync(fileName, contents.Length, digest, CancellationToken.None));

        Assert.Equal("Retained artifact identity, link count, owner, mode or size changed.", error.Message);
        File.Delete(link);
        await root.VerifyAsync(fileName, contents.Length, digest, CancellationToken.None);
    }

    [LinuxX64ArtifactFact]
    public async Task VerificationRejectsAnArtifactWhenItsNestedParentNameDisappears()
    {
        using var parent = new ParentDirectory();
        await using var root = parent.Allocate("artifacts");
        byte[] contents = [1, 2, 3];
        var digest = Digest(contents);
        const string result = "run/nested/result.bin";
        const string neighbor = "run/neighbor.bin";
        var nested = TestPathUtils.PathUnder(parent.ParentPath, "artifacts", "run", "nested");
        var moved = TestPathUtils.PathUnder(parent.ParentPath, "artifacts", "run", "moved");
        await root.WriteAsync(result, contents, CancellationToken.None);
        await root.WriteAsync(neighbor, contents, CancellationToken.None);

        Directory.Move(nested, moved);

        var error = await Assert.ThrowsAsync<IOException>(async () =>
            await root.VerifyAsync(result, contents.Length, digest, CancellationToken.None));
        Assert.Equal(2, Assert.IsType<Win32Exception>(error.InnerException).NativeErrorCode);
        Assert.False(Directory.Exists(nested));
        await root.VerifyAsync(neighbor, contents.Length, digest, CancellationToken.None);

        Directory.Move(moved, nested);
        await root.VerifyAsync(result, contents.Length, digest, CancellationToken.None);
    }

    [LinuxX64ArtifactFact]
    public void DirectoryInventoryFollowsTheRetainedDirectoryInsteadOfItsOldName()
    {
        const int currentWorkingDirectory = -100;
        const ulong directoryAndCloseOnExec = 0x10000 | 0x80000;
        const ulong noSymlinks = 0x04;
        using var parent = new ParentDirectory();
        var path = TestPathUtils.PathUnder(parent.ParentPath, "observed");
        var original = TestPathUtils.PathUnder(parent.ParentPath, "original");
        Directory.CreateDirectory(path);
        File.WriteAllText(TestPathUtils.PathUnder(path, "retained.bin"), "");
        using var descriptor = EvidenceLinuxFileSystem.OpenAt2(
            currentWorkingDirectory, path, directoryAndCloseOnExec, 0, noSymlinks);
        Directory.Move(path, original);
        Directory.CreateDirectory(path);
        File.WriteAllText(TestPathUtils.PathUnder(path, "replacement.bin"), "");
        var buffer = new byte[64];
        var reads = 0;

        var inventory = LinuxDirectoryData.ReadNames(buffer, maximumNames: 1, target =>
        {
            reads++;
            return EvidenceLinuxFileSystem.ReadDirectory(descriptor, target);
        }, LinuxProtectedDeployment.InvalidDeployment);

        Assert.Equal("retained.bin", Assert.Single(inventory));
        Assert.True(reads >= 3); // Dot entries plus the retained name do not fit in one block.
        Assert.Equal(0, EvidenceLinuxFileSystem.ReadDirectory(descriptor, buffer));
    }

    [LinuxX64ArtifactFact]
    public void DescriptorFailuresRetainTheKernelErrorAndLeaveTheValidFileUsable()
    {
        const int badFileDescriptor = 9;
        const int notADirectory = 20;
        using var parent = new ParentDirectory();
        var path = TestPathUtils.PathUnder(parent.ParentPath, "retained.bin");
        File.WriteAllBytes(path, [42]);
        using var invalid = new SafeFileHandle(new IntPtr(-1), ownsHandle: false);
        using var descriptor = File.OpenHandle(path);

        var statFailure = Assert.Throws<IOException>(() => EvidenceLinuxFileSystem.StatFd(invalid));
        var enumerationFailure = Assert.Throws<IOException>(() =>
            EvidenceLinuxFileSystem.ReadDirectory(descriptor, new byte[4096]));

        Assert.Equal(badFileDescriptor, Assert.IsType<Win32Exception>(statFailure.InnerException).NativeErrorCode);
        Assert.Equal(notADirectory, Assert.IsType<Win32Exception>(enumerationFailure.InnerException).NativeErrorCode);
        // Unknown resolution flags must reject without falling back to an unguarded open.
        var unsupported = Assert.Throws<PlatformNotSupportedException>(() =>
            EvidenceLinuxFileSystem.OpenAt2(-100, path, 0, 0, 1UL << 63));
        Assert.Equal(22, Assert.IsType<Win32Exception>(unsupported.InnerException).NativeErrorCode);
        Assert.Equal(1UL, EvidenceLinuxFileSystem.StatFd(descriptor).Size);
    }

    [LinuxX64ArtifactFact]
    public async Task DetachedMetadataCopiesTheRealFileIdentityAndSize()
    {
        using var parent = new ParentDirectory();
        await using var root = parent.Allocate("artifacts");
        const string fileName = "sample.bin";
        byte[] contents = [4, 9, 16];
        await root.WriteAsync(fileName, contents, CancellationToken.None);
        var path = TestPathUtils.PathUnder(parent.ParentPath, "artifacts", fileName);
        var modifiedAt = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);
        File.SetLastWriteTimeUtc(path, modifiedAt.UtcDateTime);
        using var handle = File.OpenHandle(path);

        var sampled = EvidenceLinuxFileSystem.StatFd(handle);
        var metadata = LinuxProtectedMetadata.From(sampled);

        Assert.NotEqual(0UL, metadata.Inode);
        Assert.Equal(sampled.Inode, metadata.Inode);
        Assert.Equal(parent.Identity.DeviceMajor, metadata.DeviceMajor);
        Assert.Equal(parent.Identity.DeviceMinor, metadata.DeviceMinor);
        Assert.Equal(parent.Identity.Uid, metadata.Uid);
        Assert.Equal(parent.Identity.Gid, metadata.Gid);
        Assert.Equal(1U, metadata.LinkCount);
        Assert.Equal((ulong)contents.Length, metadata.Length);
        Assert.Equal(sampled.ChangeSeconds, metadata.ChangeSeconds);
        Assert.Equal(sampled.ChangeNanoseconds, metadata.ChangeNanoseconds);
        Assert.Equal(modifiedAt.ToUnixTimeSeconds(), metadata.ModifySeconds);
        Assert.Equal(0U, metadata.ModifyNanoseconds);
    }

    [LinuxX64ArtifactFact]
    public async Task ReadOnlySubdirectoryRejectsWritesWithoutAffectingOtherArtifacts()
    {
        using var parent = new ParentDirectory();
        await using var root = parent.Allocate("artifacts");
        byte[] contents = [1, 2, 3];
        var directory = TestPathUtils.PathUnder(parent.ParentPath, "artifacts", "read-only");
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserExecute);

        var error = await Assert.ThrowsAsync<IOException>(async () =>
            await root.WriteAsync("read-only/result.bin", contents, CancellationToken.None));

        Assert.Equal("Artifact subdirectory owner or mode is unsafe.", error.Message);
        Assert.Empty(Directory.EnumerateFileSystemEntries(directory));
        await root.WriteAsync("result.bin", contents, CancellationToken.None);
        await root.VerifyAsync("result.bin", contents.Length, Digest(contents), CancellationToken.None);
    }

    [LinuxX64ArtifactFact]
    public async Task ReadOnlyNestedDirectoryRejectsWritesWhileItsValidParentRemainsUsable()
    {
        using var parent = new ParentDirectory();
        await using var root = parent.Allocate("artifacts");
        byte[] contents = [1, 2, 3];
        const string kept = "run/kept.bin";
        const string next = "run/next.bin";
        await root.WriteAsync(kept, contents, CancellationToken.None);
        var directory = TestPathUtils.PathUnder(parent.ParentPath, "artifacts", "run", "read-only");
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserExecute);

        var error = await Assert.ThrowsAsync<IOException>(async () =>
            await root.WriteAsync("run/read-only/rejected.bin", contents, CancellationToken.None));

        Assert.Equal("Artifact subdirectory owner or mode is unsafe.", error.Message);
        Assert.Empty(Directory.EnumerateFileSystemEntries(directory));
        var digest = Digest(contents);
        await root.VerifyAsync(kept, contents.Length, digest, CancellationToken.None);
        await root.WriteAsync(next, contents, CancellationToken.None);
        await root.VerifyAsync(next, contents.Length, digest, CancellationToken.None);
    }

    [LinuxX64ArtifactFact]
    public async Task ReplacingTheSelectedParentRejectsAllocationAndBlocksTheRetainedRoot()
    {
        using var workspace = new ParentDirectory();
        var selected = TestPathUtils.PathUnder(workspace.ParentPath, "selected");
        var original = TestPathUtils.PathUnder(workspace.ParentPath, "original");
        CreatePrivateDirectory(selected);
        var identity = EvidenceLinuxArtifactRoot.InspectDirectoryIdentity(selected);
        const string slot = LinuxWorkspaceLayout.ArtifactSlot;
        await using var root = EvidenceLinuxArtifactRoot.Allocate(selected, identity, slot, identity.Uid, identity.Gid);
        const string fileName = "retained.bin";
        byte[] contents = [7, 1, 9];
        await root.WriteAsync(fileName, contents, CancellationToken.None);

        Directory.Move(selected, original);
        CreatePrivateDirectory(selected);
        var operation = EvidenceLinuxArtifactAllocationOperation.None;

        await Assert.ThrowsAsync<IOException>(async () =>
        {
            await using var unexpected = EvidenceLinuxArtifactRoot.Allocate(
                selected, identity, slot, identity.Uid, identity.Gid, out operation);
        });
        Assert.Equal(EvidenceLinuxArtifactAllocationOperation.CheckParentIdentity, operation);

        await AssertReplacementBlocksAccessAsync(root, fileName, contents, "Protected parent path was substituted.");
        Assert.Empty(Directory.EnumerateFileSystemEntries(selected));
        var retainedSlot = TestPathUtils.PathUnder(original, slot);
        Assert.Equal(root.Identity, EvidenceLinuxArtifactRoot.InspectDirectoryIdentity(retainedSlot));
        Assert.Equal(TestPathUtils.PathUnder(retainedSlot, fileName),
            Assert.Single(Directory.EnumerateFileSystemEntries(retainedSlot)));

        Directory.Delete(selected);
        Directory.Move(original, selected);
        await root.VerifyAsync(fileName, contents.Length, Digest(contents), CancellationToken.None);
    }

    [LinuxX64ArtifactFact]
    public async Task CancellationBeforeAllocationLeavesNoSlotAndRejectsFurtherWork()
    {
        using var parent = new ParentDirectory();
        using var caller = new CancellationTokenSource();
        var execution = CreateAllocationExecution(new QualificationTestSupervisor());
        var operation = EvidenceLinuxArtifactAllocationOperation.None;
        caller.Cancel();

        var result = await execution.ExecuteAsync(EvidenceRunStage.Admission, EvidenceRunBudgetLimits.Admission,
            _ => ValueTask.FromResult(parent.Allocate(LinuxWorkspaceLayout.ArtifactSlot, out operation)), caller.Token);
        await using var unexpected = result.Value;

        Assert.Equal(EvidenceWorkerStageOutcome.Cancelled, result.Outcome);
        Assert.Null(result.Value);
        Assert.Equal(EvidenceLinuxArtifactAllocationOperation.None, operation);
        Assert.Empty(Directory.EnumerateFileSystemEntries(parent.ParentPath));
        Assert.Null(execution.TrackOwnedWork(_ => ValueTask.CompletedTask));
        Assert.False(await execution.StopAndDisposeAsync());
        Assert.Equal(EvidenceWorkerTerminalCode.CallerCancelled, execution.TerminalCode);
        Assert.Equal(caller.Token, Assert.IsType<OperationCanceledException>(execution.TerminalException).CancellationToken);
    }

    [LinuxX64ArtifactFact]
    public async Task CancellationAfterAllocationJoinsTheCallbackBeforeClosingTheUnpublishedSlot()
    {
        using var parent = new ParentDirectory();
        using var caller = new CancellationTokenSource();
        var supervisor = new QualificationTestSupervisor();
        var execution = CreateAllocationExecution(supervisor);
        var allocation = new TaskCompletionSource<EvidenceLinuxArtifactRoot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var slot = TestPathUtils.PathUnder(parent.ParentPath, LinuxWorkspaceLayout.ArtifactSlot);
        var guard = TimeSpan.FromSeconds(10);
        var disposedAfterAllocation = false;
        Assert.True(execution.RegisterDisposer(_ =>
        {
            disposedAfterAllocation = allocation.Task.IsCompletedSuccessfully;
            return ValueTask.CompletedTask;
        }));

        EvidenceLinuxArtifactRoot? root = null;
        var stage = execution.ExecuteAsync(EvidenceRunStage.Admission, EvidenceRunBudgetLimits.Admission, _ =>
        {
            root = parent.Allocate(LinuxWorkspaceLayout.ArtifactSlot);
            caller.Cancel();
            return new ValueTask<EvidenceLinuxArtifactRoot>(allocation.Task);
        }, caller.Token).AsTask();

        try
        {
            await supervisor.AdmissionClosed.WaitAsync(guard);
            Assert.NotNull(root);
            Assert.Equal(EvidenceWorkerTerminalCode.CallerCancelled, execution.TerminalCode);
            var cleanup = execution.StopAndDisposeAsync().AsTask();
            Assert.False(cleanup.IsCompleted);
            Assert.False(stage.IsCompleted);
            await EvidenceObservationWorkerExecution.DisposeSettledWorkerOutputAsync(execution, root);
            Assert.Contains(slot, OpenDescriptorTargets());

            // Even a successful late callback must not publish the retained root.
            allocation.SetResult(root);
            var result = await stage.WaitAsync(guard);
            Assert.Equal(EvidenceWorkerStageOutcome.Cancelled, result.Outcome);
            Assert.Null(result.Value);
            Assert.False(await cleanup.WaitAsync(guard));
            Assert.True(disposedAfterAllocation);
            Assert.True(execution.OwnWorkStopped);
            Assert.Equal(caller.Token, Assert.IsType<OperationCanceledException>(execution.TerminalException).CancellationToken);
            await EvidenceObservationWorkerExecution.DisposeSettledWorkerOutputAsync(execution, root);
            Assert.DoesNotContain(slot, OpenDescriptorTargets());
            Assert.Empty(Directory.EnumerateFileSystemEntries(slot));
        }
        finally
        {
            allocation.TrySetCanceled();
            await stage.WaitAsync(guard);
            await execution.StopAndDisposeAsync().AsTask().WaitAsync(guard);
            if (root is not null) await root.DisposeAsync();
        }
    }

    private static EvidenceWorkerExecution CreateAllocationExecution(QualificationTestSupervisor supervisor) => new(
        supervisor, TimeProvider.System, jobRemaining: TimeSpan.FromMinutes(2),
        cleanupAllowance: TimeSpan.FromSeconds(30), stoppingAllowance: TimeSpan.FromSeconds(20),
        fatalTermination: static message => new InvalidOperationException(message));

    [LinuxX64ArtifactFact]
    public async Task AllocationRejectsUnexpectedParentOwnerAndGroupBeforeSlotCreation()
    {
        using var parent = new ParentDirectory();
        var mismatches = new[]
        {
            (ExpectedUid: DifferentId(parent.Identity.Uid), ExpectedGid: parent.Identity.Gid),
            (ExpectedUid: parent.Identity.Uid, ExpectedGid: DifferentId(parent.Identity.Gid)),
        };

        foreach (var (expectedUid, expectedGid) in mismatches)
        {
            var operation = EvidenceLinuxArtifactAllocationOperation.None;
            var error = Assert.Throws<IOException>(() => EvidenceLinuxArtifactRoot.Allocate(
                parent.ParentPath, parent.Identity, "rejected", expectedUid, expectedGid, out operation));

            Assert.Equal("Protected parent identity or policy changed.", error.Message);
            Assert.Equal(EvidenceLinuxArtifactAllocationOperation.CheckParentIdentity, operation);
            Assert.Empty(Directory.EnumerateFileSystemEntries(parent.ParentPath));
        }

        await using var root = parent.Allocate("accepted");
        byte[] contents = [7, 3, 9];
        await root.WriteAsync("nested/result.bin", contents, CancellationToken.None);
        await root.VerifyAsync("nested/result.bin", contents.Length, Digest(contents), CancellationToken.None);
    }

    [LinuxX64ArtifactFact]
    public async Task AllocationRejectsALinkedParentEvenWithTheTargetsIdentity()
    {
        const int tooManySymbolicLinks = 40;
        using var staging = new ParentDirectory();
        using var target = new ParentDirectory();
        var link = TestPathUtils.PathUnder(staging.ParentPath, "linked-parent");
        Directory.CreateSymbolicLink(link, target.ParentPath);
        var operation = EvidenceLinuxArtifactAllocationOperation.None;

        var error = await Assert.ThrowsAsync<IOException>(async () =>
        {
            await using var unexpected = EvidenceLinuxArtifactRoot.Allocate(
                link, target.Identity, "artifacts", target.Identity.Uid, target.Identity.Gid, out operation);
        });

        Assert.Equal(EvidenceLinuxArtifactAllocationOperation.OpenParent, operation);
        Assert.Equal(tooManySymbolicLinks, Assert.IsType<Win32Exception>(error.InnerException).NativeErrorCode);
        Assert.Empty(Directory.EnumerateFileSystemEntries(target.ParentPath));
    }

    [LinuxX64ArtifactFact]
    public async Task ReplacingTheRootNamePreventsWritesAndVerificationUntilTheOriginalIsRestored()
    {
        using var parent = new ParentDirectory();
        await using var root = parent.Allocate("artifacts");
        const string fileName = "retained.bin";
        byte[] contents = [10, 2, 5];
        await root.WriteAsync(fileName, contents, CancellationToken.None);
        var rootPath = TestPathUtils.PathUnder(parent.ParentPath, "artifacts");
        var renamedRootPath = TestPathUtils.PathUnder(parent.ParentPath, "original-root");
        Directory.Move(rootPath, renamedRootPath);
        CreatePrivateDirectory(rootPath);

        await AssertReplacementBlocksAccessAsync(root, fileName, contents, "Artifact root name was replaced or unlinked.");
        Assert.Empty(Directory.EnumerateFileSystemEntries(rootPath));
        Assert.Equal(contents, await File.ReadAllBytesAsync(TestPathUtils.PathUnder(renamedRootPath, fileName)));
        Directory.Delete(rootPath);
        Directory.Move(renamedRootPath, rootPath);
        await root.VerifyAsync(fileName, contents.Length, Digest(contents), CancellationToken.None);
    }

    private static async Task AssertReplacementBlocksAccessAsync(
        EvidenceLinuxArtifactRoot root, string fileName, byte[] contents, string expectedError)
    {
        var writeError = await Assert.ThrowsAsync<IOException>(async () =>
            await root.WriteAsync("new.bin", contents, CancellationToken.None));
        var verifyError = await Assert.ThrowsAsync<IOException>(async () =>
            await root.VerifyAsync(fileName, contents.Length, Digest(contents), CancellationToken.None));

        Assert.Equal(expectedError, writeError.Message);
        Assert.Equal(expectedError, verifyError.Message);
        Assert.Equal(contents.Length, root.ReservedBytes);
    }

    [LinuxX64ArtifactFact]
    public async Task VerificationChecksParentRootAndFileModesIndependently()
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        using var parent = new ParentDirectory();
        await using var root = parent.Allocate("artifacts");
        const string fileName = "result.bin";
        byte[] contents = [1, 2, 3];
        var digest = Digest(contents);
        await root.WriteAsync(fileName, contents, CancellationToken.None);

        var rootPath = TestPathUtils.PathUnder(parent.ParentPath, "artifacts");
        var filePath = TestPathUtils.PathUnder(rootPath, fileName);
        var checks = new[]
        {
            (Path: parent.ParentPath, Permission: UnixFileMode.GroupExecute, Message: "Protected parent owner or mode changed."),
            (Path: rootPath, Permission: UnixFileMode.GroupExecute, Message: "Artifact root identity or policy changed."),
            (Path: filePath, Permission: UnixFileMode.GroupRead, Message: "Retained artifact identity, link count, owner, mode or size changed."),
        };
        foreach (var check in checks)
        {
            var original = GetUnixFileMode(check.Path);
            File.SetUnixFileMode(check.Path, original | check.Permission);
            try
            {
                var error = await Assert.ThrowsAsync<IOException>(async () =>
                    await root.VerifyAsync(fileName, contents.Length, digest, CancellationToken.None));
                Assert.Equal(check.Message, error.Message);
            }
            finally { File.SetUnixFileMode(check.Path, original); }

            await root.VerifyAsync(fileName, contents.Length, digest, CancellationToken.None);
        }
    }

    [LinuxX64ArtifactFact]
    public async Task OversizedUtf8SubdirectoryReturnsTheKernelErrorAndLeavesItsParentUsable()
    {
        const int nameTooLong = 36;
        using var parent = new ParentDirectory();
        await using var root = parent.Allocate("artifacts");
        byte[] contents = [1, 2, 3];
        var oversizedName = new string('\u00e9', 128);
        await root.WriteAsync("run/before.bin", contents, CancellationToken.None);

        var error = await Assert.ThrowsAsync<IOException>(async () =>
            await root.WriteAsync($"run/{oversizedName}/result.bin", contents, CancellationToken.None));

        Assert.Equal("Could not create an artifact subdirectory.", error.Message);
        Assert.Equal(nameTooLong, Assert.IsType<Win32Exception>(error.InnerException).NativeErrorCode);
        var directory = TestPathUtils.PathUnder(parent.ParentPath, "artifacts", "run");
        Assert.Equal(TestPathUtils.PathUnder(directory, "before.bin"), Assert.Single(Directory.EnumerateFileSystemEntries(directory)));
        await root.WriteAsync("run/after.bin", contents, CancellationToken.None);
        await root.VerifyAsync("run/after.bin", contents.Length, Digest(contents), CancellationToken.None);
    }

    [LinuxX64ArtifactFact]
    public async Task InvalidPathsPreCanceledWritesAndDisposedRootsFailClosed()
    {
        using var parent = new ParentDirectory();
        await using var root = parent.Allocate("artifacts");
        byte[] contents = [4, 2];

        var artifactDirectory = TestPathUtils.PathUnder(parent.ParentPath, "artifacts");
        string[] invalidPaths =
        [
            "../outside.bin",
            TestPathUtils.PathUnder(artifactDirectory, "absolute.bin"),
            "reports//item.bin",
            new string('a', 256),
            string.Concat(Enumerable.Repeat("segment/", 512)) + "item.bin",
        ];
        foreach (var invalidPath in invalidPaths)
        {
            var error = await Assert.ThrowsAsync<ArgumentException>(async () =>
                await root.WriteAsync(invalidPath, contents, CancellationToken.None));
            Assert.Equal("path", error.ParamName);
        }
        Assert.Empty(Directory.EnumerateFileSystemEntries(artifactDirectory));

        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await root.WriteAsync(
            "cancelled/item.bin", contents, canceled.Token));
        Assert.False(File.Exists(TestPathUtils.PathUnder(parent.ParentPath, "artifacts", "cancelled", "item.bin")));

        await root.DisposeAsync();
        await root.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await root.WriteAsync(
            "after-dispose.bin", contents, CancellationToken.None));
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await root.VerifyAsync(
            "after-dispose.bin", contents.Length, Digest(contents), CancellationToken.None));
    }

    [DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static extern int CreateHardLink(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string existingPath,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string newPath);

    private static string Digest(byte[] contents) => Convert.ToHexString(SHA256.HashData(contents));

    /// <summary>Expose a known length and fail only when the stream tries to read the bytes.</summary>
    private sealed class FailingWriteBuffer : MemoryManager<byte>
    {
        internal ReadOnlyMemory<byte> Contents => CreateMemory(3);

        public override Span<byte> GetSpan() => throw new IOException("test memory access failed");
        public override MemoryHandle Pin(int elementIndex = 0) => throw new IOException("test memory pin failed");
        public override void Unpin() { }
        protected override void Dispose(bool disposing) { }
    }

    private static FileStream OpenRetainedSample() =>
        new(TestPathUtils.PathUnder(Path.GetTempPath(), $"appsurface-artifact-sample-{Guid.NewGuid():N}"),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, bufferSize: 4096, FileOptions.DeleteOnClose);

    private static uint DifferentId(uint value) => value == uint.MaxValue ? value - 1 : value + 1;

    private static void CreatePrivateDirectory(string path)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static UnixFileMode GetUnixFileMode(string path)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        return File.GetUnixFileMode(path);
    }

    private sealed class ParentDirectory : IDisposable
    {
        internal ParentDirectory()
        {
            ParentPath = Directory.CreateTempSubdirectory("evidence-linux-artifact-root-").FullName;
            try
            {
                Identity = EvidenceLinuxArtifactRoot.InspectDirectoryIdentity(ParentPath);
            }
            catch
            {
                Directory.Delete(ParentPath, recursive: true);
                throw;
            }
        }

        internal string ParentPath { get; }
        internal EvidenceLinuxArtifactIdentity Identity { get; }

        internal EvidenceLinuxArtifactRoot Allocate(string slotName) => EvidenceLinuxArtifactRoot.Allocate(
            ParentPath, Identity, slotName, Identity.Uid, Identity.Gid);

        internal EvidenceLinuxArtifactRoot Allocate(string slotName,
            out EvidenceLinuxArtifactAllocationOperation operation) => EvidenceLinuxArtifactRoot.Allocate(
            ParentPath, Identity, slotName, Identity.Uid, Identity.Gid, out operation);

        public void Dispose() => Directory.Delete(ParentPath, recursive: true);
    }

    private sealed class LinuxX64ArtifactFactAttribute : FactAttribute
    {
        public LinuxX64ArtifactFactAttribute()
        {
            if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64
                || Environment.IsPrivilegedProcess)
                Skip = "Requires non-root Linux x64 with openat2 artifact storage.";
        }
    }

    private sealed class UnsupportedArtifactPlatformFactAttribute : FactAttribute
    {
        public UnsupportedArtifactPlatformFactAttribute()
        {
            if (OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture == Architecture.X64)
                Skip = "Requires a platform without Linux x64 artifact storage.";
        }
    }
}
