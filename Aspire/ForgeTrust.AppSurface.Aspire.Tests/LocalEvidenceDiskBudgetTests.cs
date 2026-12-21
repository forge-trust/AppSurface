using ForgeTrust.AppSurface.Evidence.Validation;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Aspire.Tests;

public sealed class LocalEvidenceDiskBudgetTests
{
    private const long Gibibyte = 1024L * 1024 * 1024;

    [Fact]
    public void Budget_ReservesTheMinimumAndTwoEstimatedRuns()
    {
        Assert.Equal(Gibibyte, LocalEvidenceDiskBudget.MinimumFreeBytes);
        Assert.Equal(5 * Gibibyte / 2, LocalEvidenceDiskBudget.EstimatedRunBytes);
        Assert.Equal(2, LocalEvidenceDiskBudget.ConcurrentRunAllowance);
        Assert.Equal(6 * Gibibyte, LocalEvidenceDiskBudget.RequiredFreeBytes);
        Assert.Equal(
            LocalEvidenceDiskBudget.MinimumFreeBytes
            + LocalEvidenceDiskBudget.EstimatedRunBytes * LocalEvidenceDiskBudget.ConcurrentRunAllowance,
            LocalEvidenceDiskBudget.RequiredFreeBytes);
    }

    [Theory]
    [InlineData(6 * Gibibyte)]
    [InlineData(6 * Gibibyte + 1)]
    [InlineData(long.MaxValue)]
    public void RequireAvailableSpace_AllowsTheBoundaryAndMore(long availableBytes)
    {
        var path = TestPathUtils.PathUnder(Path.GetTempPath(), "local-evidence-disk-budget");

        LocalEvidenceDiskBudget.RequireAvailableSpace(path, _ => availableBytes);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(6 * Gibibyte - 1)]
    public void RequireAvailableSpace_RejectsInsufficientSpaceWithGuidance(long availableBytes)
    {
        var path = TestPathUtils.PathUnder(Path.GetTempPath(), "local-evidence-disk-budget");

        var failure = Assert.Throws<IOException>(() =>
            LocalEvidenceDiskBudget.RequireAvailableSpace(path, _ => availableBytes));

        Assert.Contains(path, failure.Message, StringComparison.Ordinal);
        Assert.Contains("6 GiB", failure.Message, StringComparison.Ordinal);
        Assert.Contains("free space", failure.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RequireAvailableSpace_PassesTheRequestedPathToTheReader()
    {
        var path = TestPathUtils.PathUnder(Path.GetTempPath(), "local-evidence-disk-budget", "nested");
        string? observedPath = null;
        var calls = 0;

        LocalEvidenceDiskBudget.RequireAvailableSpace(path, requestedPath =>
        {
            calls++;
            observedPath = requestedPath;
            return 6 * Gibibyte;
        });

        Assert.Equal(1, calls);
        Assert.Equal(path, observedPath);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RequireAvailableSpace_WrapsReadFailuresAndFailsClosed(bool accessDenied)
    {
        var path = TestPathUtils.PathUnder(Path.GetTempPath(), "local-evidence-disk-budget");
        Exception readFailure = accessDenied
            ? new UnauthorizedAccessException("Volume access denied.")
            : new IOException("Volume unavailable.");

        var failure = Assert.Throws<IOException>(() =>
            LocalEvidenceDiskBudget.RequireAvailableSpace(path, _ => throw readFailure));

        Assert.Same(readFailure, failure.InnerException);
    }

    [Fact]
    public void RequireAvailableSpace_RejectsAnUnavailableNegativeReading()
    {
        var path = TestPathUtils.PathUnder(Path.GetTempPath(), "local-evidence-disk-budget");

        var failure = Assert.Throws<IOException>(() =>
            LocalEvidenceDiskBudget.RequireAvailableSpace(path, _ => -1));

        Assert.Contains(path, failure.Message, StringComparison.Ordinal);
        Assert.Contains("free space", failure.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("\0")]
    public void RequireAvailableSpace_RejectsInvalidPaths(string? path)
    {
        Assert.ThrowsAny<ArgumentException>(() => LocalEvidenceDiskBudget.RequireAvailableSpace(path!));
    }

    [Fact]
    public void ReadAvailableBytes_UsesAnExistingAncestorForFutureOutput()
    {
        var path = TestPathUtils.PathUnder(Path.GetTempPath(), "local-evidence-disk-budget-" + Guid.NewGuid().ToString("N"), "proof");

        Assert.True(LocalEvidenceDiskBudget.ReadAvailableBytes(path) >= 0);
    }

    [Fact]
    public void ReadAvailableBytes_RejectsFiles()
    {
        var path = typeof(LocalEvidenceDiskBudgetTests).Assembly.Location;

        Assert.Throws<IOException>(() => LocalEvidenceDiskBudget.ReadAvailableBytes(path));
    }
}
