namespace ForgeTrust.AppSurface.Auth.Aspire.Keycloak.Tests;

public sealed class AppSurfaceKeycloakSupervisedOptionsTests
{
    [Theory]
    [InlineData(false, "nested-temp")]
    [InlineData(true, "nested-temp")]
    [InlineData(true, "nested/C:temp")]
    public void DefaultRunRoot_ResolvesLinksIncludingInTheTargetAncestors(bool linkToAliasedTarget, string nativeSubdirectory)
    {
        if (OperatingSystem.IsWindows() && nativeSubdirectory.Contains(':'))
            return;

        using var directory = new TempDirectory();
        var physicalRoot = TestPathUtils.PathUnder(directory.Path, "physical");
        var physicalTemp = TestPathUtils.PathUnder(physicalRoot, nativeSubdirectory);
        var symbolicRoot = TestPathUtils.PathUnder(directory.Path, "linked");
        Directory.CreateDirectory(physicalTemp);
        var symbolicTemp = TestPathUtils.PathUnder(symbolicRoot, nativeSubdirectory);
        try
        {
            Directory.CreateSymbolicLink(symbolicRoot, physicalRoot);
            if (linkToAliasedTarget)
            {
                var outerLink = TestPathUtils.PathUnder(directory.Path, "linked-temp");
                Directory.CreateSymbolicLink(outerLink, symbolicTemp);
                symbolicTemp = outerLink;
            }
        }
        catch (Exception exception) when (OperatingSystem.IsWindows()
                                          && exception is (IOException or UnauthorizedAccessException))
        {
            return;
        }

        Assert.Equal(
            AppSurfaceKeycloakSupervisedOptions.GetDefaultRunRoot(physicalTemp),
            AppSurfaceKeycloakSupervisedOptions.GetDefaultRunRoot(symbolicTemp));
    }

    [Fact]
    public void DefaultLeaseRoot_IsContainedUnderLocalApplicationData()
    {
        using var directory = new TempDirectory();

        Assert.Equal(
            TestPathUtils.PathUnder(directory.Path, "AppSurface", "Keycloak", "leases"),
            AppSurfaceKeycloakSupervisedOptions.GetDefaultLeaseRoot(directory.Path));
    }

    [Theory]
    [InlineData("")]
    [InlineData("relative")]
    public void DefaultLeaseRoot_RequiresAnOverrideWithoutAnAbsoluteLocalApplicationDataPath(string localApplicationData)
    {
        Assert.Empty(AppSurfaceKeycloakSupervisedOptions.GetDefaultLeaseRoot(localApplicationData));
    }
}
