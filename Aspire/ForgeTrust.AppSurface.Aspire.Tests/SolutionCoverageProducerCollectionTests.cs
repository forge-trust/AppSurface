using System.Xml.Linq;
using ForgeTrust.AppSurface.Evidence.Validation;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Aspire.Tests;

public sealed class SolutionCoverageProducerCollectionTests
{
    [Fact]
    public void ObservationMergeStillHasTimeAfterSeventyFiveMinutesOfCollection()
    {
        // A full solution run passed all projects but reached the merge after the old 70-minute cutoff.
        var remaining = SolutionCoverageProducer.ObservationMergeTimeout(TimeSpan.FromMinutes(75));

        Assert.Equal(TimeSpan.FromMinutes(10), remaining);
    }

    [Fact]
    public void ObservationMergeSharesTheOriginalCollectionBudget()
    {
        var limit = SolutionCoverageProducer.CollectionCommandTimeout;
        var mergeLimit = limit - SolutionCoverageProducer.ObservationCompositionReserve;
        Assert.Equal(mergeLimit, SolutionCoverageProducer.ObservationMergeTimeout(TimeSpan.Zero));
        Assert.Equal(TimeSpan.FromSeconds(1), SolutionCoverageProducer.ObservationMergeTimeout(mergeLimit - TimeSpan.FromSeconds(1)));
        Assert.Throws<TimeoutException>(() => SolutionCoverageProducer.ObservationMergeTimeout(mergeLimit));
        Assert.Throws<TimeoutException>(() => SolutionCoverageProducer.ObservationMergeTimeout(limit));
        Assert.Throws<TimeoutException>(() => SolutionCoverageProducer.ObservationMergeTimeout(limit + TimeSpan.FromTicks(1)));
        Assert.Throws<TimeoutException>(() => SolutionCoverageProducer.ObservationMergeTimeout(TimeSpan.FromTicks(-1)));
    }

    [Fact]
    public async Task ObservationCollectionRequiresInstalledCliBeforeReadingIdentityOrCreatingOutput()
    {
        var root = Directory.CreateTempSubdirectory("observation-collection-").FullName;
        try
        {
            var output = TestPathUtils.PathUnder(root, "output");
            var settings = new RepositoryCheckSettings(root, TestPathUtils.PathUnder(root, "dotnet"), output)
            {
                ObservationCoverageDirectory = TestPathUtils.PathUnder(root, "observations")
            };
            var producer = new SolutionCoverageProducer(settings,
                (_, _) => throw new Xunit.Sdk.XunitException("Missing CLI must fail before commands."));
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => producer.CollectAsync(CancellationToken.None));
            Assert.Contains("installed candidate CLI", error.Message, StringComparison.Ordinal);
            Assert.False(Directory.Exists(output));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("missing solution")]
    [InlineData("empty inventory")]
    public async Task CollectAsync_RejectsMissingOrEmptySolutionInventoryBeforeCommands(string defect)
    {
        var temporary = Directory.CreateTempSubdirectory("solution-coverage-inventory-");
        var root = temporary.FullName;
        if (OperatingSystem.IsMacOS() && (root.StartsWith("/var/", StringComparison.Ordinal)
                || root.StartsWith("/tmp/", StringComparison.Ordinal)))
            root = "/private" + root;

        try
        {
            var solution = TestPathUtils.PathUnder(root, "ForgeTrust.AppSurface.slnx");
            if (defect == "empty inventory")
                new XDocument(new XElement("Solution")).Save(solution);
            var dotnet = TestPathUtils.PathUnder(root, "dotnet");
            var output = TestPathUtils.PathUnder(root, "output");
            await File.WriteAllTextAsync(dotnet, "test dotnet host");
            var commandCalls = 0;
            var producer = new SolutionCoverageProducer(new RepositoryCheckSettings(root, dotnet, output), (_, _) =>
            {
                commandCalls++;
                throw new Xunit.Sdk.XunitException("Invalid inventory must fail before running commands.");
            });

            var error = await Assert.ThrowsAsync<ArgumentException>(() => producer.CollectAsync(CancellationToken.None));

            Assert.Contains("requires a solution", error.Message, StringComparison.Ordinal);
            Assert.Equal(0, commandCalls);
            Assert.False(Directory.Exists(output));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
