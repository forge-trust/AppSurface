using ForgeTrust.AppSurface.Evidence.Coverage;

namespace ForgeTrust.AppSurface.Cli.Tests;

/// <summary>Keeps coverage workflow tests out of the developer's own coverage artifact store.</summary>
[Collection("CoverageGate process state")]
[Trait("TestHost", "coverage-state")]
public sealed class CoverageArtifactTestHomeTests
{
    [Fact]
    public void TestsThatSelectNoStoreUseThePrivateStoreOfThisProcess()
    {
        using var store = CoverageArtifactStore.OpenReadOnly();
        var userData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        Assert.Equal(CoverageRunOutputLease.NormalizePlatformPath(CoverageArtifactTestHome.StorePath), store.RootPath);
        Assert.False(store.RootPath.StartsWith(Path.Join(userData, "ForgeTrust"), StringComparison.OrdinalIgnoreCase));
    }
}
