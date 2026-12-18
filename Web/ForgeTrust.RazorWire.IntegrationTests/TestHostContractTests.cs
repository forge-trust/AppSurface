namespace ForgeTrust.RazorWire.IntegrationTests;

public sealed class TestHostContractTests
{
    [Fact]
    public void HostTraitsMatchTheProjectHostList()
    {
        var project = TestPathUtils.PathUnder(
            TestPathUtils.FindRepoRoot(AppContext.BaseDirectory),
            "Web",
            "ForgeTrust.RazorWire.IntegrationTests",
            "ForgeTrust.RazorWire.IntegrationTests.csproj");

        Assert.NotEmpty(TestHostContract.ReadDeclaredHosts(project));
        Assert.Empty(TestHostContract.FindProblems(typeof(TestHostContractTests).Assembly, project));
    }

    [Fact]
    public void NoCollectionIsSplitAcrossHosts()
    {
        // Every collection here owns a server and a browser, so none is claimed as process-local.
        Assert.Empty(TestHostContract.FindCollectionProblems(typeof(TestHostContractTests).Assembly, []));
    }
}
