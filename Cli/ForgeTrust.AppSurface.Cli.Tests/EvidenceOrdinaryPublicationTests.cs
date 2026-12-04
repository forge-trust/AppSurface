using System.Security.Cryptography;
using System.Text;
using ForgeTrust.AppSurface.Evidence.Coverage;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Cli.Tests;

public sealed class EvidenceOrdinaryPublicationTests
{
    [Fact]
    public void OrdinaryCaptureForwardsCancellationThroughTheNativeEnumerationCallChain()
    {
        using var directory = TestDirectory.Create();
        var tree = TestPathUtils.PathUnder(directory.Path, "reports");
        Directory.CreateDirectory(tree);
        for (var index = 0; index < 3; index++) File.WriteAllText(TestPathUtils.PathUnder(tree, $"report-{index}.txt"), "report");
        using var cancellation = new CancellationTokenSource();
        var reads = 0;
        IEnumerable<string> WindowsNames()
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(tree))
            {
                reads++;
                cancellation.Cancel();
                yield return path;
            }
        }
        var calls = new CoverageRunOutputLease.CoverageArtifactEnumerationCalls
        {
            EnumerateWindowsNames = _ => WindowsNames(),
            ReadDirectory = stream =>
            {
                reads++;
                cancellation.Cancel();
                return CoverageRunOutputLease.CoverageArtifactEnumerationCalls.Default.ReadDirectory(stream);
            }
        };
        var inventory = new CoverageArtifactInventory(directory.Path, TimeProvider.System, calls);
        inventory.EnableOrdinaryCapture();
        inventory.RecordFreshTree(tree);

        Assert.ThrowsAny<OperationCanceledException>(() => inventory.CaptureOrdinary(cancellation.Token));

        // Removing the token at either forwarding boundary enumerates the entire tree before the outer check throws.
        Assert.Equal(1, reads);
        Assert.Equal(3, Directory.GetFiles(tree).Length);
    }

    [Fact]
    public async Task OrdinaryCaptureIncludesOnlyRegisteredOwnedFilesAndIsIdempotentlyEnabled()
    {
        using var directory = TestDirectory.Create();
        var inventory = new CoverageArtifactInventory(directory.Path, TimeProvider.System);
        inventory.EnableOrdinaryCapture();
        inventory.EnableOrdinaryCapture();
        var bytes = Encoding.UTF8.GetBytes("owned report");
        var report = TestPathUtils.PathUnder(directory.Path, "report.txt");
        await File.WriteAllBytesAsync(report, bytes);
        await File.WriteAllTextAsync(TestPathUtils.PathUnder(directory.Path, "foreign.txt"), "unregistered");
        inventory.RecordFile(report);

        var captured = Assert.Single(inventory.CaptureOrdinary(CancellationToken.None));

        Assert.Equal("report.txt", captured.Path);
        Assert.Equal(bytes.Length, captured.Length);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), captured.Sha256);
        Assert.Equal(captured, Assert.Single(inventory.Capture(CancellationToken.None)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OrdinaryCapturePreservesOwnedFilesBeyondTheOptionalHistoryLimit(bool freshTree)
    {
        using var directory = TestDirectory.Create();
        var tree = directory.CreateDirectory("reports");
        var first = TestPathUtils.PathUnder(tree, "first.txt");
        var second = TestPathUtils.PathUnder(tree, "second.txt");
        var inventory = new CoverageArtifactInventory(directory.Path, new FrozenClock(), maximumHistoryFiles: 1);
        inventory.EnableOrdinaryCapture();
        File.WriteAllText(first, "first");
        if (freshTree) inventory.RecordFreshTree(tree);
        else inventory.RecordFile(first);
        Assert.Equal("reports/first.txt", Assert.Single(inventory.Capture(CancellationToken.None)).Path);

        File.WriteAllText(second, "second");
        if (freshTree)
        {
            Assert.Throws<IOException>(() => inventory.Capture(CancellationToken.None));
        }
        else
        {
            inventory.RecordFile(second);
            Assert.Throws<InvalidDataException>(() => inventory.Capture(CancellationToken.None));
        }

        Assert.Equal(["reports/first.txt", "reports/second.txt"],
            inventory.CaptureOrdinary(CancellationToken.None).Select(entry => entry.Path));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(CoverageArtifactLimits.MaximumFiles + 1)]
    public void HistoryLimitMustBePositiveAndWithinTheProductionCap(int limit)
    {
        using var directory = TestDirectory.Create();
        Assert.Throws<ArgumentOutOfRangeException>("maximumHistoryFiles", () =>
            new CoverageArtifactInventory(directory.Path, TimeProvider.System, maximumHistoryFiles: limit));
    }

    [Fact]
    public void OrdinaryCaptureRequiresOptInBeforeIncompleteRegistration()
    {
        using var directory = TestDirectory.Create();
        var inventory = new CoverageArtifactInventory(directory.Path, TimeProvider.System);
        Assert.Throws<InvalidDataException>(() => inventory.CaptureOrdinary(CancellationToken.None));
        inventory.RecordFile(Path.Join(directory.Path, "..", "outside.txt"));
        inventory.EnableOrdinaryCapture();
        Assert.Throws<InvalidDataException>(() => inventory.CaptureOrdinary(CancellationToken.None));
    }

    [Fact]
    public void OrdinaryCaptureHonorsCancellationEvenForAnEmptyPublicationSet()
    {
        using var directory = TestDirectory.Create();
        var inventory = new CoverageArtifactInventory(directory.Path, TimeProvider.System);
        inventory.EnableOrdinaryCapture();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => inventory.CaptureOrdinary(cancellation.Token));
    }

    private sealed class FrozenClock : TimeProvider
    {
        public override long GetTimestamp() => 0;
    }
}
