using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using ForgeTrust.AppSurface.Evidence.Validation;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Aspire.Tests;

public sealed class ObservationCoverageSupplementTests
{
    [Fact]
    public async Task ComposeAsync_MergesExactlyTheCanonicalRawShardsAndPromotesNonRegressingReport()
    {
        using var fixture = new Fixture();
        var baseline = await File.ReadAllBytesAsync(fixture.PrimaryReport);
        var timings = await File.ReadAllBytesAsync(fixture.Timings);
        var output = fixture.ReportGeneratorOutput(linesCovered: 3, branchesCovered: 2, includeKnownDoctype: true);
        await ObservationCoverageSupplement.ComposeAsync(fixture.InputDirectory, fixture.RepositoryRoot,
            fixture.CoverageDirectory, fixture.RawReports, fixture.Identity, fixture.Run, fixture.RepositoryRoot,
            "Linux", "true", fixture.CandidateCli, fixture.MergeCallback(output), CancellationToken.None);

        Assert.Equal(baseline, await File.ReadAllBytesAsync(fixture.OriginalReport));
        Assert.Equal(timings, await File.ReadAllBytesAsync(fixture.Timings));
        Assert.Equal(Encoding.UTF8.GetBytes(output.Replace(
                "<!DOCTYPE coverage SYSTEM \"http://cobertura.sourceforge.net/xml/coverage-04.dtd\">", "", StringComparison.Ordinal)),
            await File.ReadAllBytesAsync(fixture.PrimaryReport));
        Assert.True(File.Exists(fixture.OriginalReport));
        Assert.True(File.Exists(TestPathUtils.PathUnder(fixture.RetainedSupplement, ObservationCoverageSupplement.ReportFileName)));
        Assert.True(File.Exists(TestPathUtils.PathUnder(fixture.RetainedSupplement, ObservationCoverageSupplement.ReceiptFileName)));
        Assert.NotNull(fixture.ScratchRoot);
        Assert.False(Directory.Exists(fixture.ScratchRoot));
    }

    [Fact]
    public async Task ComposeAsync_RejectsStaleReceiptBeforeCallingMerge()
    {
        using var fixture = new Fixture(runId: "stale-run");
        var mergeCalled = false;
        await Assert.ThrowsAsync<InvalidDataException>(() => ObservationCoverageSupplement.ComposeAsync(
            fixture.InputDirectory, fixture.RepositoryRoot, fixture.CoverageDirectory, fixture.RawReports,
            fixture.Identity, fixture.RunWith(runId: "current-run"), fixture.RepositoryRoot, "Linux", "true",
            fixture.CandidateCli, (_, _) => { mergeCalled = true; return Task.CompletedTask; }, CancellationToken.None));

        Assert.False(mergeCalled);
        Assert.Equal(fixture.BaselineReport, await File.ReadAllTextAsync(fixture.PrimaryReport));
    }

    [Fact]
    public async Task ComposeAsync_RejectsAlteredSupplementBytesBeforeCallingMerge()
    {
        using var fixture = new Fixture();
        await File.AppendAllTextAsync(fixture.InputReport, " ");
        var mergeCalled = false;

        await Assert.ThrowsAsync<InvalidDataException>(() => ObservationCoverageSupplement.ComposeAsync(
            fixture.InputDirectory, fixture.RepositoryRoot, fixture.CoverageDirectory, fixture.RawReports,
            fixture.Identity, fixture.Run, fixture.RepositoryRoot, "Linux", "true", fixture.CandidateCli,
            (_, _) => { mergeCalled = true; return Task.CompletedTask; }, CancellationToken.None));

        Assert.False(mergeCalled);
        Assert.Equal(fixture.BaselineReport, await File.ReadAllTextAsync(fixture.PrimaryReport));
    }

    [Theory]
    [InlineData("commit")]
    [InlineData("tree")]
    [InlineData("sdk")]
    [InlineData("repository")]
    [InlineData("runAttempt")]
    public async Task ComposeAsync_RejectsMismatchedReceiptIdentity(string field)
    {
        using var fixture = new Fixture();
        var receipt = JsonNode.Parse(File.ReadAllBytes(fixture.InputReceipt))!.AsObject();
        receipt[field] = "unexpected";
        await File.WriteAllTextAsync(fixture.InputReceipt, receipt.ToJsonString());

        await fixture.AssertInputRejectedAsync("stale or does not match");
    }

    [Theory]
    [InlineData("unrecognized module", "single Supervision module")]
    [InlineData("class outside the package inventory", "no class observations")]
    [InlineData("method-only hits", "no observed source lines")]
    [InlineData("zero hits", "no observed source lines")]
    public async Task ComposeAsync_RequiresUsableClassObservations(string invalidReport, string diagnostic)
    {
        using var fixture = new Fixture();
        var report = XDocument.Load(fixture.InputReport);
        var root = report.Root!;
        var package = root.Descendants("package").Single();
        var coverageClass = package.Descendants("class").Single();
        var classLine = coverageClass.Element("lines")!.Element("line")!;
        switch (invalidReport)
        {
            case "unrecognized module":
                package.SetAttributeValue("name", "Other.Module");
                break;
            case "class outside the package inventory":
                coverageClass.Remove();
                root.Add(new XElement("unrecognized", coverageClass));
                break;
            case "method-only hits":
                coverageClass.Element("methods")!.Add(new XElement("method", new XElement("lines", new XElement(classLine))));
                classLine.SetAttributeValue("hits", 0);
                break;
            case "zero hits":
                classLine.SetAttributeValue("hits", 0);
                break;
        }
        await fixture.WriteBoundReportAsync(report);

        await fixture.AssertInputRejectedAsync(diagnostic);
    }

    [Theory]
    [InlineData(3, 2)]
    [InlineData(1, 1)]
    public async Task ComposeAsync_RejectsDenominatorDriftOrCoveredCountRegression(int linesValid, int branchesValid)
    {
        using var fixture = new Fixture();
        var output = fixture.ReportGeneratorOutput(linesCovered: 1, branchesCovered: 1,
            linesValid: linesValid, branchesValid: branchesValid);

        await Assert.ThrowsAsync<InvalidDataException>(() => ObservationCoverageSupplement.ComposeAsync(
            fixture.InputDirectory, fixture.RepositoryRoot, fixture.CoverageDirectory, fixture.RawReports,
            fixture.Identity, fixture.Run, fixture.RepositoryRoot, "Linux", "true", fixture.CandidateCli,
            fixture.MergeCallback(output), CancellationToken.None));

        Assert.Equal(fixture.BaselineReport, await File.ReadAllTextAsync(fixture.PrimaryReport));
        Assert.True(File.Exists(fixture.OriginalReport));
        Assert.True(File.Exists(TestPathUtils.PathUnder(fixture.RetainedSupplement, ObservationCoverageSupplement.ReceiptFileName)));
    }

    [Fact]
    public async Task ComposeAsync_PreservesPrimaryWhenCandidateMergeFails()
    {
        using var fixture = new Fixture();
        var baselineHash = SHA256.HashData(await File.ReadAllBytesAsync(fixture.PrimaryReport));

        await Assert.ThrowsAsync<InvalidOperationException>(() => ObservationCoverageSupplement.ComposeAsync(
            fixture.InputDirectory, fixture.RepositoryRoot, fixture.CoverageDirectory, fixture.RawReports,
            fixture.Identity, fixture.Run, fixture.RepositoryRoot, "Linux", "true", fixture.CandidateCli,
            fixture.MergeCallback(report: "", fail: true), CancellationToken.None));

        Assert.Equal(baselineHash, SHA256.HashData(await File.ReadAllBytesAsync(fixture.PrimaryReport)));
        Assert.True(File.Exists(fixture.OriginalReport));
        Assert.True(File.Exists(TestPathUtils.PathUnder(fixture.RetainedSupplement, ObservationCoverageSupplement.ReportFileName)));
        Assert.NotNull(fixture.ScratchRoot);
        Assert.False(Directory.Exists(fixture.ScratchRoot));
    }

    private sealed class Fixture : IDisposable
    {
        private static readonly string Commit = new('a', 40);
        private static readonly string Tree = new('b', 40);
        private const string Repository = "forge-trust/AppSurface";
        private const string RunId = "123456789";
        private const string Attempt = "2";
        private readonly string _parent;

        internal Fixture(string runId = RunId)
        {
            _parent = CreatePhysicalTempDirectory();
            RepositoryRoot = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
            var supervision = TestPathUtils.PathUnder(RepositoryRoot, "Evidence", "ForgeTrust.AppSurface.Evidence.Supervision");
            SourceFile = Directory.EnumerateFiles(supervision, "*.cs", SearchOption.AllDirectories).First();
            SourceRelativePath = Path.GetRelativePath(RepositoryRoot, SourceFile).Replace('\\', '/');
            Root = _parent;
            CoverageDirectory = TestPathUtils.PathUnder(_parent, "coverage");
            ProjectRoot = TestPathUtils.PathUnder(CoverageDirectory, "projects");
            InputDirectory = TestPathUtils.PathUnder(_parent, "observation-input");
            RetainedSupplement = TestPathUtils.PathUnder(CoverageDirectory, "observation-coverage-supplement");
            PrimaryReport = TestPathUtils.PathUnder(CoverageDirectory, ObservationCoverageSupplement.ReportFileName);
            OriginalReport = TestPathUtils.PathUnder(CoverageDirectory, "coverage-original.cobertura.xml");
            Timings = TestPathUtils.PathUnder(CoverageDirectory, "timings.json");
            InputReport = TestPathUtils.PathUnder(InputDirectory, ObservationCoverageSupplement.ReportFileName);
            CandidateCli = TestPathUtils.PathUnder(_parent, "appsurface");
            Identity = new SolutionCoverageIdentity(Commit, Tree, ObservationCoverageSupplement.RequiredSdk);
            Run = RunWith(runId);

            Directory.CreateDirectory(ProjectRoot);
            Directory.CreateDirectory(InputDirectory);
            BaselineReport = AggregateReport(linesCovered: 2, branchesCovered: 1);
            File.WriteAllText(PrimaryReport, BaselineReport, new UTF8Encoding(false));
            File.WriteAllText(Timings, "collector timings remain unchanged", new UTF8Encoding(false));
            File.WriteAllText(CandidateCli, "candidate cli fixture", new UTF8Encoding(false));
            RawReports = Enumerable.Range(0, 62).Select(index =>
            {
                var slug = "Project" + index.ToString("D2", System.Globalization.CultureInfo.InvariantCulture) + "-abc12345";
                var directory = TestPathUtils.PathUnder(ProjectRoot, slug);
                Directory.CreateDirectory(directory);
                var path = TestPathUtils.PathUnder(directory, ObservationCoverageSupplement.ReportFileName);
                File.WriteAllText(path, BaselineReport, new UTF8Encoding(false));
                return path;
            }).Order(StringComparer.Ordinal).ToArray();
            InputReceipt = TestPathUtils.PathUnder(InputDirectory, ObservationCoverageSupplement.ReceiptFileName);
            var reportBytes = Encoding.UTF8.GetBytes(ObservationReport());
            File.WriteAllBytes(InputReport, reportBytes);
            File.WriteAllText(InputReceipt,
                JsonSerializer.Serialize(new
                {
                    schemaVersion = 1,
                    commit = Commit,
                    tree = Tree,
                    sdk = ObservationCoverageSupplement.RequiredSdk,
                    repository = Repository,
                    runId,
                    runAttempt = Attempt,
                    reportSha256 = Convert.ToHexStringLower(SHA256.HashData(reportBytes)),
                }), new UTF8Encoding(false));
        }

        internal string Root { get; }
        internal string RepositoryRoot { get; }
        internal string CoverageDirectory { get; }
        internal string ProjectRoot { get; }
        internal string InputDirectory { get; }
        internal string RetainedSupplement { get; }
        internal string PrimaryReport { get; }
        internal string OriginalReport { get; }
        internal string Timings { get; }
        internal string InputReport { get; }
        internal string InputReceipt { get; }
        internal string CandidateCli { get; }
        internal string SourceFile { get; }
        internal string SourceRelativePath { get; }
        internal string BaselineReport { get; }
        internal IReadOnlyList<string> RawReports { get; }
        internal SolutionCoverageIdentity Identity { get; }
        internal IReadOnlyDictionary<string, string?> Run { get; }
        internal string? ScratchRoot { get; private set; }

        internal IReadOnlyDictionary<string, string?> RunWith(string runId) => new Dictionary<string, string?>
        {
            ["GITHUB_REPOSITORY"] = Repository,
            ["GITHUB_RUN_ID"] = runId,
            ["GITHUB_RUN_ATTEMPT"] = Attempt,
        };

        internal async Task WriteBoundReportAsync(XDocument report)
        {
            var bytes = Encoding.UTF8.GetBytes(report.ToString(SaveOptions.DisableFormatting));
            await File.WriteAllBytesAsync(InputReport, bytes);
            var receipt = JsonNode.Parse(await File.ReadAllBytesAsync(InputReceipt))!.AsObject();
            receipt["reportSha256"] = Convert.ToHexStringLower(SHA256.HashData(bytes));
            await File.WriteAllTextAsync(InputReceipt, receipt.ToJsonString());
        }

        internal async Task AssertInputRejectedAsync(string diagnostic)
        {
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => ObservationCoverageSupplement.ComposeAsync(
                InputDirectory, RepositoryRoot, CoverageDirectory, RawReports, Identity, Run, RepositoryRoot,
                "Linux", "true", CandidateCli, (_, _) => throw new Xunit.Sdk.XunitException("Invalid input must not start merge."),
                CancellationToken.None));

            Assert.Contains(diagnostic, error.Message, StringComparison.Ordinal);
            Assert.Equal(BaselineReport, await File.ReadAllTextAsync(PrimaryReport));
            Assert.False(Directory.Exists(RetainedSupplement));
        }

        internal Func<IReadOnlyList<string>, CancellationToken, Task> MergeCallback(string report, bool fail = false)
            => async (arguments, cancellationToken) =>
            {
                var argumentArray = arguments.ToArray();
                Assert.Equal(new[] { "coverage", "merge" }, argumentArray.Take(2));
                var source = argumentArray[Array.IndexOf(argumentArray, "--source") + 1];
                var output = argumentArray[Array.IndexOf(argumentArray, "--output") + 1];
                ScratchRoot = Path.GetDirectoryName(source);
                Assert.NotEqual(ProjectRoot, source);
                Assert.NotEqual(CoverageDirectory, source);
                var inputs = Directory.EnumerateFiles(source, ObservationCoverageSupplement.ReportFileName, SearchOption.AllDirectories).ToArray();
                Assert.Equal(RawReports.Count + 1, inputs.Length);
                Assert.DoesNotContain(PrimaryReport, inputs, StringComparer.Ordinal);
                Assert.DoesNotContain(OriginalReport, inputs, StringComparer.Ordinal);
                if (fail) throw new InvalidOperationException("candidate merge failed");
                Directory.CreateDirectory(output);
                await File.WriteAllTextAsync(TestPathUtils.PathUnder(output, ObservationCoverageSupplement.ReportFileName), report,
                    cancellationToken).ConfigureAwait(false);
            };

        internal string ReportGeneratorOutput(int linesCovered, int branchesCovered, int linesValid = 3, int branchesValid = 2,
            bool includeKnownDoctype = false)
        {
            var report = AggregateReport(linesCovered, branchesCovered, linesValid, branchesValid);
            return includeKnownDoctype
                ? "<!DOCTYPE coverage SYSTEM \"http://cobertura.sourceforge.net/xml/coverage-04.dtd\">\n" + report
                : report;
        }

        private string AggregateReport(int linesCovered, int branchesCovered, int linesValid = 3, int branchesValid = 2)
        {
            return $"<coverage lines-covered=\"{linesCovered}\" lines-valid=\"{linesValid}\" branches-covered=\"{branchesCovered}\" branches-valid=\"{branchesValid}\" line-rate=\"0\" branch-rate=\"0\" version=\"1\" timestamp=\"1\"><sources><source>{System.Security.SecurityElement.Escape(RepositoryRoot)}</source></sources><packages><package name=\"ForgeTrust.AppSurface.Evidence.Supervision\"><classes><class name=\"Observation.Worker\" filename=\"{System.Security.SecurityElement.Escape(SourceRelativePath)}\"><methods/><lines><line number=\"1\" hits=\"1\" branch=\"true\" condition-coverage=\"50% (1/2)\"/><line number=\"2\" hits=\"{(linesCovered >= 3 ? 1 : 0)}\"/><line number=\"3\" hits=\"1\"/></lines></class></classes></package></packages></coverage>";
        }

        private string ObservationReport()
        {
            var supervision = TestPathUtils.PathUnder(RepositoryRoot, "Evidence", "ForgeTrust.AppSurface.Evidence.Supervision");
            return $"<coverage lines-covered=\"1\" lines-valid=\"1\" branches-covered=\"0\" branches-valid=\"0\"><sources><source>{System.Security.SecurityElement.Escape(supervision)}</source></sources><packages><package name=\"ForgeTrust.AppSurface.Evidence.Supervision\"><classes><class name=\"Observation.Worker\" filename=\"{System.Security.SecurityElement.Escape(Path.GetFileName(SourceFile))}\"><methods/><lines><line number=\"1\" hits=\"1\"/></lines></class></classes></package></packages></coverage>";
        }

        private static string CreatePhysicalTempDirectory()
        {
            var root = Path.GetFullPath(Path.GetTempPath());
            if (OperatingSystem.IsMacOS() && root.StartsWith("/var/", StringComparison.Ordinal)) root = "/private" + root;
            var path = TestPathUtils.PathUnder(root, "observation-coverage-supplement-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            return path;
        }

        public void Dispose()
        {
            if (Directory.Exists(_parent)) Directory.Delete(_parent, recursive: true);
        }
    }
}
