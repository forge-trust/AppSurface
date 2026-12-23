using Xunit.Abstractions;

namespace ForgeTrust.AppSurface.Aspire.Tests;

/// <summary>Queues the longest independent collections first so both xUnit slots stay busy.</summary>
public sealed class AspireTestCollectionOrderer : ITestCollectionOrderer
{
    /// <summary>Identifies the repository scans that create independent scratch repositories.</summary>
    public const string RepositoryPathPolicyCollectionName = "Repository path policy";

    /// <summary>Identifies the compiler-context fixtures that use isolated builds.</summary>
    public const string PathPolicyCompilerContextCollectionName = "Path policy compiler context";

    /// <summary>Schedules independent long-running collections first, preserving the order of all peers.</summary>
    public IEnumerable<ITestCollection> OrderTestCollections(IEnumerable<ITestCollection> testCollections) =>
        testCollections.OrderBy(collection => Priority(collection.DisplayName));

    private static int Priority(string displayName) => displayName switch
    {
        RepositoryPathPolicyCollectionName => 0,
        PathPolicyCompilerContextCollectionName => 1,
        CandidatePackagingCollection.Name => 2,
        _ => 3,
    };
}
