using System.IO.Compression;
using ForgeTrust.AppSurface.Evidence.Aspire;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Validation;
using ForgeTrust.AppSurface.Testing;
using SystemConsole = System.Console;

namespace ForgeTrust.AppSurface.Aspire.Tests;

[Collection("Native evidence program")]
public sealed class LocalEvidenceReuseTests
{
    [Fact]
    public async Task LookupAsync_RechecksReceiptMutationAndRevocationBeforeReuse()
    {
        using var fixture = await ReuseFixture.CreateAsync();
        var inputDigest = await fixture.RecordCurrentPassAsync();
        var verifyCalls = 0;

        var reuse = new LocalEvidenceReuse(fixture.Control, fixture.Archive);
        var admitted = await reuse.LookupAsync(
            fixture.BindInputCapture(), forceFresh: false, _ =>
            {
                verifyCalls++;
                return Task.CompletedTask;
            }, CancellationToken.None);

        Assert.Equal(LocalEvidenceReuse.Decision.Reused, admitted.Decision);
        Assert.Equal(inputDigest, admitted.Inputs.Digest);
        Assert.Equal(1, verifyCalls);

        var replacementControl = TestPathUtils.PathUnder(fixture.Root, "replacement-receipt");
        Directory.CreateDirectory(replacementControl);
        var replacementArchiveDigest = new string('0', 64);
        new LocalEvidenceReuse(replacementControl, fixture.Archive)
            .RecordSuccess(inputDigest, replacementArchiveDigest);
        var replacementReceipt = TestPathUtils.PathUnder(replacementControl, "latest-pass.json");

        var changed = await reuse.LookupAsync(
            fixture.BindInputCapture(), forceFresh: false, _ =>
            {
                File.Copy(replacementReceipt, fixture.Receipt, overwrite: true);
                return Task.CompletedTask;
            }, CancellationToken.None);

        Assert.Equal(LocalEvidenceReuse.Decision.ProofUnusable, changed.Decision);
        Assert.Equal(await File.ReadAllTextAsync(replacementReceipt), await File.ReadAllTextAsync(fixture.Receipt));
        reuse.CommitFresh(CancellationToken.None);
        Assert.False(File.Exists(fixture.Receipt));

        await fixture.RecordCurrentPassAsync();
        var revoked = await reuse.LookupAsync(
            fixture.BindInputCapture(), forceFresh: false, _ =>
            {
                File.WriteAllText(fixture.Revocation, "revoked during source verification");
                return Task.CompletedTask;
            }, CancellationToken.None);

        Assert.Equal(LocalEvidenceReuse.Decision.ProofUnusable, revoked.Decision);
        Assert.True(File.Exists(fixture.Receipt));
        reuse.CommitFresh(CancellationToken.None);
        Assert.False(File.Exists(fixture.Receipt));
        Assert.True(File.Exists(fixture.Revocation));
    }

    [Fact]
    public async Task LookupAsync_RejectsArchiveDeletionAndReadFailureDuringHashing()
    {
        using var fixture = await ReuseFixture.CreateAsync();
        await fixture.RecordCurrentPassAsync();

        if (!OperatingSystem.IsWindows())
        {
            var deleted = await new LocalEvidenceReuse(fixture.Control, fixture.Archive,
                async (stream, token) =>
                {
                    File.Delete(fixture.Archive);
                    return await ValidationProof.HashAsync(stream, token);
                }).LookupAsync(fixture.BindInputCapture(), forceFresh: false,
                    _ => Task.CompletedTask, CancellationToken.None);

            Assert.Equal(LocalEvidenceReuse.Decision.ProofMissing, deleted.Decision);
            Assert.False(File.Exists(fixture.Archive));
            Assert.True(File.Exists(fixture.Receipt));
            new LocalEvidenceReuse(fixture.Control, fixture.Archive).CommitFresh(CancellationToken.None);
            Assert.False(File.Exists(fixture.Receipt));

            fixture.WriteArchive();
            await fixture.RecordCurrentPassAsync();
        }

        var unreadable = await new LocalEvidenceReuse(fixture.Control, fixture.Archive,
            (_, _) => Task.FromException<string>(new IOException("Simulated archive read failure.")))
            .LookupAsync(fixture.BindInputCapture(), forceFresh: false,
                _ => Task.CompletedTask, CancellationToken.None);

        Assert.Equal(LocalEvidenceReuse.Decision.ProofUnusable, unreadable.Decision);
        Assert.True(File.Exists(fixture.Archive));
        Assert.True(File.Exists(fixture.Receipt));
    }

    [Fact]
    public async Task LookupAsync_PropagatesSourceReadFailureAfterHashingTheArchive()
    {
        using var fixture = await ReuseFixture.CreateAsync();
        await fixture.RecordCurrentPassAsync();
        var sourceFailure = new IOException("Simulated source read failure.");
        var reuse = new LocalEvidenceReuse(fixture.Control, fixture.Archive);

        var exception = await Assert.ThrowsAsync<IOException>(() =>
            reuse.LookupAsync(fixture.BindInputCapture(), forceFresh: false,
                _ => Task.FromException(sourceFailure), CancellationToken.None));

        Assert.Same(sourceFailure, exception);
        Assert.True(File.Exists(fixture.Receipt));
    }

    [Fact]
    public async Task LookupAsync_ReturnsRecheckedInputsWhenTheComparisonChanges()
    {
        using var fixture = await ReuseFixture.CreateAsync();
        await fixture.RecordCurrentPassAsync();
        var reuse = new LocalEvidenceReuse(fixture.Control, fixture.Archive);

        var result = await reuse.LookupAsync(fixture.BindInputCapture(), forceFresh: false,
            _ => RunGitAsync(fixture.Root, "commit", "--quiet", "--no-gpg-sign", "--allow-empty", "-m", "move comparison"),
            CancellationToken.None);

        Assert.Equal(LocalEvidenceReuse.Decision.InputsChanged, result.Decision);
        Assert.Equal(LocalEvidenceInputFingerprint.UnavailableReason.ComparisonChanged, result.Inputs.Reason);
        Assert.Null(result.Inputs.Digest);
        Assert.True(File.Exists(fixture.Receipt));
    }

    [Fact]
    public async Task CommitFresh_OnlyInvalidatesTheReceiptOnceAdmissionSucceeds()
    {
        using var fixture = await ReuseFixture.CreateAsync();
        await fixture.RecordCurrentPassAsync();
        var original = await File.ReadAllBytesAsync(fixture.Receipt);
        var reuse = new LocalEvidenceReuse(fixture.Control, fixture.Archive);

        var result = await reuse.LookupAsync(fixture.BindInputCapture(), forceFresh: true,
            _ => Task.CompletedTask, CancellationToken.None);

        Assert.Equal(LocalEvidenceReuse.Decision.ForcedFresh, result.Decision);
        Assert.Throws<OperationCanceledException>(() => reuse.CommitFresh(new CancellationToken(canceled: true)));
        Assert.Equal(original, await File.ReadAllBytesAsync(fixture.Receipt));
        Assert.False(File.Exists(fixture.Revocation));

        reuse.CommitFresh(CancellationToken.None);
        Assert.False(File.Exists(fixture.Receipt));
        Assert.True(File.Exists(fixture.Archive));
    }

    [Fact]
    public async Task LookupAsync_MapsUnavailableInputsAndRecordSuccessPreservesRevocationOnWriteFailure()
    {
        using var fixture = await ReuseFixture.CreateAsync();
        var reuse = new LocalEvidenceReuse(fixture.Control, fixture.Archive);

        var movedComparison = await reuse.LookupAsync(fixture.BindInputCapture(fixture.Inputs with { ComparisonCommit = new string('0', 40) }),
            forceFresh: false, _ => Task.CompletedTask, CancellationToken.None);
        Assert.Equal(LocalEvidenceReuse.Decision.InputsChanged, movedComparison.Decision);
        Assert.Equal(LocalEvidenceInputFingerprint.UnavailableReason.ComparisonChanged, movedComparison.Inputs.Reason);

        var unavailableInputs = await reuse.LookupAsync(fixture.BindInputCapture(fixture.Inputs with { ComparisonRevision = string.Empty }),
            forceFresh: false, _ => Task.CompletedTask, CancellationToken.None);
        Assert.Equal(LocalEvidenceReuse.Decision.InputsUnavailable, unavailableInputs.Decision);

        var missingSdkPath = TestPathUtils.PathUnder(fixture.Root, "missing-dotnet");
        var unavailableSdk = await reuse.LookupAsync(fixture.BindInputCapture(fixture.Inputs with { Dotnet = missingSdkPath }),
            forceFresh: false, _ => Task.CompletedTask, CancellationToken.None);
        Assert.Equal(LocalEvidenceReuse.Decision.SdkUnavailable, unavailableSdk.Decision);

        Directory.CreateDirectory(fixture.Receipt);
        var sentinel = TestPathUtils.PathUnder(fixture.Receipt, "sentinel");
        File.WriteAllText(sentinel, "preserve occupied receipt data");
        File.WriteAllText(fixture.Revocation, "prior receipt remains revoked");
        var originalError = SystemConsole.Error;
        using var capturedError = new StringWriter();
        try
        {
            SystemConsole.SetError(capturedError);
            reuse.RecordSuccess(new string('a', 64), new string('b', 64));
        }
        finally
        {
            SystemConsole.SetError(originalError);
        }

        Assert.Contains("Could not record the local evidence reuse receipt:", capturedError.ToString(), StringComparison.Ordinal);
        Assert.True(Directory.Exists(fixture.Receipt));
        Assert.Equal("preserve occupied receipt data", File.ReadAllText(sentinel));
        Assert.True(File.Exists(fixture.Revocation));
    }

    private sealed class ReuseFixture : IDisposable
    {
        private ReuseFixture()
        {
            Root = Directory.CreateTempSubdirectory("local-evidence-reuse-").FullName;
        }

        internal string Root { get; }
        internal string Control => TestPathUtils.PathUnder(Root, ".git", "appsurface-local-evidence");
        internal string Archive => TestPathUtils.PathUnder(Root, "TestResults", "repository-evidence", "local", "latest.zip");
        internal string Receipt => TestPathUtils.PathUnder(Control, "latest-pass.json");
        internal string Revocation => TestPathUtils.PathUnder(Control, "latest-pass.revoked");
        internal string Commit { get; private set; } = string.Empty;
        internal LocalEvidenceInputFingerprint.Inputs Inputs => new(Root, "HEAD", Commit,
            new string('a', 64), new string('b', 64), "local", null,
            new EvidenceProfile("empty", EvidenceProfileScope.Targeted, [], [], []));

        internal static async Task<ReuseFixture> CreateAsync()
        {
            var fixture = new ReuseFixture();
            try
            {
                File.WriteAllText(TestPathUtils.PathUnder(fixture.Root, "tracked.txt"), "minimal committed input");
                await RunGitAsync(fixture.Root, "init", "--quiet");
                await RunGitAsync(fixture.Root, "config", "user.name", "Local evidence reuse tests");
                await RunGitAsync(fixture.Root, "config", "user.email", "local-evidence-reuse@example.invalid");
                await RunGitAsync(fixture.Root, "add", "tracked.txt");
                await RunGitAsync(fixture.Root, "commit", "--quiet", "--no-gpg-sign", "-m", "minimal fixture");
                fixture.Commit = await RunGitAsync(fixture.Root, "rev-parse", "HEAD");
                Directory.CreateDirectory(fixture.Control);
                fixture.WriteArchive();
                return fixture;
            }
            catch
            {
                fixture.Dispose();
                throw;
            }
        }

        internal void WriteArchive()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Archive)!);
            using var archive = ZipFile.Open(Archive, ZipArchiveMode.Create);
            using var writer = new StreamWriter(archive.CreateEntry("evidence-summary.md").Open());
            writer.Write("# Verified local evidence\n");
        }

        internal Func<CancellationToken, Task<LocalEvidenceInputFingerprint.Snapshot>> BindInputCapture(
            LocalEvidenceInputFingerprint.Inputs? inputs = null)
        {
            var selectedInputs = inputs ?? Inputs;
            var settlement = new RepositoryCommandSettlement();
            return token => LocalEvidenceInputFingerprint.CaptureAsync(selectedInputs, settlement, token);
        }

        internal async Task<string> RecordCurrentPassAsync()
        {
            var snapshot = await LocalEvidenceInputFingerprint.CaptureAsync(
                Inputs, new RepositoryCommandSettlement(), CancellationToken.None);
            Assert.NotNull(snapshot.Digest);
            var archiveDigest = await ValidationProof.HashAsync(Archive, CancellationToken.None);
            new LocalEvidenceReuse(Control, Archive).RecordSuccess(snapshot.Digest!, archiveDigest);
            Assert.True(File.Exists(Receipt));
            return snapshot.Digest!;
        }

        public void Dispose() => NativeEvidenceTestDirectory.Delete(Root);
    }

    private static Task<string> RunGitAsync(string workingDirectory, params string[] arguments) =>
        LocalEvidenceGitTestCommands.RunAsync(workingDirectory, arguments);
}
