using System.Text.Json;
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
        Assert.Contains("6 GiB", diagnostic.ToString(), StringComparison.Ordinal);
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
            _repository, "local", Git, (output, state) =>
            {
                Directory.CreateDirectory(PathUnder(output, "plan"));
                state.RequireProducerCapacity(true, _ => 0);
                throw new Xunit.Sdk.XunitException("Producer started");
            }));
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
        var snapshot = File.ReadAllBytes(record);
        Assert.ThrowsAny<IOException>(() => LocalEvidenceLifecycle.Start(Control, workspace, "local"));
        Assert.Equal(snapshot, File.ReadAllBytes(record));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(record));
    }

    [Fact]
    public void Inventory_IncludesOldScratchWithoutJournalAndIgnoresWarmPackages()
    {
        var old = Directory.CreateDirectory(PathUnder(Scratch, "evidence-workspace-" + Guid.NewGuid().ToString("N")));
        File.WriteAllBytes(PathUnder(old.FullName, "log"), [1, 2, 3]);
        var warm = Directory.CreateDirectory(PathUnder(Scratch, "package-restore"));
        File.WriteAllBytes(PathUnder(warm.FullName, "data"), [4, 5]);
        Assert.Equal(3L, LocalEvidenceLifecycle.Inspect(Scratch));
        Assert.Equal(3, File.ReadAllBytes(PathUnder(old.FullName, "log")).Length);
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
    [InlineData(LocalEvidenceDiskBudget.EstimatedRunBytes)]
    [InlineData(long.MaxValue)]
    public void Backlog_HoldsFreshManagedProducersOnly(long? retained)
    {
        var run = new LocalEvidenceOutput.ManagedRun(Scratch) { RetainedBytes = retained };
        Assert.Throws<IOException>(() => run.RequireProducerCapacity(false));
        Assert.True(run.Deferred);
        new LocalEvidenceOutput.ManagedRun(null) { RetainedBytes = retained }.RequireProducerCapacity(true, _ => 0);
    }

    [Fact]
    public void BelowLimit_AllowsFreshExecutionWithoutDeletingAnything()
    {
        var state = new LocalEvidenceOutput.ManagedRun(PathUnder(Scratch, "package-restore"))
            { RetainedBytes = LocalEvidenceDiskBudget.EstimatedRunBytes - 1 };
        state.RequireProducerCapacity(true, _ => LocalEvidenceDiskBudget.RequiredFreeBytes);
        state.RequireProducerCapacity(false, _ => throw new Xunit.Sdk.XunitException("Unexpected disk read"));
        Assert.False(state.Deferred);
    }

    public void Dispose() => NativeEvidenceTestDirectory.Delete(_repository);
}
