namespace ForgeTrust.RazorWire.IntegrationTests;

public sealed class TestHostContractTests
{
    [Fact]
    public void HostsTraitsAndCollectionsAgreeWithTheProject()
    {
        var project = TestPathUtils.PathUnder(
            TestPathUtils.FindRepoRoot(AppContext.BaseDirectory),
            "Web",
            "ForgeTrust.RazorWire.IntegrationTests",
            "ForgeTrust.RazorWire.IntegrationTests.csproj");

        // Every collection here owns a server and a browser, so none is claimed as process-local.
        Assert.Empty(TestHostContract.FindAllProblems(typeof(TestHostContractTests).Assembly, project, []));
    }
}
