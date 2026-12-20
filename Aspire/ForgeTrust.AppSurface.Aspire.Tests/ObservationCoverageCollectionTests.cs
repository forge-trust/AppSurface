using System.Text.Json;
using System.Xml.Linq;
using ForgeTrust.AppSurface.Evidence.Aspire;
using ForgeTrust.AppSurface.Evidence.Validation;
using ForgeTrust.AppSurface.Testing;
using Fixture = ForgeTrust.AppSurface.Aspire.Tests.ObservationCoverageFixture;

namespace ForgeTrust.AppSurface.Aspire.Tests;

[Collection("Native evidence program")]
public sealed class ObservationCoverageCollectionTests
{
    private const string ProbeTestProject = "tests/Probe.Tests/Probe.Tests.csproj";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CollectAsync_RejectsInvalidReplayBeforeCreatingOutputOrCollecting(bool overlap)
    {
        using var fixture = new Fixture(syntheticRepositoryRoot: true);
        new XDocument(new XElement("Solution", new XElement("Project", new XAttribute("Path", ProbeTestProject))))
            .Save(TestPathUtils.PathUnder(fixture.RepositoryRoot, "ForgeTrust.AppSurface.slnx"));
        var output = TestPathUtils.PathUnder(overlap ? fixture.InputDirectory : fixture.Root, "new-collection");
        var dotnet = TestPathUtils.PathUnder(fixture.Root, "dotnet");
        await File.WriteAllTextAsync(dotnet, "test dotnet host");
        if (!overlap) Directory.Delete(fixture.SelectorDirectory(), recursive: true);
        var producer = new SolutionCoverageProducer(new RepositoryCheckSettings(
            fixture.RepositoryRoot, dotnet, output, CoverageCliPath: fixture.CandidateCli)
        {
            ObservationCoverageDirectory = fixture.InputDirectory,
        }, (request, _) =>
        {
            if (request.Arguments.Contains("--solution", StringComparer.Ordinal))
                throw new Xunit.Sdk.XunitException("Invalid replay must fail before collection.");
            if (request.Arguments.SequenceEqual(["--version"]))
                return Task.FromResult(new EvidenceCommandResult(0, fixture.Identity.Sdk, string.Empty, 1));
            if (request.Arguments.Contains("status", StringComparer.Ordinal))
                return Task.FromResult(new EvidenceCommandResult(0, string.Empty, string.Empty, 1));
            var value = request.Arguments.Last() == "HEAD^{tree}" ? fixture.Identity.Tree : fixture.Identity.Commit;
            return Task.FromResult(new EvidenceCommandResult(0, value, string.Empty, 1));
        });

        await WithWorkflowAsync(async () =>
        {
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => producer.CollectAsync(CancellationToken.None));
            Assert.Contains(overlap ? "must be disjoint" : "exactly the None selector directory", error.Message,
                StringComparison.Ordinal);
            Assert.False(Directory.Exists(output));
        }, fixture.RepositoryRoot, fixture.Run);
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(false, null)]
    [InlineData(false, 1)]
    public async Task CollectAsync_BindsCurrentReplayToSelectedCollectionOnlyForUnchangedSource(
        bool sourceChanged, int? evidenceAttempt)
    {
        using var fixture = new Fixture(syntheticRepositoryRoot: true);
        new XDocument(new XElement("Solution", new XElement("Project",
            new XAttribute("Path", ProbeTestProject))))
            .Save(TestPathUtils.PathUnder(fixture.RepositoryRoot, "ForgeTrust.AppSurface.slnx"));
        var output = TestPathUtils.PathUnder(fixture.Root, "producer-collection");
        var dotnet = TestPathUtils.PathUnder(fixture.Root, "dotnet");
        var coverage = TestPathUtils.PathUnder(output, "coverage");
        await File.WriteAllTextAsync(dotnet, "test dotnet host");
        var commands = new List<EvidenceCommandRequest>();
        var statusChecks = 0;
        var producer = new SolutionCoverageProducer(new RepositoryCheckSettings(
            fixture.RepositoryRoot, dotnet, output, CoverageCliPath: fixture.CandidateCli)
        {
            ObservationCoverageDirectory = fixture.InputDirectory,
            EvidenceAttempt = evidenceAttempt,
        }, async (request, cancellationToken) =>
        {
            commands.Add(request);
            if (request.FileName == "git")
            {
                if (request.Arguments.Contains("status", StringComparer.Ordinal))
                {
                    statusChecks++;
                    return new EvidenceCommandResult(0,
                        sourceChanged && statusChecks > 1 ? " M src/Changed.cs\n" : string.Empty, string.Empty, 1);
                }

                return request.Arguments.Last() == "HEAD^{tree}"
                    ? new EvidenceCommandResult(0, fixture.Identity.Tree, string.Empty, 1)
                    : new EvidenceCommandResult(0, fixture.Identity.Commit, string.Empty, 1);
            }

            if (request.Arguments.SequenceEqual(["--version"]))
                return new EvidenceCommandResult(0, fixture.Identity.Sdk, string.Empty, 1);

            if (request.Arguments.Contains("--solution", StringComparer.Ordinal))
            {
                await WriteCollectedCoverageAsync(fixture, ValueAfter(request.Arguments, "--output"));
                return new EvidenceCommandResult(0, string.Empty, string.Empty, 1);
            }

            if (request.Arguments.Count >= 2 && request.Arguments[0] == "coverage" && request.Arguments[1] == "merge")
            {
                var mergeOutput = ValueAfter(request.Arguments, "--output");
                Directory.CreateDirectory(mergeOutput);
                await File.WriteAllTextAsync(TestPathUtils.PathUnder(mergeOutput, ObservationCoverageSupplement.ReportFileName),
                    fixture.ReportGeneratorOutput(), cancellationToken);
                return new EvidenceCommandResult(0, string.Empty, string.Empty, 1);
            }

            throw new Xunit.Sdk.XunitException("The collection used an unexpected command.");
        });

        await WithWorkflowAsync(async () =>
        {
            if (sourceChanged)
            {
                var error = await Assert.ThrowsAsync<InvalidDataException>(() => producer.CollectAsync(CancellationToken.None));
                Assert.Equal("CI coverage requires the unchanged checked-out commit.", error.Message);
                Assert.False(File.Exists(TestPathUtils.PathUnder(coverage, "collection-receipt.json")));
            }
            else
            {
                await producer.CollectAsync(CancellationToken.None);
                var imported = TestPathUtils.PathUnder(fixture.Root, "imported");
                var selected = new SolutionCoverageRun(
                    fixture.Run["GITHUB_REPOSITORY"]!,
                    fixture.Run["GITHUB_RUN_ID"]!,
                    evidenceAttempt?.ToString(System.Globalization.CultureInfo.InvariantCulture)
                        ?? fixture.Run["GITHUB_RUN_ATTEMPT"]!);
                await SolutionCoverageHandoff.ImportAsync(output, imported, fixture.Identity, selected, CancellationToken.None);
                var replayPath = TestPathUtils.PathUnder(imported, "observation-coverage-supplement", "None",
                    ObservationCoverageSupplement.ReceiptFileName);
                using var replay = JsonDocument.Parse(await File.ReadAllBytesAsync(replayPath));
                Assert.Equal("2", replay.RootElement.GetProperty("runAttempt").GetString());
            }

            Assert.Equal(2, statusChecks);
            var merge = Assert.Single(commands, command => command.Arguments.Count >= 2
                && command.Arguments[0] == "coverage" && command.Arguments[1] == "merge");
            Assert.Equal(fixture.CandidateCli, merge.FileName);
            Assert.Equal(fixture.BaselineReport,
                await File.ReadAllTextAsync(TestPathUtils.PathUnder(coverage, "coverage-original.cobertura.xml")));
            Assert.Equal(fixture.ReportGeneratorOutput(),
                await File.ReadAllTextAsync(TestPathUtils.PathUnder(coverage, ObservationCoverageSupplement.ReportFileName)));
            Assert.True(File.Exists(TestPathUtils.PathUnder(coverage, "observation-coverage-merge.log")));
        }, fixture.RepositoryRoot, fixture.Run);
    }

    private static async Task WithWorkflowAsync(Func<Task> action, string workspace,
        IReadOnlyDictionary<string, string?> run)
    {
        var values = new Dictionary<string, string?>(run, StringComparer.Ordinal)
        {
            ["GITHUB_WORKSPACE"] = workspace,
            ["RUNNER_OS"] = "Linux",
            ["GITHUB_ACTIONS"] = "true",
        };
        var original = values.Keys.ToDictionary(key => key, Environment.GetEnvironmentVariable, StringComparer.Ordinal);
        try
        {
            foreach (var (key, value) in values) Environment.SetEnvironmentVariable(key, value);
            await action();
        }
        finally
        {
            foreach (var (key, value) in original) Environment.SetEnvironmentVariable(key, value);
        }
    }

    private static async Task WriteCollectedCoverageAsync(Fixture fixture, string coverage)
    {
        const string slug = "probe_tests.v1-coverage";
        var report = TestPathUtils.PathUnder(coverage, "projects", slug, ObservationCoverageSupplement.ReportFileName);
        Directory.CreateDirectory(Path.GetDirectoryName(report)!);
        await File.WriteAllTextAsync(report, fixture.BaselineReport);

        await File.WriteAllTextAsync(TestPathUtils.PathUnder(coverage, "timings.json"), JsonSerializer.Serialize(new
        {
            configuration = "Release",
            coverageDriver = "collector",
            merge = new { exitCode = 0 },
            artifacts = new { coverageFiles = 1 },
            projects = new[]
            {
                new
                {
                    project = ProbeTestProject,
                    executionStatus = "completed",
                    exitCode = 0,
                    coverageArtifactStatus = "produced",
                    slug,
                    coverageFile = $"projects/{slug}/{ObservationCoverageSupplement.ReportFileName}",
                },
            },
        }));
        await File.WriteAllTextAsync(TestPathUtils.PathUnder(coverage, ObservationCoverageSupplement.ReportFileName), fixture.BaselineReport);
    }

    private static string ValueAfter(IReadOnlyList<string> arguments, string option)
        => arguments[Array.IndexOf(arguments.ToArray(), option) + 1];

}
