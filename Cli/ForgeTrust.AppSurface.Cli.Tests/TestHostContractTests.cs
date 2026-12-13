using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Cli.Tests;

public sealed class TestHostContractTests
{
    [Fact]
    public void ShardTraitsMatchTheProjectShardList()
    {
        var project = TestPathUtils.PathUnder(
            TestPathUtils.FindRepoRoot(AppContext.BaseDirectory),
            "Cli",
            "ForgeTrust.AppSurface.Cli.Tests",
            "ForgeTrust.AppSurface.Cli.Tests.csproj");

        Assert.NotEmpty(TestHostContract.ReadDeclaredHosts(project));
        Assert.Empty(TestHostContract.FindProblems(typeof(TestHostContractTests).Assembly, project));
    }
}
