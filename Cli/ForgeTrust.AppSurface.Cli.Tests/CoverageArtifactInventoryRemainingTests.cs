using ForgeTrust.AppSurface.Evidence.Coverage;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Cli.Tests;

public sealed class CoverageArtifactInventoryRemainingTests
{
    [Fact]
    public void FreshTreeCannotExpandAnAlreadyFullExplicitFileInventory()
    {
        using var temp = TestDirectory.Create();
        var fresh = temp.CreateDirectory("fresh");
        var sentinel = Path.Join(fresh, "sentinel");
        File.WriteAllText(sentinel, "preserve");
        var inventory = new CoverageArtifactInventory(temp.Path, new FrozenClock());
        for (var index = 0; index < CoverageArtifactLimits.MaximumFiles; index++)
            inventory.RecordFile(TestPathUtils.PathUnder(temp.Path, "missing-" + index));
        inventory.RecordFreshTree(fresh);
        var error = Assert.Throws<InvalidDataException>(() => inventory.Capture(default));
        Assert.Contains("file limit", error.Message, StringComparison.Ordinal);
        Assert.Equal("preserve", File.ReadAllText(sentinel));
    }

    /// <summary>
    /// Proves the encoded-metadata limit at its exact boundary without writing thousands of files.
    /// </summary>
    /// <remarks>
    /// The production limit is <see cref="CoverageArtifactLimits.RunInventoryMaxBytes"/> (2 MiB). Reaching it with
    /// real files takes about 2,800 long paths, which made this the second-slowest test in the project on a busy
    /// machine. The inventory's <c>maximumEncodedBytes</c> parameter lowers the limit, so a few files reach it, and
    /// the test can pin both sides: the exact encoded size is accepted and one byte less is refused.
    /// </remarks>
    [Fact]
    public void PortableFileInventoryCannotPublishOversizedEncodedMetadata()
    {
        using var temp = TestDirectory.Create();
        var relativeParent = string.Join('/', Enumerable.Repeat(new string('x', 240), 3));
        var parent = TestPathUtils.PathUnder(temp.Path, relativeParent);
        Directory.CreateDirectory(parent);
        const int count = 8;
        var paths = Enumerable.Range(0, count)
            .Select(index => TestPathUtils.PathUnder(parent, "coverage-" + index.ToString("D4") + ".xml"))
            .ToArray();
        foreach (var path in paths) File.WriteAllBytes(path, []);

        var entries = Inventory(CoverageArtifactLimits.RunInventoryMaxBytes).Capture(default);
        var encodedBytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(entries).LongLength;
        Assert.Equal(count, entries.Count);

        Assert.Equal(count, Inventory(encodedBytes).Capture(default).Count);
        var error = Assert.Throws<InvalidDataException>(() => Inventory(encodedBytes - 1).Capture(default));
        Assert.Contains("encoded metadata limit", error.Message, StringComparison.Ordinal);
        Assert.Equal(count, Directory.EnumerateFiles(parent).Count());
        Assert.All(Directory.EnumerateFiles(parent), path => Assert.Equal(0, new FileInfo(path).Length));

        CoverageArtifactInventory Inventory(long maximumEncodedBytes)
        {
            var inventory = new CoverageArtifactInventory(temp.Path, new FrozenClock(), maximumEncodedBytes: maximumEncodedBytes);
            foreach (var path in paths) inventory.RecordFile(path);
            return inventory;
        }
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-1L)]
    [InlineData(CoverageArtifactLimits.RunInventoryMaxBytes + 1)]
    public void EncodedMetadataLimitCannotBeDisabledOrRaisedAboveTheProductionLimit(long maximumEncodedBytes)
    {
        using var temp = TestDirectory.Create();
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new CoverageArtifactInventory(temp.Path, new FrozenClock(), maximumEncodedBytes: maximumEncodedBytes));
    }

    private sealed class FrozenClock : TimeProvider
    {
        public override long GetTimestamp() => 0;
    }
}
