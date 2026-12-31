using System.Diagnostics;
using System.Text;
using System.Text.Json;
using ForgeTrust.AppSurface.Evidence.Aspire;
using ForgeTrust.AppSurface.Evidence.Validation;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Aspire.Tests;

public sealed class RepositoryGitChangesTests(RepositoryGitChangesTests.RepositoryTemplate template)
    : IClassFixture<RepositoryGitChangesTests.RepositoryTemplate>, IDisposable
{
    private readonly string _root = TestPathUtils.PathUnder(template.Workspace, Guid.NewGuid().ToString("N"));
    private readonly RepositoryGitChanges _collector = new();

    [Fact]
    public async Task ReadBoundedAsync_DrainsThePipeAfterOutputLimitIsExceeded()
    {
        using var stream = new MemoryStream(new byte[32 * 1024]);
        var overflowCount = 0;

        var output = await RepositoryGitChanges.ReadBoundedAsync(stream, 8, () => overflowCount++, CancellationToken.None);

        Assert.Null(output);
        Assert.Equal(stream.Length, stream.Position);
        Assert.Equal(1, overflowCount);
    }

    [Fact]
    public async Task ReadBoundedAsync_AcceptsExactLimitWithoutReportingOverflow()
    {
        var expected = Enumerable.Range(0, 8).Select(value => (byte)value).ToArray();
        using var stream = new MemoryStream(expected);

        var output = await RepositoryGitChanges.ReadBoundedAsync(
            stream, expected.Length, () => Assert.Fail("The exact limit is allowed."), CancellationToken.None);

        Assert.Equal(expected, output);
    }

    [Fact]
    public async Task ReadBoundedAsync_TypesReaderFailureAsUnconfirmedGitCapture()
    {
        using var stream = new FailingReadStream();
        var reader = RepositoryGitChanges.ReadBoundedAsync(
            stream, 8, () => Assert.Fail("A read failure is not an overflow."), CancellationToken.None);

        await Assert.ThrowsAsync<IOException>(() => reader);

        var failure = await Assert.ThrowsAsync<EvidenceCommandException>(() => EvidenceProcessShutdown.ConfirmAsync(
            () => { }, () => Task.CompletedTask, [reader], TimeSpan.FromSeconds(1), EvidenceCommandException.CaptureFailedCode));

        Assert.Equal(EvidenceCommandException.CaptureFailedCode, failure.Code);
        Assert.True(failure.CleanupUnconfirmed);
    }

    [Fact]
    public async Task CollectLocalAsync_CombinesCommittedStagedUnstagedAndUntrackedChanges()
    {
        Initialize();
        Write("tracked.txt", "base\n");
        Write("removed.txt", "remove\n");
        var baseCommit = CommitAll("base");
        Write("committed.txt", "commit\n");
        var head = CommitAll("change");
        Write("staged.txt", "staged\n");
        Git("add", "staged.txt");
        Write("tracked.txt", "base\nworktree\n");
        Git("rm", "-q", "removed.txt");
        Write("new.txt", "untracked\n");
        Write("ignored.bin", "ignored\n");
        Write(".gitignore", "ignored.bin\n");

        var result = await _collector.CollectLocalAsync(_root, baseCommit, CancellationToken.None);

        Assert.Equal(head, result.HeadCommit);
        Assert.Equal(baseCommit, result.BaseCommit);
        Assert.Contains(result.Paths, p => p.Path == "committed.txt");
        Assert.Contains(result.Paths, p => p.Path == "staged.txt");
        Assert.Contains(result.Paths, p => p.Path == "tracked.txt");
        Assert.Contains(result.Paths, p => p.Path == "removed.txt" && p.Kind == "deleted");
        Assert.Contains(result.Paths, p => p.Path == "new.txt");
        Assert.DoesNotContain(result.Paths, p => p.Path == "ignored.bin");
        var changedDigest = result.SourceDigest;
        Write("tracked.txt", "base\nsecond edit\n");
        Assert.NotEqual(changedDigest, (await _collector.CollectLocalAsync(_root, baseCommit, CancellationToken.None)).SourceDigest);
    }

    [Fact]
    public async Task CollectLocalAsync_HashesContentBelowWhitespaceOnlyDirectories()
    {
        Initialize();
        Write("tracked.txt", "baseline");
        var head = CommitAll("base");
        // Win32 trims trailing ASCII spaces, so use an em space on that platform.
        var path = OperatingSystem.IsWindows() ? "assets/\u2003/file.txt" : "assets/ /  /file.txt";
        Write(path, "before");

        var before = await _collector.CollectLocalAsync(_root, head, CancellationToken.None);
        Assert.Equal(path, Assert.Single(before.Paths).Path);
        Write(path, "after");
        var after = await _collector.CollectLocalAsync(_root, head, CancellationToken.None);
        Assert.NotEqual(before.SourceDigest, after.SourceDigest);
    }

    [Fact]
    public async Task LocalInventory_PreservesUntrackedBytesAndIndexGuardsAcrossTheCombinedLimit()
    {
        Initialize();
        Write(".gitignore", "*.ignored\n");
        Write("tracked.cs", "tracked");
        CommitAll("base");
        Write("nested/H literal prefix.cs", "new");
        Write(" café file.txt", "new");
        Write("other.ignored", "excluded");
        Write("staged.cs", "in index");
        Git("add", "staged.cs");

        // Compare Git's NUL-delimited bytes directly, independent of the Windows console code page.
        var expected = RunGit(_root, "ls-files", "--others", "--exclude-standard", "-z");
        Assert.NotEmpty(expected);
        Assert.Equal((byte)' ', expected[0]);
        Assert.Equal(expected, await RepositoryGitChanges.ReadLocalInventoryAsync(_root, CancellationToken.None));
        Assert.Equal(expected, await RepositoryGitChanges.ReadLocalInventoryAsync(_root, CancellationToken.None, combinedLimit: 1));

        Git("update-index", "--assume-unchanged", "tracked.cs");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RepositoryGitChanges.ReadLocalInventoryAsync(_root, CancellationToken.None, combinedLimit: 1));
    }

    [Fact]
    public void TrackedStatus_RequiresTheCompleteMatchingBranchHeaderAndNoChangeRecords()
    {
        var head = new string('a', 40);
        var header = $"# branch.oid {head}\0# branch.head (detached)\0";
        bool Clean(string value) => RepositoryGitChanges.MatchesCleanTrackedHead(Encoding.UTF8.GetBytes(value), head);

        Assert.True(Clean(header));
        Assert.True(Clean(header + "# branch.upstream origin/main\0# branch.ab +? -?\0"));
        Assert.False(Clean(""));
        Assert.False(Clean(header.TrimEnd('\0')));
        Assert.False(Clean($"# branch.oid {head}\0# branch.head \0"));
        Assert.False(Clean(header + "# branch.oid " + head + "\0"));
        Assert.False(Clean(header + "# branch.upstream origin/main\0" + "1 .M N... file.txt\0"));
        Assert.False(Clean(header.Replace(head, new string('b', 40), StringComparison.Ordinal)));
        Assert.False(Clean(header + "1 .M N... file.txt\0"));
        Assert.False(Clean(header + "1 M. N... file.txt\0"));
        Assert.False(Clean(header + "u UU N... conflict.txt\0"));
        Assert.False(Clean(header + "1 .M S..U dependency\0"));
        Assert.False(RepositoryGitChanges.MatchesCleanTrackedHead([], "HEAD"));
        Assert.False(RepositoryGitChanges.MatchesCleanTrackedHead([], new string('x', 40)));
        var longHead = new string('b', 64);
        Assert.True(RepositoryGitChanges.MatchesCleanTrackedHead(
            Encoding.UTF8.GetBytes($"# branch.oid {longHead}\0# branch.head main\0"), longHead));
    }

    [Fact]
    public async Task LocalSourceRechecks_FallBackToFullDiffWhenTrackedStatusExceedsTheLimit()
    {
        Initialize();
        Write("sample.txt", "baseline");
        var head = CommitAll("baseline");
        // Even SHA-1 porcelain records carry two 40-byte object IDs per added path.
        for (var i = 0; i < 100; i++) Write($"added-{i}.txt", $"line {i}");
        Git("add", ".");

        var recheck = await _collector.CollectLocalAsync(_root, head, CancellationToken.None, head);

        Assert.Null(recheck.CleanTrackedHead);
        Assert.Equal(100, recheck.Paths.Count);
        Assert.Equal((await _collector.CollectLocalAsync(_root, head, CancellationToken.None, cleanTrackedHead: null)).SourceDigest, recheck.SourceDigest);
    }

    [Fact]
    public async Task LocalSourceRechecks_BindOneUntrackedInventoryAndResolveMovingComparisonRefs()
    {
        Initialize();
        Write("tracked.txt", "baseline");
        var head = CommitAll("base");
        Git("branch", "comparison");
        Write("new.txt", "untracked");
        var pinned = await _collector.CollectLocalAsync(_root, head, CancellationToken.None);
        Assert.Equal(head, pinned.CleanTrackedHead);
        var full = await _collector.CollectLocalAsync(_root, head, CancellationToken.None, cleanTrackedHead: null);
        Assert.Equal(full.SourceDigest, pinned.SourceDigest);
        var named = await _collector.CollectLocalAsync(_root, "comparison", CancellationToken.None, pinned.CleanTrackedHead);
        Assert.Equal(head, named.ComparisonCommit);
        Assert.Equal(head, pinned.BaseCommit);
        Assert.Equal(pinned.SourceDigest, named.SourceDigest);
        Assert.Equal("new.txt", Assert.Single(pinned.Paths).Path);

        Write("other.txt", "untracked");
        var added = await _collector.CollectLocalAsync(_root, head, CancellationToken.None, pinned.CleanTrackedHead);
        Assert.NotEqual(pinned.SourceDigest, added.SourceDigest);
        Assert.Equal(["new.txt", "other.txt"], added.Paths.Select(path => path.Path));

        Git("checkout", "-q", "comparison");
        var ahead = CommitAll("next");
        var inventory = await RepositoryGitChanges.ReadIgnoredDirectoriesAsync(_root, CancellationToken.None);
        Assert.Equal(ahead, inventory.HeadCommit);
        Assert.Equal(ahead, await RepositoryGitChanges.ResolveLocalBaseAsync(_root, ahead, CancellationToken.None, inventory));
        Assert.Equal(head, await RepositoryGitChanges.ResolveLocalBaseAsync(_root, head, CancellationToken.None, inventory));
        Assert.Equal(head, await RepositoryGitChanges.ResolveLocalBaseAsync(_root, "HEAD^", CancellationToken.None, inventory));
        var advanced = await _collector.CollectLocalAsync(_root, head, CancellationToken.None, pinned.CleanTrackedHead);
        Assert.Equal(ahead, advanced.HeadCommit);
        var initial = await _collector.CollectLocalAsync(_root, head, CancellationToken.None);
        Assert.Equal(advanced.SourceDigest, initial.SourceDigest);
        Assert.Equal(["new.txt", "other.txt"], advanced.Paths.Select(path => path.Path));
        Git("checkout", "-q", "--detach", head);
        var moved = await _collector.CollectLocalAsync(_root, "comparison", CancellationToken.None, pinned.CleanTrackedHead);
        Assert.Equal(ahead, moved.ComparisonCommit);
        Assert.Equal(head, moved.BaseCommit);
        Assert.Empty(moved.Paths);
    }

    [Fact]
    public void IgnoredDirectoryStatus_SeparatesBranchMetadataFromIgnoredPaths()
    {
        var head = new string('a', 64);
        byte[] status = [.. Encoding.UTF8.GetBytes($"# branch.oid {head}\0# branch.head "), 0xff, 0,
            .. "! folder/Bin/\0? untracked/obj/\0! ignored/\0! folder/obj/log\0"u8];
        var inventory = RepositoryGitChanges.ParseIgnoredDirectoryStatus(status);

        Assert.Equal(head, inventory.HeadCommit);
        Assert.Equal(["folder/Bin/", "ignored/"], inventory.Confirmed.Order(StringComparer.Ordinal));
        Assert.Equal("folder/Bin", Assert.Single(inventory.BuildDirectories));
        Assert.Null(RepositoryGitChanges.ParseIgnoredDirectoryStatus("# branch.oid (initial)\0"u8).HeadCommit);
        Assert.Null(RepositoryGitChanges.ParseIgnoredDirectoryStatus("! folder/obj/\0"u8).HeadCommit);
        Assert.Throws<FormatException>(() => RepositoryGitChanges.ParseIgnoredDirectoryStatus("# branch.oid bad"u8));
        Assert.Throws<FormatException>(() => RepositoryGitChanges.ParseIgnoredDirectoryStatus("! folder/obj/"u8));
    }

    [Fact]
    public async Task ListIgnoredPathsAsync_KeepsReportedDirectoriesThatMatchIgnoreRules()
    {
        Initialize();
        Write(".gitignore", "ignored-dir/\n");
        Write("ignored-dir/file.txt", "ignored\n");

        var paths = await RepositoryGitChanges.ListIgnoredPathsAsync(_root, CancellationToken.None);

        Assert.Contains("ignored-dir/", paths);
    }

    [Fact]
    public async Task ListIgnoredPathsAsync_DropsSyntheticParentWhenNoReportedDirectoryMatchesIgnoreRules()
    {
        Initialize();
        Write(".gitignore", "nested/*.tmp\n");
        Write("nested/ignored.tmp", "ignored\n");

        var paths = await RepositoryGitChanges.ListIgnoredPathsAsync(_root, CancellationToken.None);

        Assert.DoesNotContain("nested/", paths);
        Assert.Contains("nested/ignored.tmp", paths);
    }

    [Fact]
    public async Task ListIgnoredPathsAsync_ChecksUnconfirmedParentsAlongsideKnownBuildDirectories()
    {
        Initialize();
        Write(".gitignore", "nested/*.tmp\nbin/\nother/*\n");
        Write("nested/ignored.tmp", "ignored\n");
        Write("bin/output.dll", "generated");
        Write("other/ignored.tmp", "ignored");
        var inventory = await RepositoryGitChanges.ReadIgnoredDirectoriesAsync(_root, CancellationToken.None);

        var paths = await RepositoryGitChanges.ListIgnoredPathsAsync(_root, CancellationToken.None, inventory);

        Assert.Contains("bin/", inventory.Confirmed);
        Assert.DoesNotContain("nested/", paths);
        Assert.Contains("nested/ignored.tmp", paths);
        Assert.Contains("bin/", paths);
        Assert.Contains("other/ignored.tmp", paths);
        var independent = await RepositoryGitChanges.ListIgnoredPathsAsync(_root, CancellationToken.None);
        Assert.Equal(independent, paths);
    }

    [Fact]
    public async Task ListIgnoredPathsAsync_SeparatesNestedResultFilesFromOtherIgnoredDirectories()
    {
        Initialize();
        Write(".gitignore", "TestResults/**/*.tmp\nignored/\nother/*.tmp\n");
        Write("TestResults/custom/ignored.tmp", "ignored\n");
        Write("TestResults/custom/project.csproj", "<Project />\n");
        Write("ignored/inside.txt", "ignored\n");
        Write("other/ignored.tmp", "ignored\n");

        var paths = await RepositoryGitChanges.ListIgnoredPathsAsync(_root, CancellationToken.None);

        Assert.Equal(["TestResults/custom/ignored.tmp", "ignored/", "other/ignored.tmp"],
            paths.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task ListIgnoredPathsAsync_ExcludesOnlyOwnedLocalEvidenceOutputs()
    {
        Initialize();
        Write(".gitignore", "TestResults/\n");
        var localEvidence = "TestResults/repository-evidence/local";
        var retainedArchives = new[]
        {
            "latest.zip",
            "latest-failure.zip",
            "latest-cancelled.zip",
            "latest-plan.zip",
            "latest-plan-failure.zip",
            "latest-plan-cancelled.zip",
        };
        foreach (var archive in retainedArchives)
            Write($"{localEvidence}/{archive}", "archive\n");
        Write($"{localEvidence}/.scratch/generated.csproj", "scratch\n");
        Assert.Empty(await RepositoryGitChanges.ListIgnoredPathsAsync(_root, CancellationToken.None));

        Write($"{localEvidence}/custom/generated.csproj", "custom\n");

        var paths = await RepositoryGitChanges.ListIgnoredPathsAsync(_root, CancellationToken.None);

        Assert.DoesNotContain(paths, path => path.StartsWith($"{localEvidence}/.scratch/", StringComparison.Ordinal));
        foreach (var archive in retainedArchives)
            Assert.DoesNotContain($"{localEvidence}/{archive}", paths);
        Assert.Contains($"{localEvidence}/custom/generated.csproj", paths);
    }

    [Theory]
    [InlineData("TestResults/.inputs")]
    [InlineData("TestResults/repository-evidence/.inputs")]
    [InlineData("TestResults/repository-evidence/local/.inputs")]
    [InlineData("TestResults/repository-evidence/local/latest.zip/project.csproj")]
    [InlineData("TestResults/repository-evidence/local/.scratch-copy/project.csproj")]
    public async Task ListIgnoredPathsAsync_KeepsInputsOutsideTheExactManagedLayout(string input)
    {
        Initialize();
        Write(".gitignore", "TestResults/\n");
        Write("TestResults/repository-evidence/local/latest-plan.zip", "archive\n");
        Write(input, "input\n");

        var paths = await RepositoryGitChanges.ListIgnoredPathsAsync(_root, CancellationToken.None);

        Assert.Equal([input], paths);
    }

    [Fact]
    public async Task WriteLocalPatchAsync_UsesCurrentTrackedAndUntrackedContents()
    {
        Initialize();
        Write("staged.txt", "baseline staged\n");
        Write("unstaged.txt", "baseline unstaged\n");
        var baseline = CommitAll("baseline");
        Write("staged.txt", "current staged content\n");
        Git("add", "staged.txt");
        Write("unstaged.txt", "current unstaged content\n");
        Write("unstaged.txt", "current unstaged file\n");
        Write("untracked.txt", "current untracked content\n");
        Write("empty.txt", "");
        var changes = await _collector.CollectLocalAsync(_root, baseline, CancellationToken.None);
        var output = Path.Join(_root, "local.patch");

        await _collector.WriteLocalPatchAsync(_root, baseline, changes.Paths, output, CancellationToken.None);

        var patch = await File.ReadAllTextAsync(output);
        Assert.Contains("+current staged content", patch);
        Assert.Contains("+current unstaged file", patch);
        Assert.DoesNotContain("+current unstaged content", patch);
        Assert.Contains("+current untracked content", patch);
        Assert.Contains("diff --git a/empty.txt b/empty.txt", patch);
        Assert.DoesNotContain("@@ -0,0 +1,1 @@\n+\n", patch);
    }

    [Theory]
    [InlineData("--assume-unchanged", false)]
    [InlineData("--assume-unchanged", true)]
    [InlineData("--skip-worktree", false)]
    [InlineData("--skip-worktree", true)]
    public async Task CollectLocalAsync_RejectsIndexFlagsThatCanHideTrackedSource(string flag, bool modified)
    {
        Initialize();
        Write("tracked.cs", "baseline source\n");
        var baseline = CommitAll("baseline");
        Git("update-index", flag, "--", "tracked.cs");
        if (modified) Write("tracked.cs", "hidden source edit\n");
        Assert.Empty(Git("diff", "--name-only"));
        var indexState = Git("ls-files", "-v", "--", "tracked.cs");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _collector.CollectLocalAsync(_root, baseline, CancellationToken.None, baseline));

        Assert.Contains("assume-unchanged or skip-worktree", exception.Message);
        Assert.Equal(indexState, Git("ls-files", "-v", "--", "tracked.cs"));
        Assert.Equal(modified ? "hidden source edit\n" : "baseline source\n", await File.ReadAllTextAsync(Path.Join(_root, "tracked.cs")));
        Git("update-index", flag == "--assume-unchanged" ? "--no-assume-unchanged" : "--no-skip-worktree", "--", "tracked.cs");
        var collected = await _collector.CollectLocalAsync(_root, baseline, CancellationToken.None);
        Assert.Equal(modified, collected.Paths.Any(path => path.Path == "tracked.cs"));
    }

    [Theory]
    [InlineData("diff.mnemonicPrefix", "true")]
    [InlineData("diff.noprefix", "true")]
    [InlineData("diff.srcPrefix", "before/")]
    [InlineData("diff.dstPrefix", "after/")]
    [InlineData("color.diff", "always")]
    public async Task WriteLocalPatchAsync_IgnoresUserDiffPresentationSettings(string setting, string value)
    {
        Initialize();
        Write("tracked.cs", "baseline\n");
        var baseline = CommitAll("baseline");
        Write("tracked.cs", "current tracked content\n");
        Write("new.cs", "current untracked content\n");
        var before = await _collector.CollectLocalAsync(_root, baseline, CancellationToken.None);
        Git("config", setting, value);
        var changes = await _collector.CollectLocalAsync(_root, baseline, CancellationToken.None);
        var output = Path.Join(_root, "local.patch");

        await _collector.WriteLocalPatchAsync(_root, baseline, changes.Paths, output, CancellationToken.None);

        var patch = await File.ReadAllTextAsync(output);
        Assert.Contains("--- a/tracked.cs\n+++ b/tracked.cs\n", patch);
        Assert.Contains("+current tracked content\n", patch);
        Assert.Contains("+++ b/new.cs\n", patch);
        Assert.DoesNotContain("\u001b", patch, StringComparison.Ordinal);
        Assert.Equal(before.SourceDigest, changes.SourceDigest);
        Assert.Equal(value, Git("config", "--get", setting));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CollectLocalAsync_BindsExecutableBitChangesEvenWhenGitIgnoresThem(bool initiallyExecutable)
    {
        if (OperatingSystem.IsWindows()) return;

        Initialize();
        const string relativePath = "tool.sh";
        const string contents = "#!/bin/sh\nexit 0\n";
        Write(relativePath, contents);
        var path = TestPathUtils.PathUnder(_root, relativePath);
        var initialMode = File.GetUnixFileMode(path) & ~UnixFileMode.UserExecute;
        if (initiallyExecutable) initialMode |= UnixFileMode.UserExecute;
        File.SetUnixFileMode(path, initialMode);
        Git("add", "--", relativePath);
        Git("update-index", initiallyExecutable ? "--chmod=+x" : "--chmod=-x", "--", relativePath);
        Git("commit", "-qm", "baseline");
        var baseline = Git("rev-parse", "HEAD");
        var before = await _collector.CollectLocalAsync(_root, baseline, CancellationToken.None);
        Assert.Empty(before.Paths);

        File.SetUnixFileMode(path, initialMode ^ UnixFileMode.UserExecute);
        Assert.Empty(Git("diff", "--name-only", "--", relativePath));
        var after = await _collector.CollectLocalAsync(_root, baseline, CancellationToken.None, before.CleanTrackedHead);
        var change = Assert.Single(after.Paths);
        Assert.Equal(relativePath, change.Path);
        Assert.Equal("modified", change.Kind);
        Assert.NotEqual(before.SourceDigest, after.SourceDigest);

        var output = Path.Join(_root, "mode.patch");
        await _collector.WriteLocalPatchAsync(_root, baseline, after.Paths, output, CancellationToken.None);
        var patch = await File.ReadAllTextAsync(output);
        Assert.Contains(initiallyExecutable ? "old mode 100755\nnew mode 100644" : "old mode 100644\nnew mode 100755", patch);
        Assert.DoesNotContain("@@", patch, StringComparison.Ordinal);
        Assert.Equal(contents, await File.ReadAllTextAsync(path));
        Assert.Equal("false", Git("config", "--get", "core.filemode"));
    }

    [Fact]
    public async Task WriteLocalPatchAsync_DescribesBinaryUntrackedFilesAndSkipsUntrackedSymlinks()
    {
        if (OperatingSystem.IsWindows()) return;
        Initialize();
        Write("baseline.txt", "baseline\n");
        var baseline = CommitAll("baseline");
        File.WriteAllBytes(Path.Join(_root, "binary.dat"), [0, 1, 255]);
        File.CreateSymbolicLink(Path.Join(_root, "external-link"), Path.Join(_root, "outside-target"));
        var changes = await _collector.CollectLocalAsync(_root, baseline, CancellationToken.None);
        var output = Path.Join(_root, "local.patch");

        await _collector.WriteLocalPatchAsync(_root, baseline, changes.Paths, output, CancellationToken.None);

        var patch = await File.ReadAllTextAsync(output);
        Assert.Contains("Binary files /dev/null and b/binary.dat differ", patch);
        Assert.DoesNotContain("external-link", patch);
    }

    [Fact]
    public async Task WriteLocalPatchAsync_RejectsStaleInventoryAndOversizedUntrackedInput()
    {
        Initialize();
        Write("baseline.txt", "baseline\n");
        var baseline = CommitAll("baseline");
        var initial = await _collector.CollectLocalAsync(_root, baseline, CancellationToken.None);
        Write("new.txt", "captured inventory\n");

        await Assert.ThrowsAsync<InvalidOperationException>(() => _collector.WriteLocalPatchAsync(
            _root, baseline, initial.Paths, Path.Join(_root, "stale.patch"), CancellationToken.None));

        var oversizedPath = Path.Join(_root, "oversized.bin");
        await using (var stream = File.Create(oversizedPath))
        {
            stream.SetLength(16 * 1024 * 1024 + 1);
        }
        var withOversized = await _collector.CollectLocalAsync(_root, baseline, CancellationToken.None);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _collector.WriteLocalPatchAsync(
            _root, baseline, withOversized.Paths, Path.Join(_root, "oversized.patch"), CancellationToken.None));
    }

    [Fact]
    public async Task CollectLocalAsync_TracksRenameAndPreservesEmptyInventory()
    {
        Initialize();
        Write("old.txt", "same content\n");
        var baseCommit = CommitAll("base");
        Git("mv", "old.txt", "new.txt");
        var renamed = await _collector.CollectLocalAsync(_root, baseCommit, CancellationToken.None);
        Assert.Contains(renamed.Paths, p => p.Path == "new.txt" && p.PreviousPath == "old.txt");
        Git("commit", "-qm", "rename");
        var current = Git("rev-parse", "HEAD");
        Assert.Empty((await _collector.CollectLocalAsync(_root, current, CancellationToken.None)).Paths);
    }

    [Fact]
    public void ParseNameStatus_RejectsInvalidUtf8AndMalformedRecords()
    {
        Assert.Throws<FormatException>(() => RepositoryGitChanges.ParseNameStatus([0x4d, 0, 0xff, 0]));
        Assert.Throws<FormatException>(() => RepositoryGitChanges.ParseNameStatus(Encoding.UTF8.GetBytes("R100\0only-one\0")));
        Assert.Throws<FormatException>(() => RepositoryGitChanges.ParseNameStatus(Encoding.UTF8.GetBytes("M\0../escape\0")));
        Assert.Throws<FormatException>(() => RepositoryGitChanges.ParseNameStatus(Encoding.UTF8.GetBytes("U\0conflict.txt\0")));
    }

    [Fact]
    public async Task CollectEventAsync_DispatchReturnsFullCommittedInventoryAndRequiresCheckedOutHead()
    {
        Initialize();
        Write("one.txt", "one\n");
        Write("nested/two.txt", "two\n");
        var head = CommitAll("inventory");
        var payload = await EventAsync(new { });

        var result = await _collector.CollectEventAsync(_root, payload, "workflow_dispatch", head, CancellationToken.None);

        Assert.Equal(head, result.HeadCommit);
        Assert.Equal(head, result.BaseCommit);
        Assert.Equal(new[] { "nested/two.txt", "one.txt" }, result.Paths.Select(p => p.Path));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _collector.CollectEventAsync(_root, payload, "workflow_dispatch", new string('a', 40), CancellationToken.None));
    }

    [Fact]
    public async Task CollectLocalAsync_ObservesCancellationBeforeStartingGit()
    {
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _collector.CollectLocalAsync(_root, "main", cancellation.Token));
    }

    [Fact]
    public async Task ReadIdentityAsync_ReportsCallerCancellationAfterGitStarts()
    {
        Initialize();
        var marker = TestPathUtils.PathUnder(_root, ".git", "git-cleanup-started");
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var command = RepositoryGitChanges.ReadIdentityAsync(_root, cancellation.Token,
            "-c", "alias.wait-for-cleanup=!printf ready > .git/git-cleanup-started && sleep 30", "wait-for-cleanup");

        while (!File.Exists(marker))
        {
            Assert.False(command.IsCompleted, "Git exited before creating the in-flight marker.");
            await Task.Delay(TimeSpan.FromMilliseconds(20), cancellation.Token);
        }

        await cancellation.CancelAsync();

        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => command.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(cancellation.Token, failure.CancellationToken);
    }

    [Fact]
    public async Task PullRequest_UsesMergeBaseAndIncludesEveryBranchCommit()
    {
        Initialize();
        Write("base.txt", "common");
        var common = CommitAll("common");
        Git("branch", "-M", "main");
        Git("checkout", "-qb", "feature");
        Write("first.txt", "first feature commit");
        CommitAll("first");
        Write("second.txt", "second feature commit");
        var head = CommitAll("second");
        Git("checkout", "-q", "main");
        Write("base-advanced.txt", "only on main");
        var target = CommitAll("advance main");
        Git("checkout", "-q", "feature");
        var payload = await EventAsync(new { pull_request = new { @base = new { sha = target }, head = new { sha = head } } });

        var changes = await _collector.CollectEventAsync(_root, payload, "pull_request", target, CancellationToken.None);

        Assert.Equal(common, changes.BaseCommit);
        Assert.Equal(head, changes.HeadCommit);
        Assert.Equal(["first.txt", "second.txt"], changes.Paths.Select(path => path.Path));
    }

    [Fact]
    public async Task Push_CollectsBinaryModeRenameCopyAndDeletionWithoutContentParsing()
    {
        Initialize();
        Write("old.txt", "rename content");
        Write("delete.txt", "delete content");
        Write("copy-source.txt", "copy content");
        Write("mode.sh", "#!/bin/sh\nexit 0\n");
        File.WriteAllBytes(Path.Join(_root, "binary.bin"), [0, 1, 255]);
        var before = CommitAll("before");
        Git("mv", "old.txt", "new.txt");
        Git("rm", "-q", "delete.txt");
        Write("copy-target.txt", "copy content");
        File.WriteAllBytes(Path.Join(_root, "binary.bin"), [0, 2, 254]);
        Git("add", "-A");
        Git("update-index", "--chmod=+x", "mode.sh");
        Git("commit", "-qm", "after");
        var head = Git("rev-parse", "HEAD");
        var payload = await EventAsync(new { before, after = head });

        var changes = await _collector.CollectEventAsync(_root, payload, "push", head, CancellationToken.None);

        Assert.Contains(changes.Paths, path => path.Path == "binary.bin" && path.Kind == "modified");
        Assert.Contains(changes.Paths, path => path.Path == "mode.sh");
        Assert.Contains(changes.Paths, path => path.Path == "delete.txt" && path.Kind == "deleted");
        Assert.Contains(changes.Paths, path => path.Path == "new.txt" && path.PreviousPath == "old.txt");
        Assert.Contains(changes.Paths, path => path.Path == "copy-target.txt" && path.PreviousPath == "copy-source.txt" && path.Kind == "copied");
    }

    [Fact]
    public async Task InitialPushAndManualRun_UseTheCompleteTreeRatherThanOnlyTheLastCommit()
    {
        Initialize();
        Write("earlier.txt", "first");
        CommitAll("first");
        Write("latest.txt", "second");
        var head = CommitAll("second");
        var payload = await EventAsync(new { before = new string('0', 40), after = head });
        var initial = await _collector.CollectEventAsync(_root, payload, "push", head, CancellationToken.None);
        var manual = await _collector.CollectEventAsync(_root, payload, "workflow_dispatch", head, CancellationToken.None);
        Assert.Equal(["earlier.txt", "latest.txt"], initial.Paths.Select(path => path.Path));
        Assert.Equal(initial.Paths, manual.Paths);
    }

    [Fact]
    public async Task EventPinsMissingHistoryAndEmptyDiffsFailClosed()
    {
        Initialize();
        Write("file.txt", "first");
        var before = CommitAll("first");
        Write("file.txt", "second");
        var head = CommitAll("second");
        foreach (var pair in new[] { (Before: head, After: head), (Before: new string('f', 40), After: head), (Before: before, After: before) })
        {
            var payload = await EventAsync(new { before = pair.Before, after = pair.After });
            await Assert.ThrowsAsync<InvalidOperationException>(() => _collector.CollectEventAsync(_root, payload, "push", head, CancellationToken.None));
        }
        var invalid = await EventAsync(new { before, after = "HEAD" });
        await Assert.ThrowsAsync<FormatException>(() => _collector.CollectEventAsync(_root, invalid, "push", head, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _collector.CollectEventAsync(_root, invalid, "schedule", head, CancellationToken.None));
    }

    [Fact]
    public async Task CollectLocalAsync_DistinguishesStagingTheSameEditAndReturnsToTheCleanDigest()
    {
        Initialize();
        Write("file.txt", "baseline");
        var head = CommitAll("base");
        var clean = await _collector.CollectLocalAsync(_root, head, CancellationToken.None);

        Write("file.txt", "changed");
        var unstaged = await _collector.CollectLocalAsync(_root, head, CancellationToken.None, clean.CleanTrackedHead);
        Git("add", "file.txt");
        var staged = await _collector.CollectLocalAsync(_root, head, CancellationToken.None, clean.CleanTrackedHead);

        Assert.Null(unstaged.CleanTrackedHead);
        Assert.Null(staged.CleanTrackedHead);
        Assert.Equal(unstaged.Paths, staged.Paths);
        Assert.NotEqual(unstaged.SourceDigest, staged.SourceDigest);
        Git("restore", "--source=HEAD", "--staged", "--worktree", "--", "file.txt");
        var restored = await _collector.CollectLocalAsync(_root, head, CancellationToken.None, clean.CleanTrackedHead);
        Assert.Empty(restored.Paths);
        Assert.Equal(clean.SourceDigest, restored.SourceDigest);
    }

    [Fact]
    public async Task IndexOnlyContentChange_ChangesDigestWhenWorkingFileBytesRemainTheSame()
    {
        Initialize();
        Write("file.txt", "baseline");
        var baseCommit = CommitAll("baseline");
        Write("file.txt", "staged version one");
        Git("add", "file.txt");
        Write("file.txt", "working version");
        var first = await _collector.CollectLocalAsync(_root, baseCommit, CancellationToken.None);
        Write("file.txt", "staged version two");
        Git("add", "file.txt");
        Write("file.txt", "working version");
        var second = await _collector.CollectLocalAsync(_root, baseCommit, CancellationToken.None);
        Assert.Equal(first.Paths, second.Paths);
        Assert.NotEqual(first.SourceDigest, second.SourceDigest);
    }

    [Fact]
    public async Task CollectLocalAsync_DoesNotReadTrackedChildrenThroughAReplacementDirectoryLink()
    {
        if (OperatingSystem.IsWindows()) return;
        Initialize();
        Write("nested/file.txt", "tracked");
        var baseline = CommitAll("baseline");
        var nested = TestPathUtils.PathUnder(_root, "nested");
        var outside = Directory.CreateTempSubdirectory("repository-git-external-").FullName;
        try
        {
            var target = TestPathUtils.PathUnder(outside, "file.txt");
            await File.WriteAllTextAsync(target, "first");
            Directory.Delete(nested, recursive: true);
            Directory.CreateSymbolicLink(nested, outside);

            var first = await _collector.CollectLocalAsync(_root, baseline, CancellationToken.None);
            Assert.Contains(first.Paths, p => p.Path == "nested/file.txt" && p.Kind == "deleted");
            await File.WriteAllTextAsync(target, "second");
            var second = await _collector.CollectLocalAsync(_root, baseline, CancellationToken.None);
            Assert.Equal(first.SourceDigest, second.SourceDigest);
        }
        finally { Directory.Delete(outside, recursive: true); }
    }

    [Fact]
    public async Task SymlinkTargets_AreHashedWithoutReadingExternalContents()
    {
        if (OperatingSystem.IsWindows()) return;
        Initialize();
        Write("baseline.txt", "baseline");
        var baseCommit = CommitAll("baseline");
        var outside = Directory.CreateTempSubdirectory("repository-git-external-").FullName;
        try
        {
            var externalFile = Path.Join(outside, "file.txt");
            await File.WriteAllTextAsync(externalFile, "external version one");
            var link = Path.Join(_root, "link.txt");
            File.CreateSymbolicLink(link, externalFile);
            var first = await _collector.CollectLocalAsync(_root, baseCommit, CancellationToken.None);
            await File.WriteAllTextAsync(externalFile, "external version two");
            var second = await _collector.CollectLocalAsync(_root, baseCommit, CancellationToken.None);
            Assert.Equal(first.SourceDigest, second.SourceDigest);
            File.Delete(link);
            File.CreateSymbolicLink(link, Path.Join(outside, "missing.txt"));
            var third = await _collector.CollectLocalAsync(_root, baseCommit, CancellationToken.None);
            Assert.NotEqual(second.SourceDigest, third.SourceDigest);
        }
        finally { Directory.Delete(outside, recursive: true); }
    }

    [Theory]
    [InlineData("--all")]
    [InlineData(" ")]
    [InlineData("bad\nref")]
    public async Task InvalidLocalBase_RejectsOptionsAndWhitespace(string revision) =>
        await Assert.ThrowsAsync<ValidationUsageException>(() => _collector.CollectLocalAsync(_root, revision, CancellationToken.None));

    [Theory]
    [InlineData("M\0path")]
    [InlineData("X\0path\0")]
    [InlineData("R101\0old\0new\0")]
    [InlineData("R\0old\0new\0")]
    [InlineData("M\0a//b\0")]
    [InlineData("M\0/absolute\0")]
    [InlineData("M\0 leading\0")]
    public void MalformedStatusesAndPaths_AreRejected(string input) =>
        Assert.Throws<FormatException>(() => RepositoryGitChanges.ParseNameStatus(Encoding.UTF8.GetBytes(input)));

    [Fact]
    public void FixtureCleanup_RemovesReadOnlyGitObjectsWithoutFollowingLinks()
    {
        var owned = Path.Join(_root, "cleanup-owned");
        var objects = Path.Join(owned, ".git", "objects", "ab");
        Directory.CreateDirectory(objects);
        var gitObject = Path.Join(objects, "read-only-object");
        File.WriteAllText(gitObject, "owned Git object");
        File.SetAttributes(gitObject, File.GetAttributes(gitObject) | FileAttributes.ReadOnly);
        var outside = Path.Join(_root, "cleanup-external");
        Directory.CreateDirectory(outside);
        var sentinel = Path.Join(outside, "sentinel.txt");
        File.WriteAllText(sentinel, "preserve external bytes");
        File.SetAttributes(sentinel, File.GetAttributes(sentinel) | FileAttributes.ReadOnly);
        Directory.CreateSymbolicLink(Path.Join(owned, "directory-link"), outside);
        File.CreateSymbolicLink(Path.Join(owned, "file-link"), sentinel);

        NativeEvidenceTestDirectory.Delete(owned);

        Assert.False(Directory.Exists(owned));
        Assert.Equal("preserve external bytes", File.ReadAllText(sentinel));
        Assert.True(File.GetAttributes(sentinel).HasFlag(FileAttributes.ReadOnly));

        var rootLink = Path.Join(_root, "cleanup-root-link");
        Directory.CreateSymbolicLink(rootLink, outside);
        NativeEvidenceTestDirectory.Delete(rootLink);
        Assert.False(Directory.Exists(rootLink));
        Assert.Equal("preserve external bytes", File.ReadAllText(sentinel));
        Assert.True(File.GetAttributes(sentinel).HasFlag(FileAttributes.ReadOnly));
    }

    /// <summary>Owns a lazily initialized, empty repository and a separate working directory for each case.</summary>
    /// <remarks>Only the initial configuration is shared. Each test owns its index, objects and refs
    /// from the first Git command onward. Parser-only cases do not start Git.</remarks>
    public sealed class RepositoryTemplate : IDisposable
    {
        private readonly Lazy<Action<string>> _copy;

        /// <summary>Allocates class-owned scratch without invoking Git.</summary>
        public RepositoryTemplate()
        {
            _copy = new(() => TestGitCommandRunner.PrepareFixtureCopy(CreateSource()));
        }

        /// <summary>Parent of the immutable source and its private sibling copies.</summary>
        internal string Workspace { get; } = Directory.CreateTempSubdirectory("repository-git-changes-").FullName;

        /// <summary>Copies the configured repository into an unused case directory.</summary>
        internal void CopyTo(string destination) => _copy.Value(destination);

        private string CreateSource()
        {
            var source = Directory.CreateDirectory(TestPathUtils.PathUnder(Workspace, "source")).FullName;
            RunGit(source, "init", "-q", "--template=");
            RunGit(source, "config", "user.email", "test@example.invalid");
            RunGit(source, "config", "user.name", "Test");
            RunGit(source, "config", "core.autocrlf", "false");
            RunGit(source, "config", "core.filemode", "false");
            return source;
        }

        /// <summary>Removes the source and any partially initialized case directories.</summary>
        public void Dispose() => NativeEvidenceTestDirectory.Delete(Workspace);
    }

    private void Initialize() => template.CopyTo(_root);

    private string CommitAll(string message)
    {
        Git("add", "-A");
        Git("commit", "-qm", message);
        return Git("rev-parse", "HEAD");
    }

    private async Task<string> EventAsync<T>(T value)
    {
        var path = TestPathUtils.PathUnder(_root, "event.json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(value));
        return path;
    }

    private void Write(string relative, string content)
    {
        var path = TestPathUtils.PathUnder(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private string Git(params string[] arguments) => Encoding.UTF8.GetString(RunGit(_root, arguments)).Trim();

    /// <summary>Reads Git stdout unchanged, including leading spaces and NUL record separators.</summary>
    private static byte[] RunGit(string root, params string[] arguments)
    {
        using var process = new Process { StartInfo = new ProcessStartInfo("git") { WorkingDirectory = root, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true } };
        foreach (var argument in arguments) process.StartInfo.ArgumentList.Add(argument);
        process.Start();
        using var output = new MemoryStream();
        var errorTask = process.StandardError.ReadToEndAsync();
        process.StandardOutput.BaseStream.CopyTo(output);
        process.WaitForExit();
        var error = errorTask.GetAwaiter().GetResult();
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', arguments)} failed: {error}");
        return output.ToArray();
    }

    private sealed class FailingReadStream : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(new IOException("synthetic Git pipe read failure"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) NativeEvidenceTestDirectory.Delete(_root);
    }
}
