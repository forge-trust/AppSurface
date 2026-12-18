namespace ForgeTrust.AppSurface.Auth.Aspire.Keycloak.Tests;

[Collection("auth-aspire-keycloak-apphost-environment")]
public sealed class AppSurfaceKeycloakSupervisedOptionsTests
{
    [Fact]
    public void SnapshotUsesConfiguredRootsWhenTheAmbientTemporaryDirectoryCannotBeResolved()
    {
        if (OperatingSystem.IsWindows())
            return;

        using var directory = new TempDirectory();
        var options = new AppSurfaceKeycloakSupervisedOptions
        {
            LeaseRoot = TestPathUtils.PathUnder(directory.Path, "leases"),
            RunRoot = TestPathUtils.PathUnder(directory.Path, "runs"),
        };
        var unresolvedTemp = TestPathUtils.PathUnder(directory.Path, "symlink-loop");
        Directory.CreateSymbolicLink(unresolvedTemp, unresolvedTemp);
        var previousTemp = Environment.GetEnvironmentVariable("TMPDIR");
        try
        {
            Environment.SetEnvironmentVariable("TMPDIR", unresolvedTemp);
            Assert.ThrowsAny<IOException>(() => AppSurfaceKeycloakSupervisedOptions.GetDefaultRunRoot());

            var snapshot = options.Snapshot();

            Assert.NotSame(options, snapshot);
            Assert.Equal(options.LeaseRoot, snapshot.LeaseRoot);
            Assert.Equal(options.RunRoot, snapshot.RunRoot);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TMPDIR", previousTemp);
        }
    }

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
