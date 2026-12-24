namespace ForgeTrust.AppSurface.PackageIndex.Tests;

public sealed class DurableTemplateStagingTests : IDisposable
{
    private readonly string _root = TestPathUtils.PathUnder(
        OperatingSystem.IsMacOS() ? "/private/tmp" : Path.GetTempPath(),
        "template-stage-guards", Guid.NewGuid().ToString("N"));

    public DurableTemplateStagingTests()
    {
        Directory.CreateDirectory(_root);
    }

    [Theory]
    [InlineData("tmp", true)]
    [InlineData("var", true)]
    [InlineData("tmp-sibling", false)]
    [InlineData("various", false)]
    public void OnlyMacOsTemporaryDirectoryAliasesExpandUnderPrivate(string directory, bool alias)
    {
        var volume = Path.GetPathRoot(_root)!;
        var path = TestPathUtils.PathUnder(volume, directory, "scratch");
        var expected = OperatingSystem.IsMacOS() && alias
            ? TestPathUtils.PathUnder(volume, "private", directory, "scratch")
            : path;

        Assert.Equal(expected, DurableTemplateStaging.NormalizeTemporaryPath(path));
        Assert.Equal(expected, DurableTemplateStaging.NormalizeTemporaryPath(expected));
    }

    [Fact]
    public void CleanupRequiresAnExistingTreeAndLeavesItsContentsInPlace()
    {
        var cache = TestPathUtils.PathUnder(_root, ".nuget", "packages");
        Assert.ThrowsAny<IOException>(() => DurableTemplateStaging.RequireRegularTree(cache));

        Directory.CreateDirectory(cache);
        var first = TestPathUtils.PathUnder(cache, "first");
        var second = TestPathUtils.PathUnder(cache, "second");
        File.WriteAllText(first, "one");
        File.WriteAllText(second, "two");

        DurableTemplateStaging.RequireRegularTree(_root);

        Assert.Equal("one", File.ReadAllText(first));
        Assert.Equal("two", File.ReadAllText(second));
    }

    [DirectorySymlinkFact]
    public void CleanupRejectsLinkedDirectoriesInGeneratedOutputAndAboveTheRequestedRoot()
    {
        var owned = TestPathUtils.PathUnder(_root, "owned");
        var generated = TestPathUtils.PathUnder(owned, "obj", ".cache");
        var external = TestPathUtils.PathUnder(_root, "external");
        var target = TestPathUtils.PathUnder(external, "packages");
        Directory.CreateDirectory(generated);
        Directory.CreateDirectory(target);
        var link = TestPathUtils.PathUnder(generated, "link");
        Directory.CreateSymbolicLink(link, external);
        try
        {
            Assert.Throws<PackageIndexException>(() => DurableTemplateStaging.RequireRegularTree(owned));
            Assert.Throws<PackageIndexException>(() =>
                DurableTemplateStaging.RequireRegularTree(TestPathUtils.PathUnder(link, "packages")));
            Assert.True(Directory.Exists(target));
        }
        finally
        {
            Directory.Delete(link);
        }
    }

    [UnixFileSystemFact]
    public void CleanupRejectsADanglingFileLinkInAHiddenDirectory()
    {
        var cache = TestPathUtils.PathUnder(_root, ".nuget");
        Directory.CreateDirectory(cache);
        var link = TestPathUtils.PathUnder(cache, "broken");
        File.CreateSymbolicLink(link, TestPathUtils.PathUnder(_root, "absent"));

        Assert.Throws<PackageIndexException>(() => DurableTemplateStaging.RequireRegularTree(_root));
    }

    [Theory]
    [InlineData("absent")]
    [InlineData("file")]
    public void NonDirectorySourceNeverCreatesTheDestination(string sourceKind)
    {
        var source = Path.Join(_root, "source");
        var destination = Path.Join(_root, "candidate");
        if (sourceKind == "file") File.WriteAllText(source, "preserve source");

        var error = Assert.Throws<PackageIndexException>(() =>
            DurableTemplateStaging.Stage(source, destination, "0.2.0-preview.13"));

        Assert.Contains("existing regular source", error.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(destination));
        if (sourceKind == "file") Assert.Equal("preserve source", File.ReadAllText(source));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OccupiedDestinationIsPreservedBeforeAnyContentCopy(bool destinationIsDirectory)
    {
        var source = Path.Join(_root, "source");
        var destination = Path.Join(_root, "candidate");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Join(source, "source-sentinel"), "source contents");
        if (destinationIsDirectory) Directory.CreateDirectory(destination);
        var sentinel = destinationIsDirectory ? Path.Join(destination, "caller-sentinel") : destination;
        File.WriteAllText(sentinel, "preserve caller contents");

        Assert.Throws<PackageIndexException>(() =>
            DurableTemplateStaging.Stage(source, destination, "0.2.0-preview.13"));

        Assert.Equal("preserve caller contents", File.ReadAllText(sentinel));
        Assert.Equal("source contents", File.ReadAllText(Path.Join(source, "source-sentinel")));
        if (destinationIsDirectory) Assert.Single(Directory.EnumerateFileSystemEntries(destination));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
