using FakeItEasy;
using Xunit.Abstractions;

namespace ForgeTrust.AppSurface.Aspire.Tests;

public sealed class AspireTestCollectionOrdererTests
{
    [Fact]
    public void OrderTestCollections_FrontLoadsTheCoverageHeavyCollectionsAndKeepsEveryCollection()
    {
        var repositoryPathPolicy = CreateCollection(AspireTestCollectionOrderer.RepositoryPathPolicyCollectionName);
        var compilerContext = CreateCollection(AspireTestCollectionOrderer.PathPolicyCompilerContextCollectionName);
        var candidatePackaging = CreateCollection(CandidatePackagingCollection.Name);
        var nativeEvidence = CreateCollection("Native evidence program");
        var aspireApplicationBuilder = CreateCollection("Aspire application builder");
        var collections = new[]
        {
            nativeEvidence,
            candidatePackaging,
            aspireApplicationBuilder,
            compilerContext,
            repositoryPathPolicy,
        };

        var ordered = new AspireTestCollectionOrderer().OrderTestCollections(collections).ToArray();

        Assert.Equal(
            new ITestCollection[]
            {
                repositoryPathPolicy,
                compilerContext,
                candidatePackaging,
                nativeEvidence,
                aspireApplicationBuilder,
            },
            ordered);
    }

    [Fact]
    public void OrderTestCollections_PreservesRunnerOrderForOtherCollections()
    {
        var first = CreateCollection("Other collection");
        var second = CreateCollection("Another collection");
        var orderer = new AspireTestCollectionOrderer();

        var firstOrder = orderer.OrderTestCollections([first, second]).ToArray();
        var secondOrder = orderer.OrderTestCollections([second, first]).ToArray();

        Assert.Equal(new ITestCollection[] { first, second }, firstOrder);
        Assert.Equal(new ITestCollection[] { second, first }, secondOrder);
    }

    private static ITestCollection CreateCollection(string displayName)
    {
        var collection = A.Fake<ITestCollection>();
        A.CallTo(() => collection.DisplayName).Returns(displayName);
        return collection;
    }
}
