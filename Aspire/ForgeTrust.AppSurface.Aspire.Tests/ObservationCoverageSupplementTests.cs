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
    public async Task ComposeAsync_MergesCanonicalRawShardsAndEveryMeasuredSelectorReport()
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
        Assert.Equal(Fixture.Selectors.Length, Directory.EnumerateDirectories(fixture.RetainedSupplement).Count());
        Assert.True(File.Exists(fixture.RetainedFile("None", ObservationCoverageSupplement.ReportFileName)));
        Assert.True(File.Exists(fixture.RetainedFile("None", ObservationCoverageSupplement.ReceiptFileName)));
        Assert.True(File.Exists(fixture.RetainedFile("None", ObservationCoverageSupplement.ResultFileName)));
        Assert.NotNull(fixture.ScratchRoot);
        Assert.False(Directory.Exists(fixture.ScratchRoot));
    }

    [Fact]
    public async Task ComposeAsync_RejectsStaleReceiptBeforeCallingMerge()
    {
        using var fixture = new Fixture(runId: "111");
        var mergeCalled = false;
        await Assert.ThrowsAsync<InvalidDataException>(() => ObservationCoverageSupplement.ComposeAsync(
            fixture.InputDirectory, fixture.RepositoryRoot, fixture.CoverageDirectory, fixture.RawReports,
            fixture.Identity, fixture.RunWith(runId: "222"), fixture.RepositoryRoot, "Linux", "true",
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
    [InlineData("missing")]
    [InlineData("mixed")]
    public async Task ComposeAsync_RejectsMissingOrMixedSelectorInventory(string inventory)
    {
        using var fixture = new Fixture();
        var missing = fixture.SelectorDirectory("N05");
        Directory.Delete(missing, recursive: true);
        if (inventory == "mixed")
            Directory.CreateDirectory(fixture.SelectorDirectory("N99"));

        await fixture.AssertInputRejectedAsync("exactly the 14 current selector directories");
    }

    [Fact]
    public async Task ComposeAsync_RejectsReceiptForTheWrongSelector()
    {
        using var fixture = new Fixture();
        fixture.WriteReceipt("N04", receiptSelector: "N05");

        await fixture.AssertInputRejectedAsync("receipt is stale or does not match");
    }

    [Fact]
    public async Task ComposeAsync_RejectsASelectorWithADifferentSourceCapture()
    {
        using var fixture = new Fixture();
        fixture.RebindCapture("N04", new string('e', 64));

        await fixture.AssertInputRejectedAsync("do not share one source capture");
    }

    [Theory]
    [InlineData("N13")]
    [InlineData("N14")]
    [InlineData("N15")]
    public async Task ComposeAsync_AllowsMissingReportOnlyForMeasuredOwnerDeathSelectors(string selector)
    {
        using var fixture = new Fixture();
        fixture.RemoveReport(selector);
        var output = fixture.ReportGeneratorOutput(linesCovered: 3, branchesCovered: 2);

        await ObservationCoverageSupplement.ComposeAsync(fixture.InputDirectory, fixture.RepositoryRoot,
            fixture.CoverageDirectory, fixture.RawReports, fixture.Identity, fixture.Run, fixture.RepositoryRoot,
            "Linux", "true", fixture.CandidateCli, fixture.MergeCallback(output), CancellationToken.None);

        Assert.False(File.Exists(fixture.RetainedFile(selector, ObservationCoverageSupplement.ReportFileName)));
        Assert.True(File.Exists(fixture.RetainedFile(selector, ObservationCoverageSupplement.ReceiptFileName)));
        Assert.True(File.Exists(fixture.RetainedFile(selector, ObservationCoverageSupplement.ResultFileName)));
    }

    [Fact]
    public async Task ComposeAsync_RejectsMissingReportForSelectorOutsideNoFlushAllowlist()
    {
        using var fixture = new Fixture();
        fixture.RemoveReport("N12", updateReceipt: false);

        await fixture.AssertInputRejectedAsync("Only N13, N14 and N15 may omit a report");
    }

    [Fact]
    public async Task ComposeAsync_RejectsNullReportHashWhenReportIsPresent()
    {
        using var fixture = new Fixture();
        fixture.WriteReceipt("N13", reportSha256: null, reportHashFromFile: false);

        await fixture.AssertInputRejectedAsync("receipt is stale or does not match");
    }

    [Fact]
    public async Task ComposeAsync_RejectsReportHashWhenNoFlushReportIsAbsent()
    {
        using var fixture = new Fixture();
        fixture.RemoveReport("N13", updateReceipt: false);

        await fixture.AssertInputRejectedAsync("receipt is stale or does not match");
    }

    [Fact]
    public async Task ComposeAsync_RejectsAlteredReplayResultBeforeCallingMerge()
    {
        using var fixture = new Fixture();
        await File.AppendAllTextAsync(fixture.InputFile("N04", ObservationCoverageSupplement.ResultFileName), " ");

        await fixture.AssertInputRejectedAsync("replay result does not match its receipt hash");
    }

    [Theory]
    [InlineData("source")]
    [InlineData("source_capture_sha256")]
    [InlineData("selector")]
    [InlineData("exit")]
    [InlineData("skipped")]
    [InlineData("native_acceptance")]
    public async Task ComposeAsync_RejectsReplayResultWithMismatchedMeasurementIdentity(string field)
    {
        using var fixture = new Fixture();
        var resultPath = fixture.InputFile("N04", ObservationCoverageSupplement.ResultFileName);
        var result = JsonNode.Parse(await File.ReadAllBytesAsync(resultPath))!.AsObject();
        object value = field switch
        {
            "source" => new string('f', 40),
            "source_capture_sha256" => new string('f', 64),
            "selector" => "N05",
            "exit" => 1,
            "skipped" => 1,
            _ => true,
        };
        result[field] = JsonSerializer.SerializeToNode(value);
        await File.WriteAllTextAsync(resultPath, result.ToJsonString());
        fixture.WriteReceipt("N04");

        await fixture.AssertInputRejectedAsync("successful selector-bound measurement");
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
        Assert.True(File.Exists(fixture.RetainedFile("None", ObservationCoverageSupplement.ReceiptFileName)));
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
        Assert.True(File.Exists(fixture.RetainedFile("None", ObservationCoverageSupplement.ReportFileName)));
        Assert.NotNull(fixture.ScratchRoot);
        Assert.False(Directory.Exists(fixture.ScratchRoot));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ComposeAsync_RejectsReplayResultChangedDuringMergeAndPreservesOriginalReport(bool mutateRetained)
    {
        using var fixture = new Fixture();
        var originalReport = await File.ReadAllBytesAsync(fixture.PrimaryReport);
        var replayResult = mutateRetained
            ? fixture.RetainedFile("N04", ObservationCoverageSupplement.ResultFileName)
            : fixture.InputFile("N04", ObservationCoverageSupplement.ResultFileName);
        var merge = fixture.MergeCallback(fixture.ReportGeneratorOutput(linesCovered: 3, branchesCovered: 2));

        async Task MutateReplayResultDuringMerge(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
        {
            await merge(arguments, cancellationToken);
            var bytes = await File.ReadAllBytesAsync(replayResult, cancellationToken);
            var changedBytes = new byte[bytes.Length + 1];
            Buffer.BlockCopy(bytes, 0, changedBytes, 0, bytes.Length);
            changedBytes[^1] = (byte)' ';
            await File.WriteAllBytesAsync(replayResult, changedBytes, cancellationToken);
        }

        var exception = await Assert.ThrowsAsync<InvalidDataException>(() => ObservationCoverageSupplement.ComposeAsync(
            fixture.InputDirectory, fixture.RepositoryRoot, fixture.CoverageDirectory, fixture.RawReports,
            fixture.Identity, fixture.Run, fixture.RepositoryRoot, "Linux", "true", fixture.CandidateCli,
            MutateReplayResultDuringMerge, CancellationToken.None));

        Assert.Equal("Observation coverage staging bytes changed during merge.", exception.Message);
        Assert.Equal(originalReport, await File.ReadAllBytesAsync(fixture.PrimaryReport));
        Assert.Equal(originalReport, await File.ReadAllBytesAsync(fixture.OriginalReport));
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
        internal static readonly string[] Selectors = ["None", "N04", "N05", "N06", "N07", "N08", "N09", "N10", "N11", "N12", "N13", "N14", "N15", "N16"];
        private static readonly string SourceCaptureSha256 = new('c', 64);
        private readonly string _parent;
        private readonly string _inputRunId;

        internal Fixture(string runId = RunId)
        {
            _parent = CreatePhysicalTempDirectory();
            _inputRunId = runId;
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
            var reportBytes = Encoding.UTF8.GetBytes(ObservationReport());
            foreach (var selector in Selectors)
            {
                Directory.CreateDirectory(SelectorDirectory(selector));
                File.WriteAllBytes(InputFile(selector, ObservationCoverageSupplement.ReportFileName), reportBytes);
                WriteResult(selector, SourceCaptureSha256);
                WriteReceipt(selector);
            }
            InputReport = InputFile("None", ObservationCoverageSupplement.ReportFileName);
            InputReceipt = InputFile("None", ObservationCoverageSupplement.ReceiptFileName);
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
        internal int MeasuredReportCount => Selectors.Count(selector => File.Exists(InputFile(selector, ObservationCoverageSupplement.ReportFileName)));

        internal IReadOnlyDictionary<string, string?> RunWith(string runId) => new Dictionary<string, string?>
        {
            ["GITHUB_REPOSITORY"] = Repository,
            ["GITHUB_RUN_ID"] = runId,
            ["GITHUB_RUN_ATTEMPT"] = Attempt,
        };

        internal string SelectorDirectory(string selector)
            => TestPathUtils.PathUnder(InputDirectory, "observation-coverage-" + selector + "-" + _inputRunId + "-" + Attempt);

        internal string InputFile(string selector, string fileName)
            => TestPathUtils.PathUnder(SelectorDirectory(selector), fileName);

        internal string RetainedFile(string selector, string fileName)
            => TestPathUtils.PathUnder(RetainedSupplement, selector, fileName);

        internal void RemoveReport(string selector, bool updateReceipt = true)
        {
            File.Delete(InputFile(selector, ObservationCoverageSupplement.ReportFileName));
            if (updateReceipt) WriteReceipt(selector, reportHashFromFile: false);
        }

        internal void RebindCapture(string selector, string sourceCaptureSha256)
        {
            WriteResult(selector, sourceCaptureSha256);
            WriteReceipt(selector, sourceCaptureSha256: sourceCaptureSha256);
        }

        internal void WriteReceipt(string selector, string? receiptSelector = null, string? reportSha256 = null,
            bool reportHashFromFile = true, string? sourceCaptureSha256 = null)
        {
            var resultBytes = File.ReadAllBytes(InputFile(selector, ObservationCoverageSupplement.ResultFileName));
            var reportPath = InputFile(selector, ObservationCoverageSupplement.ReportFileName);
            var selectedReportHash = reportHashFromFile && File.Exists(reportPath)
                ? Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(reportPath)))
                : reportSha256;
            var receipt = new
            {
                schemaVersion = 2,
                selector = receiptSelector ?? selector,
                commit = Commit,
                tree = Tree,
                sdk = ObservationCoverageSupplement.RequiredSdk,
                repository = Repository,
                runId = _inputRunId,
                runAttempt = Attempt,
                sourceCaptureSha256 = sourceCaptureSha256 ?? SourceCaptureSha256,
                replayResultSha256 = Convert.ToHexStringLower(SHA256.HashData(resultBytes)),
                reportSha256 = selectedReportHash,
            };
            File.WriteAllText(InputFile(selector, ObservationCoverageSupplement.ReceiptFileName),
                JsonSerializer.Serialize(receipt), new UTF8Encoding(false));
        }

        private void WriteResult(string selector, string sourceCaptureSha256)
        {
            string[] caseNames = selector == "None" ? ["N01", "N02", "N03"] : [selector];
            var cases = caseNames.Select(name => new
            {
                @case = name,
                passed = true,
                skipped = false,
                procedure_sha256 = new string('d', 64),
                evidence_sha256 = new string('e', 64),
            }).ToArray();
            var result = new
            {
                schema = "issue779-checkpoint1-result-v1",
                source = Commit,
                source_capture_sha256 = sourceCaptureSha256,
                selector,
                build_receipt_sha256 = new string('a', 64),
                plan_sha256 = new string('b', 64),
                exit = 0,
                skipped = 0,
                cases,
                native_acceptance = false,
            };
            File.WriteAllText(InputFile(selector, ObservationCoverageSupplement.ResultFileName),
                JsonSerializer.Serialize(result), new UTF8Encoding(false));
        }

        internal async Task WriteBoundReportAsync(XDocument report)
        {
            var bytes = Encoding.UTF8.GetBytes(report.ToString(SaveOptions.DisableFormatting));
            await File.WriteAllBytesAsync(InputReport, bytes);
            WriteReceipt("None");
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
                Assert.Equal(RawReports.Count + MeasuredReportCount, inputs.Length);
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
