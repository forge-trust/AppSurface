using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Aspire.Tests;

public sealed class TestHostContractTests
{
    [Fact]
    public void HostsTraitsAndCollectionsAgreeWithTheProject()
    {
        var project = TestPathUtils.PathUnder(
            TestPathUtils.FindRepoRoot(AppContext.BaseDirectory),
            "Aspire",
            "ForgeTrust.AppSurface.Aspire.Tests",
            "ForgeTrust.AppSurface.Aspire.Tests.csproj");

        Assert.Empty(TestHostContract.FindAllProblems(typeof(TestHostContractTests).Assembly, project, ProcessLocalCollections));
    }

    // Each name is a claim that the collection guards only state inside one process, so its classes may run in
    // several hosts at once. Check for shared files, ports and other machine-wide resources before adding one.
    private static readonly string[] ProcessLocalCollections =
    [
        // The orderer prioritizes this collection inside each host. Each scan owns a private Git
        // repository and SDK scratch tree, so the hosts share no fixture files or ports.
        AspireTestCollectionOrderer.RepositoryPathPolicyCollectionName,
        // Guards PATH and artifact-home environment variables; every test uses its own temporary directory.
        "Evidence coverage fan-in producer",
        // Guards environment variables and the current directory around in-process validation program runs.
        "Native evidence program",
    ];
}
