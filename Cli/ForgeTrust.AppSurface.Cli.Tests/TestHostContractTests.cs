using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Cli.Tests;

public sealed class TestHostContractTests
{
    [Fact]
    public void HostsTraitsAndCollectionsAgreeWithTheProject()
    {
        var project = TestPathUtils.PathUnder(
            TestPathUtils.FindRepoRoot(AppContext.BaseDirectory),
            "Cli",
            "ForgeTrust.AppSurface.Cli.Tests",
            "ForgeTrust.AppSurface.Cli.Tests.csproj");

        Assert.Empty(TestHostContract.FindAllProblems(typeof(TestHostContractTests).Assembly, project, ProcessLocalCollections));
    }

    // Each name is a claim that the collection guards only state inside one process, so its classes may run in
    // several hosts at once. Check for shared files, ports and other machine-wide resources before adding one.
    private static readonly string[] ProcessLocalCollections =
    [
        // Guards CoverageGate's static seams, environment variables and the current directory.
        "CoverageGate process state",
    ];
}
