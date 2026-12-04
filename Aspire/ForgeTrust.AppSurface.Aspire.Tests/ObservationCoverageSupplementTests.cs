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
    private const string ReportGeneratorDoctype = "<!DOCTYPE coverage SYSTEM \"http://cobertura.sourceforge.net/xml/coverage-04.dtd\">";

    [Fact]
    public async Task ComposeAsync_MergesCanonicalRawShardsAndEveryMeasuredSelectorReport()
    {
        using var fixture = new Fixture();
        var baseline = Encoding.UTF8.GetBytes(ReportGeneratorDoctype + "\n" + fixture.BaselineReport);
        await File.WriteAllBytesAsync(fixture.PrimaryReport, baseline);
        var timings = await File.ReadAllBytesAsync(fixture.Timings);
        var output = fixture.ReportGeneratorOutput(includeKnownDoctype: true);
        await fixture.ComposeAsync(fixture.MergeCallback(output));

        Assert.Equal(baseline, await File.ReadAllBytesAsync(fixture.OriginalReport));
        Assert.Equal(timings, await File.ReadAllBytesAsync(fixture.Timings));
        Assert.Equal(Encoding.UTF8.GetBytes(output.Replace(ReportGeneratorDoctype, "", StringComparison.Ordinal)),
            await File.ReadAllBytesAsync(fixture.PrimaryReport));
        Assert.False(File.Exists(fixture.CompositionDiagnostic));
        Assert.True(File.Exists(fixture.OriginalReport));
        Assert.Equal(Fixture.Selectors.Length, Directory.EnumerateDirectories(fixture.RetainedSupplement).Count());
        Assert.True(File.Exists(fixture.RetainedFile("None", ObservationCoverageSupplement.ReportFileName)));
        Assert.True(File.Exists(fixture.RetainedFile("None", ObservationCoverageSupplement.ReceiptFileName)));
        Assert.True(File.Exists(fixture.RetainedFile("None", ObservationCoverageSupplement.ResultFileName)));
        Assert.NotNull(fixture.ScratchRoot);
        Assert.False(Directory.Exists(fixture.ScratchRoot));
    }

    [Fact]
    public async Task ComposeAsync_RejectsSelectorDirectoriesFromADifferentWorkflowRun()
    {
        using var fixture = new Fixture(runId: "111");
        await fixture.AssertInputRejectedAsync("exactly the 14 current selector directories",
            run: fixture.RunWith(runId: "222"));
    }

    [Fact]
    public async Task ComposeAsync_RejectsAlteredSupplementBytesBeforeCallingMerge()
    {
        using var fixture = new Fixture();
        await File.AppendAllTextAsync(fixture.InputReport, " ");
        var mergeCalled = false;

        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.ComposeAsync(
            (_, _, _) => { mergeCalled = true; return Task.CompletedTask; }));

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
        var output = fixture.ReportGeneratorOutput();

        await fixture.ComposeAsync(fixture.MergeCallback(output));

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
    [InlineData("runId")]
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
    [InlineData("missing branch count", "invalid branch observation")]
    [InlineData("more covered than valid branches", "invalid branch observation")]
    [InlineData("invalid method line", "invalid line observation")]
    [InlineData("missing filename", "missing its source filename")]
    public async Task ComposeAsync_RequiresUsableClassObservations(string invalidReport, string diagnostic)
    {
        using var fixture = new Fixture();
        var report = XDocument.Load(fixture.InputReport);
        var root = report.Root!;
        var package = root.Descendants("package").Single();
        var coverageClass = package.Descendants("class").Single();
        var classLines = coverageClass.Element("lines")!.Elements("line").ToArray();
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
                coverageClass.Element("methods")!.Add(new XElement("method", new XElement("lines", classLines.Select(line => new XElement(line)))));
                foreach (var line in classLines) line.SetAttributeValue("hits", 0);
                break;
            case "zero hits":
                foreach (var line in classLines) line.SetAttributeValue("hits", 0);
                break;
            case "missing branch count":
                classLines[0].Attribute("condition-coverage")!.Remove();
                break;
            case "more covered than valid branches":
                classLines[0].SetAttributeValue("condition-coverage", "150% (3/2)");
                break;
            case "invalid method line":
                var methodLine = new XElement(classLines[0]);
                methodLine.SetAttributeValue("number", 0);
                coverageClass.Element("methods")!.Add(new XElement("method", new XElement("lines", methodLine)));
                break;
            case "missing filename":
                coverageClass.Attribute("filename")!.Remove();
                break;
        }
        await fixture.WriteBoundReportAsync(report);

        await fixture.AssertInputRejectedAsync(diagnostic);
    }

    [Fact]
    public async Task ComposeAsync_PreservesHitAndUnhitPointsFromTheSelectorBuild()
    {
        using var fixture = new Fixture();
        var extendedBranch = new ReportLine(1, true, BranchesCovered: 2, BranchesValid: 3);
        var covered = new ReportLine(4, true);
        var uncovered = new ReportLine(5, false, BranchesValid: 2);
        await fixture.WriteBoundReportAsync(fixture.ReplayReport([extendedBranch, new(2, true), covered, uncovered]));
        var composed = fixture.MergedReport([extendedBranch, new(2, true), new(3, true), covered, uncovered])
            .ToString(SaveOptions.DisableFormatting);

        await fixture.ComposeAsync(fixture.MergeCallback(composed));

        Assert.Equal(composed, await File.ReadAllTextAsync(fixture.PrimaryReport));
        Assert.Equal(fixture.BaselineReport, await File.ReadAllTextAsync(fixture.OriginalReport));
    }

    [Fact]
    public async Task ComposeAsync_RecordsTheSourcePointCountWhenCompositionLosesALine()
    {
        using var fixture = new Fixture();
        var report = fixture.MergedReport([new(1, true, 2, 2), new(2, true)]);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            fixture.ComposeAsync(fixture.MergeCallback(report.ToString(SaveOptions.DisableFormatting))));

        await fixture.AssertCompositionDiagnosticAsync("source-point-count", expected: 3, actual: 2);
    }

    [Theory]
    [InlineData("source line", "missing-source-point", 1, 0, 3)]
    [InlineData("branch count", "branch-denominator", 2, 3, 1)]
    [InlineData("reported hit", "source-line-hit", 1, 0, 2)]
    public async Task ComposeAsync_RejectsChangedPointsEvenWhenAggregateCountsMatch(
        string point, string check, long expected, long actual, int line)
    {
        using var fixture = new Fixture();
        var report = fixture.MergedReport();
        var lines = report.Descendants("class").Single().Element("lines")!.Elements("line").ToArray();
        switch (point)
        {
            case "source line":
                lines[2].SetAttributeValue("number", 4);
                break;
            case "branch count":
                lines[0].SetAttributeValue("condition-coverage", "67% (2/3)");
                break;
            case "reported hit":
                lines[1].SetAttributeValue("hits", 0);
                break;
        }

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            fixture.ComposeAsync(fixture.MergeCallback(report.ToString(SaveOptions.DisableFormatting))));

        await fixture.AssertCompositionDiagnosticAsync(check, expected, actual, line);
    }

    [Fact]
    public async Task ComposeAsync_RejectsBranchHitsAbsentFromTheInputs()
    {
        using var fixture = new Fixture(replayBranchesCovered: 0);
        var inflated = fixture.ReportGeneratorOutput();

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            fixture.ComposeAsync(fixture.MergeCallback(inflated)));

        await fixture.AssertCompositionDiagnosticAsync("branch-hits-out-of-range", expected: 1, actual: 2, line: 1, maximum: 1);
    }

    [Theory]
    [InlineData("lines-valid", 4, 3)]
    [InlineData("branches-valid", 3, 2)]
    [InlineData("lines-covered", 1, 3)]
    [InlineData("branches-covered", 1, 2)]
    public async Task ComposeAsync_RejectsDenominatorDriftOrCoveredCountRegression(string attribute, int value, int expected)
    {
        using var fixture = new Fixture();
        var output = fixture.MergedReport();
        output.Root!.SetAttributeValue(attribute, value);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            fixture.ComposeAsync(fixture.MergeCallback(output.ToString(SaveOptions.DisableFormatting))));

        await fixture.AssertCompositionDiagnosticAsync("summary-" + attribute, expected, value);
        Assert.True(File.Exists(fixture.RetainedFile("None", ObservationCoverageSupplement.ReceiptFileName)));
    }

    [Fact]
    public async Task ComposeAsync_PreservesTheRejectionWhenTheDiagnosticCannotBeWritten()
    {
        using var fixture = new Fixture();
        await File.WriteAllTextAsync(fixture.CompositionDiagnostic, "existing diagnostic");
        var report = fixture.MergedReport([new(1, true, 2, 2), new(2, true)]);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            fixture.ComposeAsync(fixture.MergeCallback(report.ToString(SaveOptions.DisableFormatting))));

        Assert.Contains("source-point-count", error.Message, StringComparison.Ordinal);
        Assert.IsAssignableFrom<IOException>(error.InnerException);
        Assert.Equal("existing diagnostic", await File.ReadAllTextAsync(fixture.CompositionDiagnostic));
        Assert.Equal(fixture.BaselineReport, await File.ReadAllTextAsync(fixture.PrimaryReport));
        Assert.Equal(fixture.BaselineReport, await File.ReadAllTextAsync(fixture.OriginalReport));
    }

    [Fact]
    public async Task ComposeAsync_PreservesPrimaryWhenCandidateMergeFails()
    {
        using var fixture = new Fixture();
        var baselineHash = SHA256.HashData(await File.ReadAllBytesAsync(fixture.PrimaryReport));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.ComposeAsync(fixture.MergeCallback(report: "", fail: true)));

        Assert.Equal(baselineHash, SHA256.HashData(await File.ReadAllBytesAsync(fixture.PrimaryReport)));
        Assert.True(File.Exists(fixture.OriginalReport));
        Assert.True(File.Exists(fixture.RetainedFile("None", ObservationCoverageSupplement.ReportFileName)));
        Assert.NotNull(fixture.ScratchRoot);
        Assert.False(Directory.Exists(fixture.ScratchRoot));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ComposeAsync_RejectsRawShardsThatDoNotMatchTheCollectorInventory(bool duplicatePath)
    {
        using var fixture = new Fixture();
        var attested = fixture.RawReports.Skip(1).ToList();
        if (duplicatePath) attested.Add(attested[0]);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => fixture.ComposeAsync(
            (_, _, _) => throw new Xunit.Sdk.XunitException("An invalid shard inventory must not start merge."),
            rawReports: attested));

        var diagnostic = duplicatePath ? "unique canonical project shards" : "exactly the timings-attested raw reports";
        Assert.Contains(diagnostic, error.Message, StringComparison.Ordinal);
        Assert.Equal(fixture.BaselineReport, await File.ReadAllTextAsync(fixture.PrimaryReport));
        Assert.Equal(fixture.BaselineReport, await File.ReadAllTextAsync(fixture.OriginalReport));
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
        var merge = fixture.MergeCallback(fixture.ReportGeneratorOutput());

        async Task MutateReplayResultDuringMerge(string executable, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
        {
            await merge(executable, arguments, cancellationToken);
            var bytes = await File.ReadAllBytesAsync(replayResult, cancellationToken);
            var changedBytes = new byte[bytes.Length + 1];
            Buffer.BlockCopy(bytes, 0, changedBytes, 0, bytes.Length);
            changedBytes[^1] = (byte)' ';
            await File.WriteAllBytesAsync(replayResult, changedBytes, cancellationToken);
        }

        var exception = await Assert.ThrowsAsync<InvalidDataException>(() =>
            fixture.ComposeAsync(MutateReplayResultDuringMerge));

        Assert.Equal("Observation coverage staging bytes changed during merge.", exception.Message);
        Assert.Equal(originalReport, await File.ReadAllBytesAsync(fixture.PrimaryReport));
        Assert.Equal(originalReport, await File.ReadAllBytesAsync(fixture.OriginalReport));
        Assert.NotNull(fixture.ScratchRoot);
        Assert.False(Directory.Exists(fixture.ScratchRoot));
    }

    private readonly record struct ReportLine(int Number, bool Hit, int BranchesCovered = 0, int BranchesValid = 0);

    private sealed class Fixture : IDisposable
    {
        private static readonly string Commit = new('a', 40);
        private static readonly string Tree = new('b', 40);
        private const string Repository = "forge-trust/AppSurface";
        private const string RunId = "123456789";
        private const string Attempt = "2";
        private const string SupervisionModule = "ForgeTrust.AppSurface.Evidence.Supervision";
        private const string SourceFilename = "LinuxWorkerProcess.cs";
        internal static readonly string[] Selectors = ["None", "N04", "N05", "N06", "N07", "N08", "N09", "N10", "N11", "N12", "N13", "N14", "N15", "N16"];
        private static readonly string SourceCaptureSha256 = new('c', 64);
        private readonly string _parent;
        private readonly string _inputRunId;
        private readonly string _supervisionRoot;
        private readonly string _sourceRelativePath;

        internal Fixture(string runId = RunId, int replayBranchesCovered = 2)
        {
            _parent = CreatePhysicalTempDirectory();
            _inputRunId = runId;
            RepositoryRoot = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
            _supervisionRoot = TestPathUtils.PathUnder(RepositoryRoot, "Evidence", SupervisionModule);
            var sourceFile = TestPathUtils.PathUnder(_supervisionRoot, SourceFilename);
            _sourceRelativePath = Path.GetRelativePath(RepositoryRoot, sourceFile).Replace('\\', '/');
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
            BaselineReport = MergedReport([new(1, true, 1, 2), new(2, false), new(3, true)])
                .ToString(SaveOptions.DisableFormatting);
            File.WriteAllText(PrimaryReport, BaselineReport, new UTF8Encoding(false));
            File.WriteAllText(Timings, "collector timings remain unchanged", new UTF8Encoding(false));
            File.WriteAllText(CandidateCli, "candidate cli fixture", new UTF8Encoding(false));
            RawReports = Enumerable.Range(0, 62).Select(index =>
            {
                var slug = "Project" + index.ToString("D2", System.Globalization.CultureInfo.InvariantCulture) + "-abc12345";
                var directory = TestPathUtils.PathUnder(ProjectRoot, slug);
                Directory.CreateDirectory(directory);
                var path = TestPathUtils.PathUnder(directory, ObservationCoverageSupplement.ReportFileName);
                File.WriteAllText(path, $"<!-- {slug} -->\n" + BaselineReport, new UTF8Encoding(false));
                return path;
            }).Order(StringComparer.Ordinal).ToArray();
            var replayReport = ReplayReport([new(1, true, replayBranchesCovered, 2), new(2, true)])
                .ToString(SaveOptions.DisableFormatting);
            foreach (var selector in Selectors)
            {
                Directory.CreateDirectory(SelectorDirectory(selector));
                File.WriteAllText(InputFile(selector, ObservationCoverageSupplement.ReportFileName),
                    $"<!-- Selector {selector} -->\n" + replayReport, new UTF8Encoding(false));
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
        internal string CompositionDiagnostic => TestPathUtils.PathUnder(CoverageDirectory, "observation-composition-diagnostic.json");
        internal string Timings { get; }
        internal string InputReport { get; }
        internal string InputReceipt { get; }
        internal string CandidateCli { get; }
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

        internal Task ComposeAsync(Func<string, IReadOnlyList<string>, CancellationToken, Task> merge,
            IReadOnlyDictionary<string, string?>? run = null, IReadOnlyList<string>? rawReports = null) =>
            ObservationCoverageSupplement.ComposeAsync(InputDirectory, RepositoryRoot, CoverageDirectory,
                rawReports ?? RawReports, Identity, run ?? Run, RepositoryRoot, "Linux", "true", CandidateCli,
                merge, CancellationToken.None);

        internal async Task AssertInputRejectedAsync(string diagnostic, IReadOnlyDictionary<string, string?>? run = null)
        {
            var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
                ComposeAsync((_, _, _) => throw new Xunit.Sdk.XunitException("Invalid input must not start merge."), run: run));

            Assert.Contains(diagnostic, error.Message, StringComparison.Ordinal);
            Assert.Equal(BaselineReport, await File.ReadAllTextAsync(PrimaryReport));
            Assert.False(Directory.Exists(RetainedSupplement));
        }

        internal async Task AssertCompositionDiagnosticAsync(string check, long expected, long actual,
            int? line = null, long? maximum = null)
        {
            var bytes = await File.ReadAllBytesAsync(CompositionDiagnostic);
            Assert.InRange(bytes.Length, 1, 512);
            using var document = JsonDocument.Parse(bytes);
            var diagnostic = document.RootElement;
            Assert.Equal(check, diagnostic.GetProperty("check").GetString());
            Assert.Equal(expected, diagnostic.GetProperty("expected").GetInt64());
            Assert.Equal(actual, diagnostic.GetProperty("actual").GetInt64());
            Assert.Equal(line, diagnostic.GetProperty("line").Deserialize<int?>());
            Assert.Equal(maximum, diagnostic.GetProperty("maximum").Deserialize<long?>());
            Assert.Equal(BaselineReport, await File.ReadAllTextAsync(PrimaryReport));
            Assert.Equal(BaselineReport, await File.ReadAllTextAsync(OriginalReport));
        }

        internal Func<string, IReadOnlyList<string>, CancellationToken, Task> MergeCallback(string report, bool fail = false)
            => async (executable, arguments, cancellationToken) =>
            {
                Assert.Equal(CandidateCli, executable);
                var argumentArray = arguments.ToArray();
                Assert.Equal(new[] { "coverage", "merge" }, argumentArray.Take(2));
                var source = argumentArray[Array.IndexOf(argumentArray, "--source") + 1];
                var output = argumentArray[Array.IndexOf(argumentArray, "--output") + 1];
                ScratchRoot = Path.GetDirectoryName(source);
                Assert.NotEqual(ProjectRoot, source);
                Assert.NotEqual(CoverageDirectory, source);
                var selectorReports = Selectors.Select(selector => InputFile(selector, ObservationCoverageSupplement.ReportFileName))
                    .Where(File.Exists);
                var stagedReports = Directory.EnumerateFiles(source, ObservationCoverageSupplement.ReportFileName, SearchOption.AllDirectories);
                Assert.Equal(ReportHashes(RawReports.Concat(selectorReports)), ReportHashes(stagedReports));
                if (fail) throw new InvalidOperationException("candidate merge failed");
                Directory.CreateDirectory(output);
                await File.WriteAllTextAsync(TestPathUtils.PathUnder(output, ObservationCoverageSupplement.ReportFileName), report,
                    cancellationToken).ConfigureAwait(false);
            };

        private static string[] ReportHashes(IEnumerable<string> paths) =>
            paths.Select(path => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))))
                .Order(StringComparer.Ordinal).ToArray();

        internal XDocument MergedReport(IReadOnlyList<ReportLine>? lines = null) =>
            BuildReport(RepositoryRoot, _sourceRelativePath, lines ?? [new(1, true, 2, 2), new(2, true), new(3, true)]);

        internal XDocument ReplayReport(IReadOnlyList<ReportLine> lines) =>
            BuildReport(_supervisionRoot, SourceFilename, lines);

        internal string ReportGeneratorOutput(bool includeKnownDoctype = false)
        {
            var report = MergedReport().ToString(SaveOptions.DisableFormatting);
            return includeKnownDoctype
                ? ReportGeneratorDoctype + "\n" + report
                : report;
        }

        private static XDocument BuildReport(string sourceRoot, string filename, IReadOnlyList<ReportLine> lines)
        {
            var coverageClass = new XElement("class",
                new XAttribute("name", "Observation.Worker"),
                new XAttribute("filename", filename),
                new XElement("methods"),
                new XElement("lines", lines.Select(BuildLine)));
            var package = new XElement("package", new XAttribute("name", SupervisionModule),
                new XElement("classes", coverageClass));
            return new XDocument(new XElement("coverage",
                new XAttribute("lines-covered", lines.Count(line => line.Hit)),
                new XAttribute("lines-valid", lines.Count),
                new XAttribute("branches-covered", lines.Sum(line => line.BranchesCovered)),
                new XAttribute("branches-valid", lines.Sum(line => line.BranchesValid)),
                new XElement("sources", new XElement("source", sourceRoot)),
                new XElement("packages", package)));
        }

        private static XElement BuildLine(ReportLine line)
        {
            var element = new XElement("line", new XAttribute("number", line.Number), new XAttribute("hits", line.Hit ? 1 : 0));
            if (line.BranchesValid > 0)
            {
                var percent = line.BranchesCovered * 100m / line.BranchesValid;
                element.SetAttributeValue("branch", "true");
                element.SetAttributeValue("condition-coverage",
                    FormattableString.Invariant($"{percent:F0}% ({line.BranchesCovered}/{line.BranchesValid})"));
            }
            return element;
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
