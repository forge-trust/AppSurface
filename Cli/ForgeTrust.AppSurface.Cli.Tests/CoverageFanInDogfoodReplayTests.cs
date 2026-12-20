extern alias DogfoodAssembly;

using System.Text.Json;
using System.Xml.Linq;
using ForgeTrust.AppSurface.Testing;
using CoverageDogfood = DogfoodAssembly::CoverageDogfood;
using DogfoodInventory = DogfoodAssembly::ForgeTrust.AppSurface.Coverage.NativeInventory.NativeCoverageProducerInventory;

namespace ForgeTrust.AppSurface.Cli.Tests;

[Collection(ProgramEntryPointCollection.Name)]
public sealed class CoverageFanInDogfoodReplayTests
{
    [Fact]
    public async Task NativeReplayRetainsTheActualRequestWhenTheInstalledCommandFails()
    {
        if (OperatingSystem.IsWindows()) return;
        using var fixture = TestDirectory.Create();
        var repository = fixture.CreateDirectory("source");
        var producer = Assert.Single(DogfoodInventory.Create(false), producer => producer.Id == "darwin");
        var solution = new XElement("Solution", producer.TestProjects.Select(project =>
            new XElement("Project", new XAttribute("Path", project))));
        solution.Save(TestPathUtils.PathUnder(repository, "ForgeTrust.AppSurface.slnx"));
        await EvidenceGitTestRunner.RunAsync(repository, "init", "--quiet");
        await EvidenceGitTestRunner.RunAsync(repository, "add", "ForgeTrust.AppSurface.slnx");
        await EvidenceGitTestRunner.RunAsync(
            repository, "-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid",
            "-c", "commit.gpgsign=false", "-c", "core.hooksPath=" + fixture.CreateDirectory("empty-hooks"),
            "commit", "--quiet", "-m", "Fixture solution");
        var reports = producer.TestProjects.Select((project, number) => (project, number))
            .ToDictionary(entry => entry.project,
                entry => fixture.WriteFile($"reports/{entry.number}.xml", "<coverage/>"), StringComparer.Ordinal);
        var index = fixture.WriteFile("index.json", JsonSerializer.Serialize(reports));
        var timings = fixture.WriteFile("timings.json", "{}");
        var output = TestPathUtils.PathUnder(fixture.Path, "output");

        var original = System.Console.Error;
        using var diagnostics = new StringWriter();
        try
        {
            System.Console.SetError(diagnostics);
            // The real shell exits unsuccessfully for the installed CLI's command arguments.
            Assert.Equal(1, await CoverageDogfood.RunAsync(
            [
                "--operation", "native", "--repository", repository, "--cli", "/bin/sh",
                "--output", output, "--configuration", "Release", "--native-platform", "Darwin",
                "--raw-index", index, "--timings", timings, "--run-scope", "fixture",
                "--run-id", "real-command-failure", "--attempt", "1"
            ]));
        }
        finally
        {
            System.Console.SetError(original);
        }

        Assert.Contains("ASCOV311 Dogfood failed at command-native", diagnostics.ToString(), StringComparison.Ordinal);
        using var request = JsonDocument.Parse(File.ReadAllBytes(TestPathUtils.PathUnder(output, "native-request.json")));
        Assert.Equal("capture", request.RootElement.GetProperty("operation").GetString());
        Assert.Equal("darwin", request.RootElement.GetProperty("request").GetProperty("producerId").GetString());
        Assert.False(File.Exists(TestPathUtils.PathUnder(output, "native-result.json")));
    }
}
