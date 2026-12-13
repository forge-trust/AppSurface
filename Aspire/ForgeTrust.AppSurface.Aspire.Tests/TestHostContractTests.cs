using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Aspire.Tests;

public sealed class TestHostContractTests
{
    [Fact]
    public void ShardTraitsMatchTheProjectShardList()
    {
        var project = TestPathUtils.PathUnder(
            TestPathUtils.FindRepoRoot(AppContext.BaseDirectory),
            "Aspire",
            "ForgeTrust.AppSurface.Aspire.Tests",
            "ForgeTrust.AppSurface.Aspire.Tests.csproj");

        Assert.NotEmpty(TestHostContract.ReadDeclaredHosts(project));
        Assert.Empty(TestHostContract.FindProblems(typeof(TestHostContractTests).Assembly, project));
    }
}
