using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Testing.Tests;

public sealed class CoverageLeaseProbeStagerTests
{
    [Fact]
    public void ResolveAssemblyPathUsesCurrentConfigurationAndRequestedFramework()
    {
        var repository = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        var output = TestPathUtils.PathUnder(repository, "tests", "ForgeTrust.AppSurface.CoverageLeaseProbe", "bin", configuration);
        const string assembly = "ForgeTrust.AppSurface.CoverageLeaseProbe.dll";

        Assert.Equal(TestPathUtils.PathUnder(output, "net10.0", assembly), CoverageLeaseProbeStager.ResolveAssemblyPath());
        Assert.Equal(TestPathUtils.PathUnder(output, "alternate-framework", assembly),
            CoverageLeaseProbeStager.ResolveAssemblyPath("alternate-framework"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("../outside")]
    public void ResolveAssemblyPathRejectsInvalidFrameworkPaths(string framework)
    {
        Assert.Throws<ArgumentException>(() => CoverageLeaseProbeStager.ResolveAssemblyPath(framework));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DeleteAfterExitRemovesAnUnlockedAppHost(bool readOnly)
    {
        var root = Directory.CreateTempSubdirectory("appsurface-probe-delete-");
        var appHost = TestPathUtils.PathUnder(root.FullName, "probe.exe");
        try
        {
            File.WriteAllText(appHost, "fixture");
            if (readOnly) File.SetAttributes(appHost, File.GetAttributes(appHost) | FileAttributes.ReadOnly);

            CoverageLeaseProbeStager.DeleteAfterExit(appHost);

            Assert.False(File.Exists(appHost));
        }
        finally
        {
            if (File.Exists(appHost)) File.SetAttributes(appHost, FileAttributes.Normal);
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
