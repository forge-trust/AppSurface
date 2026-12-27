using System.ComponentModel;
using System.Security.Principal;
using ForgeTrust.AppSurface.Evidence.Coverage;
using ForgeTrust.AppSurface.Evidence.Validation;
using static ForgeTrust.AppSurface.Testing.TestPathUtils;

namespace ForgeTrust.AppSurface.Aspire.Tests;

public sealed class LocalEvidenceOutputClaimTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("local-output-claim-").FullName;

    [Fact]
    public void Create_HandlesMissingParentsAndOrdinaryNamesWithoutDeletingOutput()
    {
        var output = PathUnder(_root, "missing parent", "reports.v1", "local evidence");
        using (var claim = LocalEvidenceOutputClaim.Create(output))
        {
            Assert.True(Directory.Exists(output));
            File.WriteAllText(PathUnder(output, "plan.json"), "plan");
            claim.CapturePlan();
            claim.VerifyPlan();
        }

        Assert.Equal("plan", File.ReadAllText(PathUnder(output, "plan.json")));
        Assert.Throws<ValidationUsageException>(() => LocalEvidenceOutputClaim.Create(output));
    }

    [Fact]
    public void Create_RestrictsTheFreshDirectoryBeforeThePlanIsWritten()
    {
        var output = PathUnder(_root, "private");
        using var claim = LocalEvidenceOutputClaim.Create(output, beforeOpen: () =>
        {
            if (OperatingSystem.IsWindows())
            {
                var security = new DirectoryInfo(output).GetAccessControl();
                Assert.True(security.AreAccessRulesProtected);
                using var identity = WindowsIdentity.GetCurrent();
                Assert.Equal(identity.User, security.GetOwner(typeof(SecurityIdentifier)));
            }
            else
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(output));
            }
        });
        claim.VerifyIdentity();
    }

    [Fact]
    public async Task ProofSummary_RefusesMissingOrRedirectedOutput()
    {
        var output = PathUnder(_root, "claimed");
        using var claim = LocalEvidenceOutputClaim.Create(output);
        await Assert.ThrowsAnyAsync<IOException>(() => claim.AppendProofSummaryAsync("note"));
        var proof = Directory.CreateDirectory(PathUnder(output, "proof"));
        await Assert.ThrowsAnyAsync<IOException>(() => claim.AppendProofSummaryAsync("note"));
        Assert.Empty(proof.EnumerateFileSystemInfos());
        if (OperatingSystem.IsWindows()) return;

        var target = PathUnder(_root, "caller-data");
        await File.WriteAllTextAsync(target, "preserve");
        File.CreateSymbolicLink(PathUnder(proof.FullName, "evidence-summary.md"), target);
        await Assert.ThrowsAnyAsync<IOException>(() => claim.AppendProofSummaryAsync("note"));
        Assert.Equal("preserve", await File.ReadAllTextAsync(target));
    }

    [Fact]
    public void Create_PreservesValidHostSpecificOutputNames()
    {
        if (OperatingSystem.IsWindows()) return;
        var output = PathUnder(_root, "evidence:one");
        using var claim = LocalEvidenceOutputClaim.Create(output);
        claim.CapturePlan();
        claim.VerifyPlan();
        Assert.True(Directory.Exists(output));
    }

    [Fact]
    public void Create_RejectsExistingEmptyDirectoriesAndFiles()
    {
        var directory = Directory.CreateDirectory(PathUnder(_root, "empty")).FullName;
        var file = PathUnder(_root, "existing-file");
        File.WriteAllText(file, "caller data");

        Assert.Throws<ValidationUsageException>(() => LocalEvidenceOutputClaim.Create(directory));
        Assert.Throws<ValidationUsageException>(() => LocalEvidenceOutputClaim.Create(file));
        Assert.Empty(Directory.GetFileSystemEntries(directory));
        Assert.Equal("caller data", File.ReadAllText(file));
    }

    [Fact]
    public void Create_RejectsRootAndFileParentsWithoutChangingCallerData()
    {
        Assert.Throws<ValidationUsageException>(() => LocalEvidenceOutputClaim.Create(Path.GetPathRoot(_root)!));

        var parent = PathUnder(_root, "file-parent");
        File.WriteAllText(parent, "caller data");
        Assert.ThrowsAny<IOException>(() => LocalEvidenceOutputClaim.Create(PathUnder(parent, "output")));
        Assert.Equal("caller data", File.ReadAllText(parent));
    }

    [Theory]
    [InlineData(true, 80, true)]
    [InlineData(true, 183, true)]
    [InlineData(true, 17, false)]
    [InlineData(false, 17, true)]
    [InlineData(false, 80, false)]
    [InlineData(false, 183, false)]
    [InlineData(true, 13, false)]
    [InlineData(false, 13, false)]
    public void CreateFailure_MapsPlatformCollisionCodesAndPreservesOtherErrors(
        bool isWindows, int error, bool isCollision)
    {
        var failure = LocalEvidenceOutputClaim.GetDirectoryCreationFailure(isWindows, error);
        if (isCollision)
        {
            Assert.IsType<ValidationUsageException>(failure);
            return;
        }

        var ioFailure = Assert.IsType<IOException>(failure);
        Assert.Equal(error, Assert.IsType<Win32Exception>(ioFailure.InnerException).NativeErrorCode);
    }

    [Fact]
    public void Create_RefusesDisappearanceBeforeOpeningAndLeavesMovedDirectoryUntouched()
    {
        var output = PathUnder(_root, "claimed");
        var moved = PathUnder(_root, "moved");
        Assert.ThrowsAny<IOException>(() => LocalEvidenceOutputClaim.Create(output,
            beforeOpen: () => Directory.Move(output, moved)));
        Assert.False(Directory.Exists(output));
        Assert.Empty(Directory.GetFileSystemEntries(moved));
    }

    // Value: protects=an output claim accepts only the directory it created;
    // fails_when=a replacement private directory is accepted before the first handle opens;
    // why_new=existing race tests cover disappearance or replacement after opening;
    // seam=none; no_claim=the deterministic race does not prove native atomic creation on every filesystem.
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Create_RejectsReplacementBeforeOpeningAndPreservesCallerData(bool replace, bool addFile)
    {
        var output = PathUnder(_root, "claimed");
        var moved = PathUnder(_root, "moved");
        Assert.ThrowsAny<IOException>(() =>
        {
            using var claim = LocalEvidenceOutputClaim.Create(output, beforeOpen: () =>
            {
                if (replace)
                {
                    Directory.Move(output, moved);
                    using var replacement = LocalEvidenceOutputClaim.Create(output);
                }
                if (addFile) File.WriteAllText(PathUnder(output, "caller-data"), "preserve");
            });
        });
        if (replace) Assert.Empty(Directory.GetFileSystemEntries(moved));
        if (addFile) Assert.Equal("preserve", File.ReadAllText(PathUnder(output, "caller-data")));
        else Assert.Empty(Directory.GetFileSystemEntries(output));
    }

    [Fact]
    public void Create_RechecksBothHandlesAndReleasesThemOnReplacement()
    {
        var output = PathUnder(_root, "claimed");
        var moved = PathUnder(_root, "moved");
        Assert.ThrowsAny<IOException>(() => LocalEvidenceOutputClaim.Create(output, beforeVerify: () =>
        {
            // Windows can reject the rename itself while the handle is retained.
            Directory.Move(output, moved);
            Directory.CreateDirectory(output);
            File.WriteAllText(PathUnder(output, "foreign"), "caller");
        }));
        if (Directory.Exists(moved))
        {
            Assert.Empty(Directory.GetFileSystemEntries(moved));
            Assert.Equal("caller", File.ReadAllText(PathUnder(output, "foreign")));
        }
        else
        {
            Assert.True(OperatingSystem.IsWindows());
            Directory.Move(output, moved);
        }
    }

    [Fact]
    public void Create_PreservesAReplacementAtTheStagingPathWhenPublicationFails()
    {
        if (OperatingSystem.IsWindows()) return;

        var output = PathUnder(_root, "output");
        var moved = PathUnder(_root, "moved");
        var replacement = string.Empty;
        var error = Assert.ThrowsAny<IOException>(() => LocalEvidenceOutputClaim.Create(output, beforePublish: stage =>
        {
            Directory.Move(stage, moved);
            Directory.CreateDirectory(stage);
            replacement = PathUnder(stage, "foreign");
            File.WriteAllText(replacement, "keep");
        }));

        Assert.Contains("source changed", error.Message, StringComparison.Ordinal);
        Assert.False(Path.Exists(output));
        Assert.Empty(Directory.GetFileSystemEntries(moved));
        Assert.Equal("keep", File.ReadAllText(replacement));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Create_PreservesThePublicationWinnerAndRetiresOnlyEmptyStaging(bool populated)
    {
        var output = PathUnder(_root, "output");
        var stage = string.Empty;
        var winner = PathUnder(output, "winner");
        Assert.Throws<ValidationUsageException>(() => LocalEvidenceOutputClaim.Create(output, beforePublish: path =>
        {
            stage = path;
            Directory.CreateDirectory(output);
            File.WriteAllText(winner, "other caller");
            if (populated) File.WriteAllText(PathUnder(stage, "foreign"), "keep");
        }));

        Assert.Equal("other caller", File.ReadAllText(winner));
        Assert.Equal(populated, Directory.Exists(stage));
        if (populated) Assert.Equal("keep", File.ReadAllText(PathUnder(stage, "foreign")));
    }

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("nested/output")]
    public void PublishFreshOutputDirectory_RejectsNonLeafNamesBeforeMovingTheStage(string name)
    {
        using var parent = CoverageRunOutputLease.AcquireArtifactDirectory(_root, createMissing: false, requirePrivate: false);
        Assert.NotNull(parent);
        using var stage = parent.CreateArtifactDirectory("stage", allowWindowsRenameSharing: true);
        Assert.Throws<IOException>(() => parent.PublishFreshOutputDirectory("stage", name, stage.ArtifactDirectoryIdentity));
        stage.VerifyArtifactBinding();
        Assert.Empty(Directory.GetFileSystemEntries(stage.ArtifactDirectoryPath));
    }

    [Fact]
    public void Create_RejectsOversizedFinalNameAndPreservesParent()
    {
        var output = PathUnder(_root, new string('x', 300));

        var error = Assert.Throws<IOException>(() => LocalEvidenceOutputClaim.Create(output));

        Assert.IsType<Win32Exception>(error.InnerException);
        Assert.Empty(Directory.GetFileSystemEntries(_root));
    }

    [Fact]
    public async Task Create_OnlyOneConcurrentCallerCanClaimAnEmptyDirectory()
    {
        var output = PathUnder(_root, "shared");
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = Enumerable.Range(0, 2).Select(_ => Task.Run(async () =>
        {
            await start.Task;
            try { return LocalEvidenceOutputClaim.Create(output); }
            catch (ValidationUsageException) { return null; }
        })).ToArray();
        start.SetResult();
        var claims = await Task.WhenAll(attempts);
        using var first = claims[0];
        using var second = claims[1];
        Assert.Single(claims, claim => claim is not null);
        Assert.Single(claims, claim => claim is null);
        Assert.Empty(Directory.GetFileSystemEntries(output));
        Assert.Equal(output, Assert.Single(Directory.GetFileSystemEntries(_root)));
    }

    [Theory]
    [InlineData("bytes")]
    [InlineData("length")]
    [InlineData("addition")]
    [InlineData("removal")]
    [InlineData("replacement")]
    [InlineData("empty-directory")]
    [InlineData("directory-replacement")]
    [InlineData("directory-type-change")]
    public void VerifyPlan_RejectsChangedInventoryOrBytes(string change)
    {
        var output = PathUnder(_root, "output");
        using var claim = LocalEvidenceOutputClaim.Create(output);
        var plan = Directory.CreateDirectory(PathUnder(output, "plan")).FullName;
        var file = PathUnder(plan, "plan.json");
        File.WriteAllText(file, "abc");
        Directory.CreateDirectory(PathUnder(plan, "empty"));
        claim.CapturePlan();
        claim.VerifyPlan();

        switch (change)
        {
            case "bytes": File.WriteAllText(file, "xyz"); break;
            case "length": File.WriteAllText(file, "longer plan"); break;
            case "addition": File.WriteAllText(PathUnder(plan, "extra"), "extra"); break;
            case "removal": File.Delete(file); break;
            case "replacement":
                File.Move(file, PathUnder(_root, "original"));
                File.WriteAllText(file, "abc");
                break;
            case "empty-directory": Directory.Delete(PathUnder(plan, "empty")); break;
            case "directory-replacement":
                Directory.Move(PathUnder(plan, "empty"), PathUnder(_root, "original-empty"));
                Directory.CreateDirectory(PathUnder(plan, "empty"));
                break;
            case "directory-type-change":
                Directory.Delete(PathUnder(plan, "empty"));
                File.WriteAllText(PathUnder(plan, "empty"), "caller data");
                break;
            default: throw new ArgumentOutOfRangeException(nameof(change));
        }

        Assert.ThrowsAny<IOException>(claim.VerifyPlan);
        claim.VerifyIdentity();
    }

    [Theory]
    [InlineData(0, 100_000, false)]
    [InlineData(99_999, 1, false)]
    [InlineData(100_000, 0, false)]
    [InlineData(99_999, 2, true)]
    [InlineData(100_000, 1, true)]
    public void PlanEntryLimit_RejectsOnlyInventoriesOverTheSupportedBound(
        int currentCount, int additionalCount, bool exceedsLimit)
    {
        if (exceedsLimit)
        {
            Assert.Throws<IOException>(() =>
                LocalEvidenceOutputClaim.EnsureEntryCountWithinLimit(currentCount, additionalCount));
            return;
        }

        LocalEvidenceOutputClaim.EnsureEntryCountWithinLimit(currentCount, additionalCount);
    }

    [Fact]
    public void CapturePlan_RejectsTreesBeyondTheSupportedDepthWithoutDeletingThem()
    {
        var output = PathUnder(_root, "output");
        using var claim = LocalEvidenceOutputClaim.Create(output);
        var current = output;
        for (var depth = 0; depth <= 64; depth++)
        {
            current = PathUnder(current, "d");
            Directory.CreateDirectory(current);
        }

        Assert.Throws<IOException>(claim.CapturePlan);
        Assert.True(Directory.Exists(current));
    }

    [Fact]
    public void PlanLifecycle_RequiresCaptureOnceAndRejectsUseAfterDisposal()
    {
        var claim = LocalEvidenceOutputClaim.Create(PathUnder(_root, "output"));
        Assert.Throws<InvalidOperationException>(claim.VerifyPlan);
        claim.CapturePlan();
        Assert.Throws<InvalidOperationException>(claim.CapturePlan);
        claim.Dispose();
        claim.Dispose();
        Assert.Throws<ObjectDisposedException>(claim.VerifyIdentity);
        Assert.Throws<ObjectDisposedException>(claim.VerifyPlan);
        Assert.Throws<ObjectDisposedException>(claim.CapturePlan);
    }

    [Fact]
    public void VerifyIdentity_RejectsReplacedOutputOrParent()
    {
        // Windows retains handles without delete sharing, which prevents these renames outright.
        if (OperatingSystem.IsWindows()) return;
        var parent = Directory.CreateDirectory(PathUnder(_root, "parent")).FullName;
        var output = PathUnder(parent, "output");
        using var claim = LocalEvidenceOutputClaim.Create(output);
        claim.CapturePlan();
        Directory.Move(output, PathUnder(parent, "original"));
        Assert.ThrowsAny<IOException>(claim.VerifyIdentity);
        Assert.ThrowsAny<IOException>(claim.VerifyPlan);
        Directory.CreateDirectory(output);
        Assert.ThrowsAny<IOException>(claim.VerifyIdentity);
        Assert.ThrowsAny<IOException>(claim.VerifyPlan);
        Assert.Empty(Directory.GetFileSystemEntries(output));

        Directory.Move(parent, PathUnder(_root, "original-parent"));
        Directory.CreateDirectory(output);
        Assert.ThrowsAny<IOException>(claim.VerifyIdentity);
        Assert.Empty(Directory.GetFileSystemEntries(output));
    }

    [Fact]
    public void Links_AreRejectedInParentAndPlan()
    {
        // Creating symbolic links on Windows can require privileges unavailable to the test account.
        if (OperatingSystem.IsWindows()) return;
        var target = Directory.CreateDirectory(PathUnder(_root, "target")).FullName;
        var link = PathUnder(_root, "link");
        Directory.CreateSymbolicLink(link, target);
        Assert.ThrowsAny<IOException>(() => LocalEvidenceOutputClaim.Create(PathUnder(link, "output")));
        Assert.Empty(Directory.GetFileSystemEntries(target));

        var output = PathUnder(_root, "output");
        using var claim = LocalEvidenceOutputClaim.Create(output);
        File.WriteAllText(PathUnder(target, "data"), "caller data");
        File.CreateSymbolicLink(PathUnder(output, "linked-file"), PathUnder(target, "data"));
        Assert.ThrowsAny<IOException>(claim.CapturePlan);
        Assert.Equal("caller data", File.ReadAllText(PathUnder(target, "data")));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
