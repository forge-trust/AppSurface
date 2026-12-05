namespace ForgeTrust.AppSurface.Auth.Aspire.Keycloak.Tests;

public sealed class AppSurfaceKeycloakSupervisedOptionsTests
{
    [Fact]
    public void DefaultRunRoot_ResolvesSymlinkedAncestorToItsPhysicalDirectory()
    {
        using var directory = new TempDirectory();
        var physicalRoot = TestPathUtils.PathUnder(directory.Path, "physical");
        var physicalTemp = TestPathUtils.PathUnder(physicalRoot, "nested-temp");
        var symbolicRoot = TestPathUtils.PathUnder(directory.Path, "linked");
        Directory.CreateDirectory(physicalTemp);
        try
        {
            Directory.CreateSymbolicLink(symbolicRoot, physicalRoot);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PlatformNotSupportedException or NotSupportedException)
        {
            return;
        }

        var symbolicTemp = TestPathUtils.PathUnder(symbolicRoot, "nested-temp");

        Assert.Equal(Path.GetFullPath(physicalTemp), AppSurfaceKeycloakSupervisedOptions.ResolvePhysicalDirectory(symbolicTemp));
        Assert.Equal(
            TestPathUtils.PathUnder(physicalTemp, "appsurface-keycloak-runs"),
            AppSurfaceKeycloakSupervisedOptions.GetDefaultRunRoot(symbolicTemp));
    }
}
