using System.Xml.Linq;
using ForgeTrust.AppSurface.Evidence.Validation;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Aspire.Tests;

public sealed class SolutionCoverageProducerCollectionTests
{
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
