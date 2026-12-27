using System.Text.Json;
using ForgeTrust.AppSurface.Evidence.Aspire;
using ForgeTrust.AppSurface.Evidence.Validation;
using static ForgeTrust.AppSurface.Testing.TestPathUtils;

namespace ForgeTrust.AppSurface.Aspire.Tests;

[Collection("Native evidence program")]
public sealed class LocalEvidenceLifecycleTests : IDisposable
{
    private readonly string _repository = Directory.CreateTempSubdirectory("evidence-lifecycle-").FullName;

    private string Git => Directory.CreateDirectory(PathUnder(_repository, ".git")).FullName;
    private string Control => PathUnder(Git, "appsurface-local-evidence");
    private string Local => PathUnder(_repository, "TestResults", "repository-evidence", "local");
    private string Scratch => PathUnder(Local, ".scratch");

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task SettlementFailure_PreservesTheOriginalFailureOrCancellation(bool managed, bool cancel)
    {
        var queue = PathUnder(_repository, "queue");
        var snapshot = PathUnder(queue, "queue.json");
        Exception failure = cancel ? new OperationCanceledException() : new InvalidOperationException("producer failed");
        var observed = await Record.ExceptionAsync(() => LocalEvidenceOutput.RunAsync(
            _repository, "local", Git, async (output, run) =>
            {
                await run.AdmitProducersAsync(queue, [output], default);
                run.BeginProduction(default);
                await File.WriteAllTextAsync(snapshot, "{");
                throw failure;
            }, managed ? null : PathUnder(_repository, "explicit"), readAvailableBytes: _ => long.MaxValue));

        Assert.Same(failure, observed);
        Assert.Equal("{", await File.ReadAllTextAsync(snapshot));
        Assert.Single(Directory.GetDirectories(queue));
        Assert.False(File.Exists(PathUnder(Control, "run.pending-cleanup")));
    }

    [Fact]
    public async Task InterruptedProof_SurvivesAnotherInvocationWithItsJournal()
    {
        var output = string.Empty;
        await Assert.ThrowsAsync<OperationCanceledException>(() => LocalEvidenceOutput.RunAsync(
            _repository, "local", Git, (path, state) =>
            {
                output = path;
                state.BeginHostExecution();
                Directory.CreateDirectory(PathUnder(path, "proof"));
                File.WriteAllText(PathUnder(path, "proof", "check.log"), "partial");
                state.RecordHostCleanup(true);
                throw new OperationCanceledException();
            }));

        var journal = Assert.Single(Directory.GetFiles(Control, "*.jsonl"));
        var events = File.ReadAllLines(journal).Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
        Assert.Equal(["started", "host-started", "host-returned", "cancelled", "diagnostics-published", "retained"],
            events.Select(entry => entry.GetProperty("phase").GetString()));
        Assert.True(events[1].GetProperty("cleanupUnconfirmed").GetBoolean());
        Assert.False(events[2].GetProperty("cleanupUnconfirmed").GetBoolean());
        Assert.False(File.Exists(PathUnder(Control, "run.pending-cleanup")));
        var before = File.ReadAllBytes(journal);
        await LocalEvidenceOutput.RunAsync(_repository, "local-plan", Git, (_, run) =>
        {
            Assert.True(run.RetainedBytes > 0);
            Assert.Equal(2, Directory.GetFiles(Control, "*.jsonl").Length);
            return Task.FromResult(LocalEvidenceOutput.RunOutcome.NoChanges);
        });

        Assert.Equal(journal, Assert.Single(Directory.GetFiles(Control, "*.jsonl")));
        Assert.Equal(before, File.ReadAllBytes(journal));
        Assert.Equal("partial", File.ReadAllText(PathUnder(output, "proof", "check.log")));
    }

    [Fact]
    public async Task UnsettledHost_HoldsBothTheJournalAndTheIndependentRetryGuard()
    {
        await Assert.ThrowsAsync<IOException>(() => LocalEvidenceOutput.RunAsync(
            _repository, "local", Git, (_, state) =>
            {
                state.BeginHostExecution();
                throw new IOException("host stopped");
            }));
        var record = Assert.Single(Directory.GetFiles(Control, "*.jsonl"));
        var last = JsonSerializer.Deserialize<JsonElement>(File.ReadLines(record).Last());
        Assert.True(last.GetProperty("cleanupUnconfirmed").GetBoolean());
        Assert.True(File.Exists(PathUnder(Control, "run.pending-cleanup")));
        Assert.Single(Directory.GetDirectories(Scratch));
    }

    [Fact]
    public async Task Admission_ReportsTheThresholdAndAvailableBytesWithoutUnderlyingErrorDetails()
    {
        using var output = new StringWriter();
        using var diagnostic = new StringWriter();
        await ReportAsync();
        Assert.Contains("18.5 GiB", diagnostic.ToString(), StringComparison.Ordinal);
        Assert.Contains("12345 bytes", diagnostic.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("sensitive details", diagnostic.ToString(), StringComparison.Ordinal);

        async Task ReportAsync()
        {
            ValidationConsole.Use(output, diagnostic);
            await Task.Yield();
            Assert.Throws<IOException>(() => LocalEvidenceDiskBudget.RequireAvailableSpace(_repository, _ => 12345));
            Assert.Throws<IOException>(() => LocalEvidenceDiskBudget.RequireAvailableSpace(_repository,
                _ => throw new IOException("sensitive details")));
        }
    }

    [Fact]
    public async Task LowDisk_DoesNotRotatePriorDiagnosticsOrLeaveNewScratch()
    {
        Directory.CreateDirectory(Local);
        var archive = PathUnder(Local, "latest-failure.zip");
        File.WriteAllText(archive, "historical failure");
        await Assert.ThrowsAsync<IOException>(() => LocalEvidenceOutput.RunAsync(
            _repository, "local", Git, async (output, state) =>
            {
                Directory.CreateDirectory(PathUnder(output, "plan"));
                state.BeginPreparation();
                await state.AdmitProducersAsync(PathUnder(_repository, "queue"), [output], default);
                throw new Xunit.Sdk.XunitException("Producer started");
            }, readAvailableBytes: _ => 0));
        Assert.Equal("historical failure", File.ReadAllText(archive));
        Assert.Empty(Directory.GetFiles(Control, "*.jsonl"));
        Assert.Empty(Directory.GetDirectories(Scratch));
        Assert.False(File.Exists(PathUnder(Control, "run.pending-cleanup")));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task SpaceLostAfterPack_PreservesTheCandidateAndBuildLog(int failedCheck)
    {
        var reads = 0;
        var path = string.Empty;
        await Assert.ThrowsAsync<IOException>(() => LocalEvidenceOutput.RunAsync(
            _repository, "local", Git, (output, state) =>
            {
                path = output;
                Directory.CreateDirectory(PathUnder(output, "feed"));
                File.WriteAllText(PathUnder(output, "feed", "test.nupkg"), "candidate");
                File.WriteAllText(PathUnder(output, "package-build.log"), "build");
                state.RecheckAfterPack(PathUnder(output, "proof"), Path.GetTempPath(),
                    _ => ++reads == failedCheck ? 0 : long.MaxValue);
                throw new Xunit.Sdk.XunitException("Unexpected host execution");
            }));

        Assert.Equal(failedCheck, reads);
        Assert.Equal("candidate", File.ReadAllText(PathUnder(path, "feed", "test.nupkg")));
        Assert.Equal("build", File.ReadAllText(PathUnder(path, "package-build.log")));
        Assert.Single(Directory.GetFiles(Control, "*.jsonl"));
        Assert.False(File.Exists(PathUnder(Control, "run.pending-cleanup")));
    }

    [Fact]
    public void Journal_NeverOverwritesAnExistingRecord()
    {
        Directory.CreateDirectory(Control);
        var workspace = PathUnder(Scratch, "evidence-workspace-" + Guid.NewGuid().ToString("N"));
        using var original = LocalEvidenceLifecycle.Start(Control, workspace, "local");
        var record = Assert.Single(Directory.GetFiles(Control, "*.jsonl"));
        var snapshot = ReadWhileWriterOpen(record);
        Assert.NotEmpty(snapshot);
        var failure = Record.Exception(() => LocalEvidenceLifecycle.Start(Control, workspace, "local"));
        Assert.True(failure is IOException or UnauthorizedAccessException);
        Assert.Equal(snapshot, ReadWhileWriterOpen(record));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(record));
    }

    [Fact]
    public void JournalCleanup_PreservesAReplacementAtTheOriginalPath()
    {
        Directory.CreateDirectory(Control);
        var workspace = PathUnder(Scratch, "evidence-workspace-" + Guid.NewGuid().ToString("N"));
        string path;
        var moved = PathUnder(Control, "moved");
        using (var journal = LocalEvidenceLifecycle.Start(Control, workspace, "local"))
        {
            path = Assert.Single(Directory.GetFiles(Control, "*.jsonl"));
            File.Move(path, moved);
            File.WriteAllText(path, "replacement");
            journal.MarkRemoved();
        }

        Assert.Equal("replacement", File.ReadAllText(path));
        Assert.Contains("started", File.ReadAllText(moved), StringComparison.Ordinal);
    }

    [Fact]
    public void ControlFileRetirement_RequiresTheRetainedMarkerAfterVerification()
    {
        Directory.CreateDirectory(Control);
        var pending = PathUnder(Control, "run.pending-cleanup");
        var moved = PathUnder(Control, "original");
        using var marker = CreateMarker(pending);
        File.Move(pending, moved);
        File.WriteAllText(pending, "replacement");

        Assert.ThrowsAny<IOException>(() => LocalEvidenceLifecycle.RetireControlFile(pending, marker));
        Assert.Equal("replacement", File.ReadAllText(pending));
        Assert.True(File.Exists(moved));
    }

    [Fact]
    public void ControlFileRetirement_LeavesOnlyEmptyInactiveEntriesOnUnix()
    {
        Directory.CreateDirectory(Control);
        var pending = PathUnder(Control, "run.pending-cleanup");
        for (var i = 0; i < 2; i++)
        {
            using var marker = CreateMarker(pending, "output"u8);
            LocalEvidenceLifecycle.RetireControlFile(pending, marker);
        }

        Assert.False(File.Exists(pending));
        var retired = PathUnder(Control, "retired");
        if (OperatingSystem.IsWindows())
        {
            Assert.False(Directory.Exists(retired));
            return;
        }

        var files = Directory.GetFiles(retired);
        Assert.Equal(2, files.Length);
        Assert.All(files, file => Assert.Equal(0, new FileInfo(file).Length));
    }

    [Fact]
    public void ControlFileRetirement_PreservesBothFilesOnUnixQuarantineIdentityMismatch()
    {
        if (OperatingSystem.IsWindows()) return;

        Directory.CreateDirectory(Control);
        var pending = PathUnder(Control, "run.pending-cleanup");
        var displaced = PathUnder(Control, "displaced");
        using var marker = CreateMarker(pending, "original"u8);

        var error = Assert.Throws<IOException>(() => LocalEvidenceLifecycle.RetireControlFile(pending, marker,
            afterUnixMove: inactive =>
            {
                File.Move(inactive, displaced);
                File.WriteAllText(inactive, "replacement");
            }));

        var replacement = Assert.Single(Directory.GetFiles(PathUnder(Control, "retired")));
        Assert.Contains(replacement, error.Message, StringComparison.Ordinal);
        Assert.Contains("changed during retirement", error.Message, StringComparison.Ordinal);
        Assert.Equal("replacement", File.ReadAllText(replacement));
        Assert.Equal("original", File.ReadAllText(displaced));
    }

    [Fact]
    public void ControlFileRetirement_RefusesAMissingParentWithoutCreatingIt()
    {
        var pending = PathUnder(Control, "run.pending-cleanup");
        var original = PathUnder(Git, "original");
        using var marker = CreateMarker(original, "keep"u8);

        Assert.ThrowsAny<IOException>(() => LocalEvidenceLifecycle.RetireControlFile(pending, marker));
        Assert.False(Directory.Exists(Control));
        Assert.Equal("keep"u8.ToArray(), ReadWhileWriterOpen(original));
    }

    [Fact]
    public void ControlFileRetirement_PreservesAReplacementAfterUnixQuarantineVerification()
    {
        if (OperatingSystem.IsWindows()) return;

        Directory.CreateDirectory(Control);
        var pending = PathUnder(Control, "run.pending-cleanup");
        var displaced = PathUnder(Control, "displaced");
        using var marker = CreateMarker(pending, "output"u8);

        LocalEvidenceLifecycle.RetireControlFile(pending, marker, afterUnixVerification: inactive =>
        {
            Assert.Equal("output", File.ReadAllText(inactive));
            File.Move(inactive, displaced);
            File.WriteAllText(inactive, "replacement");
            File.WriteAllText(pending, "new guard");
        });

        Assert.Equal("new guard", File.ReadAllText(pending));
        Assert.Equal("replacement", File.ReadAllText(Assert.Single(Directory.GetFiles(PathUnder(Control, "retired")))));
        Assert.Equal(0, new FileInfo(displaced).Length);
    }

    [Fact]
    public void ControlFileRetirement_RefusesALinkedUnixRetirementDirectoryBeforeMovingTheMarker()
    {
        if (OperatingSystem.IsWindows()) return;

        Directory.CreateDirectory(Control);
        var outside = Directory.CreateDirectory(PathUnder(_repository, "outside")).FullName;
        Directory.CreateSymbolicLink(PathUnder(Control, "retired"), outside);
        var pending = PathUnder(Control, "run.pending-cleanup");
        using var marker = CreateMarker(pending, "output"u8);

        Assert.ThrowsAny<IOException>(() => LocalEvidenceLifecycle.RetireControlFile(pending, marker));
        Assert.Equal("output", File.ReadAllText(pending));
        Assert.Empty(Directory.EnumerateFileSystemEntries(outside));
    }

    private static byte[] ReadWhileWriterOpen(string path)
    {
        // Windows checks the new reader's sharing mode against the retained writer's access.
        using var reader = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var bytes = new byte[reader.Length];
        reader.ReadExactly(bytes);
        return bytes;
    }

    private static FileStream CreateMarker(string path, ReadOnlySpan<byte> contents = default)
    {
        var marker = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        try
        {
            marker.Write(contents);
            marker.Flush();
            return marker;
        }
        catch
        {
            marker.Dispose();
            throw;
        }
    }

    [Fact]
    public void JournalCreationFailure_PreservesTheExistingPath()
    {
        Directory.CreateDirectory(Control);
        var workspace = PathUnder(Scratch, "evidence-workspace-" + Guid.NewGuid().ToString("N"));
        var record = PathUnder(Control, Path.GetFileName(workspace) + ".jsonl");
        Directory.CreateDirectory(record);
        var sentinel = PathUnder(record, "caller-data");
        File.WriteAllText(sentinel, "preserve");

        Assert.ThrowsAny<IOException>(() => LocalEvidenceLifecycle.Start(Control, workspace, "local"));
        Assert.Throws<ArgumentNullException>(() => LocalEvidenceLifecycle.Start(Control, workspace, "local", null!));
        Assert.Equal("preserve", File.ReadAllText(sentinel));
    }

    [Fact]
    public void JournalInitialWriteFailure_ClosesTheNewStream()
    {
        Directory.CreateDirectory(Control);
        var stream = new FaultingJournalStream { FailWrites = true };
        var workspace = PathUnder(Scratch, "evidence-workspace-" + Guid.NewGuid().ToString("N"));

        Assert.Throws<IOException>(() => LocalEvidenceLifecycle.Start(Control, workspace, "local", _ => stream));
        Assert.False(stream.CanWrite);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void JournalRecordFailure_IsReportedOnceAndDoesNotEscape(bool failFlush)
    {
        Directory.CreateDirectory(Control);
        var stream = new FaultingJournalStream();
        var workspace = PathUnder(Scratch, "evidence-workspace-" + Guid.NewGuid().ToString("N"));
        using var journal = LocalEvidenceLifecycle.Start(Control, workspace, "local", _ => stream);
        var started = stream.ToArray();
        stream.FailWrites = !failFlush;
        stream.FailFlush = failFlush;

        journal.Record("failed-transition");
        var failedRecord = stream.ToArray();
        journal.Record("ignored-after-failure");

        Assert.Equal(failedRecord, stream.ToArray());
        Assert.True(failedRecord.Length >= started.Length);
    }

    [Fact]
    public void JournalDisposeFailure_IsBestEffort()
    {
        Directory.CreateDirectory(Control);
        var stream = new FaultingJournalStream();
        var workspace = PathUnder(Scratch, "evidence-workspace-" + Guid.NewGuid().ToString("N"));
        var journal = LocalEvidenceLifecycle.Start(Control, workspace, "local", _ => stream);
        journal.MarkRemoved();
        stream.FailDispose = true;

        journal.Dispose();

        stream.FailDispose = false;
        journal.Dispose();
        Assert.False(stream.CanWrite);
    }

    [Fact]
    public async Task Inventory_ExcludesTheValidatedCurrentWorkspaceAndReportsMissingScratch()
    {
        await using var current = EvidenceWorkspace.Create(Directory.CreateDirectory(Scratch).FullName);
        var currentRun = current.GetPath("run");
        Directory.CreateDirectory(currentRun);
        File.WriteAllBytes(PathUnder(currentRun, "current.log"), [1, 2, 3, 4]);
        var retained = Directory.CreateDirectory(PathUnder(Scratch, "evidence-workspace-" + Guid.NewGuid().ToString("N")));
        File.WriteAllBytes(PathUnder(retained.FullName, "old.log"), [5, 6, 7]);

        Assert.Equal(3L, LocalEvidenceLifecycle.Inspect(Scratch, current));
        Assert.Null(LocalEvidenceLifecycle.Inspect(PathUnder(_repository, "missing-scratch")));
    }

    [Fact]
    public void Inventory_RejectsAFileWithAWorkspaceName()
    {
        var fake = PathUnder(Scratch, "evidence-workspace-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Scratch);
        File.WriteAllText(fake, "keep");

        Assert.Null(LocalEvidenceLifecycle.Inspect(Scratch));
        Assert.Equal("keep", File.ReadAllText(fake));
    }

    [Fact]
    public void Inventory_IncludesOldScratchWithoutJournalAndIgnoresWarmPackages()
    {
        var old = Directory.CreateDirectory(PathUnder(Scratch, "evidence-workspace-" + Guid.NewGuid().ToString("N")));
        File.WriteAllBytes(PathUnder(old.FullName, "log"), [1, 2, 3]);
        var warm = Directory.CreateDirectory(PathUnder(Scratch, "package-restore"));
        File.WriteAllBytes(PathUnder(warm.FullName, "data"), [4, 5]);
        var unrelated = Directory.CreateDirectory(PathUnder(Scratch, "evidence-workspace- " + Guid.NewGuid().ToString("N")));
        File.WriteAllBytes(PathUnder(unrelated.FullName, "caller"), [6]);
        Assert.Equal(3L, LocalEvidenceLifecycle.Inspect(Scratch));
        Assert.Equal(3, File.ReadAllBytes(PathUnder(old.FullName, "log")).Length);
    }

    [Fact]
    public void Inventory_BoundsFilesAndDirectoriesAcrossAllRetainedWorkspaces()
    {
        var first = Directory.CreateDirectory(PathUnder(Scratch, "evidence-workspace-" + Guid.NewGuid().ToString("N")));
        File.WriteAllBytes(PathUnder(first.FullName, "log"), [1, 2, 3]);
        Assert.Null(LocalEvidenceLifecycle.Inspect(Scratch, maximumEntries: 1));
        Assert.Equal(3L, LocalEvidenceLifecycle.Inspect(Scratch, maximumEntries: 2));
        var second = Directory.CreateDirectory(PathUnder(Scratch, "evidence-workspace-" + Guid.NewGuid().ToString("N")));
        File.WriteAllBytes(PathUnder(second.FullName, "log"), [4]);
        Assert.Null(LocalEvidenceLifecycle.Inspect(Scratch, maximumEntries: 2));
        Assert.Equal(4L, LocalEvidenceLifecycle.Inspect(Scratch, maximumEntries: 4));
    }

    [Fact]
    public void Inventory_RefusesLinksAndKeepsTheTarget()
    {
        if (OperatingSystem.IsWindows()) return;
        var old = Directory.CreateDirectory(PathUnder(Scratch, "evidence-workspace-" + Guid.NewGuid().ToString("N")));
        var target = PathUnder(_repository, "data");
        File.WriteAllText(target, "intact");
        File.CreateSymbolicLink(PathUnder(old.FullName, "alias"), target);
        Assert.Null(LocalEvidenceLifecycle.Inspect(Scratch));
        Assert.Equal("intact", File.ReadAllText(target));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(LocalEvidenceDiskBudget.RetainedLimit)]
    [InlineData(long.MaxValue)]
    public void Backlog_RejectsIncompleteOrOverBudgetInventory(long? bytes)
    {
        using var state = new LocalEvidenceOutput.ManagedRun(Scratch);
        state.RequireRetainedCapacity(LocalEvidenceDiskBudget.RetainedLimit - 1);
        Assert.False(state.Deferred);
        Assert.Throws<IOException>(() => state.RequireRetainedCapacity(bytes));
        Assert.True(state.Deferred);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task Inventory_RefusesExcessiveDepthBeforeOrAfterWaitingOnlyForManagedOutput(bool managed, bool afterGrant)
    {
        var old = PathUnder(Scratch, "evidence-workspace-" + Guid.NewGuid().ToString("N"));
        var deep = PathUnder(old, Enumerable.Repeat("d", 65).ToArray());
        if (!afterGrant) Directory.CreateDirectory(deep);
        var queue = PathUnder(_repository, "queue");
        var run = LocalEvidenceOutput.RunAsync(_repository, "local", Git, async (output, state) =>
        {
            state.BeginPreparation();
            await state.AdmitProducersAsync(queue, [output], default);
            if (afterGrant) Directory.CreateDirectory(deep);
            state.RecheckRetained();
            state.BeginProduction(default);
            return LocalEvidenceOutput.RunOutcome.NoChanges;
        }, managed ? null : PathUnder(_repository, "caller"), readAvailableBytes: _ => LocalEvidenceDiskBudget.Headroom + LocalEvidenceDiskBudget.ColdBytes);

        if (managed)
        {
            await Assert.ThrowsAsync<IOException>(() => run);
            Assert.Equal(afterGrant, Directory.Exists(queue));
        }
        else Assert.Equal(0, await run);
        Assert.True(Directory.Exists(deep));
        Assert.False(File.Exists(PathUnder(Control, "run.pending-cleanup")));
    }

    [Fact]
    public async Task AdmissionAndProduction_RequireAnOwnedCleanupGuard()
    {
        var queue = PathUnder(_repository, "queue");
        using var state = new LocalEvidenceOutput.ManagedRun(Scratch);

        Assert.Throws<InvalidOperationException>(() => state.BeginProduction(default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => state.AdmitProducersAsync(queue, [_repository], default));

        Assert.False(Directory.Exists(queue));
    }

    [Fact]
    public async Task UnconfirmedHostCleanup_CannotSuspendOrClearItsGuard()
    {
        var pending = PathUnder(Control, "run.pending-cleanup");
        var queue = PathUnder(_repository, "queue");
        await Assert.ThrowsAsync<InvalidOperationException>(() => LocalEvidenceOutput.RunAsync(
            _repository, "local", Git, async (_, run) =>
            {
                run.BeginHostExecution();
                run.RecordHostCleanup(false);
                Assert.Throws<InvalidOperationException>(() => run.BeginProduction(default));
                await Assert.ThrowsAsync<InvalidOperationException>(() => run.AdmitProducersAsync(queue, [_repository], default));
                return LocalEvidenceOutput.RunOutcome.NoChanges;
            }));

        Assert.True(File.Exists(pending));
        Assert.False(Directory.Exists(queue));
    }

    [Fact]
    public async Task Admission_RestartRefusesAReplacementPlacedWhileTheGuardWasSuspended()
    {
        var pending = PathUnder(Control, "run.pending-cleanup");
        var queue = PathUnder(_repository, "queue");
        var output = PathUnder(_repository, "output");
        await Assert.ThrowsAnyAsync<IOException>(() => LocalEvidenceOutput.RunAsync(_repository, "local", Git, async (_, run) =>
        {
            await run.AdmitProducersAsync(queue, [output], default,
                report: _ => File.WriteAllText(pending, "replacement"));
            return LocalEvidenceOutput.RunOutcome.NoChanges;
        }, output, readAvailableBytes: _ => long.MaxValue));

        Assert.Equal("replacement", File.ReadAllText(pending));
        Assert.Empty(Directory.GetDirectories(queue));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BeginProduction_RejectsALostOrReplacedGuardAfterAdmission(bool replace)
    {
        var pending = PathUnder(Control, "run.pending-cleanup");
        var queue = PathUnder(_repository, "queue");
        var output = PathUnder(_repository, "output");
        await Assert.ThrowsAnyAsync<IOException>(() => LocalEvidenceOutput.RunAsync(_repository, "local", Git, async (_, run) =>
        {
            await run.AdmitProducersAsync(queue, [output], default);
            // Rename so Windows can reuse the name while the original marker is still open.
            File.Move(pending, PathUnder(Control, "displaced"));
            if (replace) File.WriteAllText(pending, "replacement");
            run.BeginProduction(default);
            return LocalEvidenceOutput.RunOutcome.NoChanges;
        }, output, readAvailableBytes: _ => long.MaxValue));

        Assert.Equal(replace, File.Exists(pending));
        if (replace) Assert.Equal("replacement", File.ReadAllText(pending));
        Assert.Empty(Directory.GetDirectories(queue));
    }

    [Theory]
    [InlineData(7)]
    [InlineData(10)]
    [InlineData(12)]
    [InlineData(15)]
    public async Task RecheckAfterPack_UsesThisGrantAndSharedHeadroom(int gibibytes)
    {
        var reserved = (long)gibibytes << 30;
        var threshold = reserved + (7L << 29);
        await LocalEvidenceOutput.RunAsync(_repository, "local", Git, async (output, run) =>
        {
            var grant = await run.AdmitProducersAsync(PathUnder(_repository, "queue"), [output], default, reservedBytes: reserved);
            Assert.Equal(reserved, grant.ReservedBytes);
            run.BeginProduction(default);
            run.RecheckAfterPack(output, _repository, _ => threshold);
            Assert.Throws<IOException>(() => run.RecheckAfterPack(output, _repository, _ => threshold - 1));
            Assert.True(run.RetainCandidate);
            return LocalEvidenceOutput.RunOutcome.NoChanges;
        }, readAvailableBytes: _ => threshold);
    }

    [Fact]
    public async Task RecheckAfterPack_VisitsTheProofHostAndAdditionalProducerVolumes()
    {
        var queue = PathUnder(_repository, "queue");
        var output = PathUnder(_repository, "output");
        var hostScratch = PathUnder(_repository, "host-scratch");
        var otherVolume = PathUnder(_repository, "other-volume");
        var checkedPaths = new List<string>();
        await LocalEvidenceOutput.RunAsync(_repository, "local", Git, async (_, run) =>
        {
            await run.AdmitProducersAsync(queue, [output, hostScratch, otherVolume], default);
            run.BeginProduction(default);
            run.RecheckAfterPack(output, hostScratch, path =>
            {
                checkedPaths.Add(path);
                return long.MaxValue;
            });
            return LocalEvidenceOutput.RunOutcome.NoChanges;
        }, output, readAvailableBytes: _ => long.MaxValue);

        Assert.Equal([output, hostScratch, otherVolume], checkedPaths);
        Assert.Empty(Directory.GetDirectories(queue));
    }

    private sealed class FaultingJournalStream : MemoryStream
    {
        internal bool FailWrites { get; set; }
        internal bool FailFlush { get; set; }
        internal bool FailDispose { get; set; }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (FailWrites) throw new IOException("injected journal write failure");
            base.Write(buffer);
        }

        public override void WriteByte(byte value)
        {
            if (FailWrites) throw new IOException("injected journal write failure");
            base.WriteByte(value);
        }

        public override void Flush()
        {
            if (FailFlush) throw new IOException("injected journal flush failure");
            base.Flush();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && FailDispose) throw new IOException("injected journal dispose failure");
            base.Dispose(disposing);
        }
    }

    public void Dispose() => NativeEvidenceTestDirectory.Delete(_repository);
}
