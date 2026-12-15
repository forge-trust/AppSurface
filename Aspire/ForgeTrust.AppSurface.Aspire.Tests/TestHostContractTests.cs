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

    [Fact]
    public void OnlyProcessLocalCollectionsAreSplitAcrossHosts()
    {
        Assert.Empty(TestHostContract.FindCollectionProblems(typeof(TestHostContractTests).Assembly, ProcessLocalCollections));
    }

    // Each name is a claim that the collection guards only state inside one process, so its classes may run in
    // several hosts at once. Check for shared files, ports and other machine-wide resources before adding one.
    private static readonly string[] ProcessLocalCollections =
    [
        // Guards PATH and artifact-home environment variables; every test uses its own temporary directory.
        "Evidence coverage fan-in producer",
        // Guards environment variables and the current directory around in-process validation program runs.
        "Native evidence program",
    ];
}
