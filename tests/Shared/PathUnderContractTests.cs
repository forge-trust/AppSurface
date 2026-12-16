namespace ForgeTrust.AppSurface.Core.Tests;

/// <summary>Exercises the shared lexical path contract in Core and PackageIndex.</summary>
public sealed class PathUnderContractTests
{
    private static readonly string BaseDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));

    [Fact]
    public void PathUnder_ShouldResolveNestedRelativeSegments()
    {
        var result = PathUtils.PathUnder(BaseDirectory, "receipts", "receipt.json");

        Assert.True(Path.IsPathFullyQualified(result));
        Assert.Equal(new[] { "receipts", "receipt.json" },
            Path.GetRelativePath(BaseDirectory, result).Split(Path.DirectorySeparatorChar));
    }

    [Fact]
    public void PathUnder_ShouldAllowTheBasePath()
    {
        var result = PathUtils.PathUnder(BaseDirectory, ".");

        Assert.Equal(BaseDirectory, result);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void PathUnder_ShouldRejectBlankBasePath(string? basePath)
    {
        Assert.ThrowsAny<ArgumentException>(() => PathUtils.PathUnder(basePath!, "receipt.json"));
    }

    [Fact]
    public void PathUnder_ShouldRejectNullSegments()
    {
        Assert.Throws<ArgumentNullException>(() => PathUtils.PathUnder(BaseDirectory, null!));
    }

    [Fact]
    public void PathUnder_ShouldRejectNoSegments()
    {
        Assert.Throws<ArgumentException>(() => PathUtils.PathUnder(BaseDirectory));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("/")]
    [InlineData("\\")]
    [InlineData("C:\\outside.txt")]
    [InlineData("C:/outside.txt")]
    [InlineData("../outside.txt")]
    [InlineData(".. ")]
    [InlineData(" ..")]
    [InlineData(" \t..\t ")]
    [InlineData("nested/../outside.txt")]
    [InlineData("nested/.. /outside.txt")]
    public void PathUnder_ShouldRejectUnsafeRelativeSegments(string? segment)
    {
        Assert.Throws<ArgumentException>(() => PathUtils.PathUnder(BaseDirectory, segment!));
    }
}
