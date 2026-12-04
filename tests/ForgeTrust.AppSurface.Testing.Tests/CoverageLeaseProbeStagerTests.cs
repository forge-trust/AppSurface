using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Testing.Tests;

public sealed class CoverageLeaseProbeStagerTests
{
    [Fact]
    public void DeleteAfterExitRemovesAnUnlockedAppHost()
    {
        var root = Directory.CreateTempSubdirectory("appsurface-probe-delete-");
        try
        {
            var appHost = TestPathUtils.PathUnder(root.FullName, "probe.exe");
            File.WriteAllText(appHost, "fixture");

            CoverageLeaseProbeStager.DeleteAfterExit(appHost);

            Assert.False(File.Exists(appHost));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WindowsDeleteRetriesImageAccessFailuresWithinItsBudget(bool releaseOnRetry)
    {
        var imageInUse = new UnauthorizedAccessException("The staged executable is still in use.");
        var waits = 0;

        var failure = Record.Exception(() => CoverageLeaseProbeStager.DeleteWindowsAppHost(
            delete: () =>
            {
                if (waits == 0 || !releaseOnRetry) throw imageInUse;
            },
            waitForRetry: () => waits++));

        if (releaseOnRetry)
        {
            Assert.Null(failure);
            Assert.Equal(1, waits);
        }
        else
        {
            Assert.Same(imageInUse, failure);
            Assert.Equal(50, waits);
        }
    }

    [Fact]
    public void WindowsDeletePropagatesAnUnrelatedFailureImmediately()
    {
        var missingParent = new DirectoryNotFoundException("The staged executable directory is missing.");

        var failure = Assert.Throws<DirectoryNotFoundException>(() => CoverageLeaseProbeStager.DeleteWindowsAppHost(
            delete: () => throw missingParent,
            waitForRetry: () => Assert.Fail("An unrelated I/O error must be propagated without a retry.")));

        Assert.Same(missingParent, failure);
    }
}
