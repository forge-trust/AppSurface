using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using ForgeTrust.AppSurface.Evidence.Validation;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Aspire.Tests;

/// <summary>Owns the temporary files and synthetic reports shared by Observation coverage tests.</summary>
/// <remarks>Disposal removes only the fixture's temporary directory.</remarks>
internal sealed class ObservationCoverageFixture : IDisposable
{
    internal const string ReportGeneratorDoctype = "<!DOCTYPE coverage SYSTEM \"http://cobertura.sourceforge.net/xml/coverage-04.dtd\">";

    /// <summary>One source line in a synthetic Cobertura report.</summary>
    internal readonly record struct ReportLine(int Number, bool Hit, int BranchesCovered = 0, int BranchesValid = 0);

    private static readonly string Commit = new('a', 40);
    private static readonly string Tree = new('b', 40);
    private const string Repository = "forge-trust/AppSurface";
    private const string RunId = "123456789";
    private const string Attempt = "2";
    internal const string SupervisionModule = "ForgeTrust.AppSurface.Evidence.Supervision";
    internal const string QualificationModule = "ForgeTrust.AppSurface.Evidence.Observation.Qualification";
    private const string QualificationSourceFile = "EvidenceObservationWorkerExecution.cs";
    internal const string QualificationExecutionClass = QualificationModule + ".EvidenceObservationWorkerExecution";
    private const string SourceFilename = "LinuxWorkerProcess.cs";
    private const string Selector = "None";
    private static readonly string SourceCaptureSha256 = new('c', 64);
    private readonly string _parent;
    private readonly string _inputRunId;
    private readonly string _supervisionRoot;
    private readonly string _sourceRelativePath;
    private readonly string _qualificationSourceRelativePath;

    // Two projects distinguish missing and duplicate shards. Only the full inventory case needs more.
    internal ObservationCoverageFixture(string runId = RunId, int replayBranchesCovered = 2, bool syntheticRepositoryRoot = false,
        int projectCount = 2)
    {
        _parent = CreatePhysicalTempDirectory();
        _inputRunId = runId;
        RepositoryRoot = syntheticRepositoryRoot
            ? TestPathUtils.PathUnder(_parent, "repository")
            : TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
        _supervisionRoot = TestPathUtils.PathUnder(RepositoryRoot, "Evidence", SupervisionModule);
        var sourceFile = TestPathUtils.PathUnder(_supervisionRoot, SourceFilename);
        _sourceRelativePath = Path.GetRelativePath(RepositoryRoot, sourceFile).Replace('\\', '/');
        var qualificationSourceFile = QualificationSourcePath;
        _qualificationSourceRelativePath = Path.GetRelativePath(RepositoryRoot, qualificationSourceFile).Replace('\\', '/');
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

        if (syntheticRepositoryRoot)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(sourceFile)!);
            File.WriteAllText(sourceFile, "test-owned Supervision source");
            Directory.CreateDirectory(Path.GetDirectoryName(qualificationSourceFile)!);
            File.WriteAllText(qualificationSourceFile, "test-owned Qualification source");
        }
        Directory.CreateDirectory(ProjectRoot);
        Directory.CreateDirectory(InputDirectory);
        BaselineReport = BuildReport(RepositoryRoot, _sourceRelativePath, [new(1, true, 1, 2), new(2, false), new(3, true)])
            .ToString(SaveOptions.DisableFormatting);
        File.WriteAllText(PrimaryReport, BaselineReport, new UTF8Encoding(false));
        File.WriteAllText(Timings, "collector timings remain unchanged", new UTF8Encoding(false));
        File.WriteAllText(CandidateCli, "candidate cli fixture", new UTF8Encoding(false));
        RawReports = Enumerable.Range(0, projectCount).Select(index =>
        {
            var slug = "Project" + index.ToString("D2", System.Globalization.CultureInfo.InvariantCulture) + "-abc12345";
            var directory = TestPathUtils.PathUnder(ProjectRoot, slug);
            Directory.CreateDirectory(directory);
            var path = TestPathUtils.PathUnder(directory, ObservationCoverageSupplement.ReportFileName);
            File.WriteAllText(path, $"<!-- {slug} -->\n" + BaselineReport, new UTF8Encoding(false));
            return path;
        }).Order(StringComparer.Ordinal).ToArray();
        var replayLines = new[] { new ReportLine(1, true, replayBranchesCovered, 2), new ReportLine(2, true) };
        var replayReport = ReplayReport(replayLines)
            .ToString(SaveOptions.DisableFormatting);
        Directory.CreateDirectory(SelectorDirectory());
        InputReport = InputFile(ObservationCoverageSupplement.ReportFileName);
        InputReceipt = InputFile(ObservationCoverageSupplement.ReceiptFileName);
        File.WriteAllText(InputReport, "<!-- Selector None -->\n" + replayReport, new UTF8Encoding(false));
        WriteResult(SourceCaptureSha256);
        WriteReceipt();
    }

    internal string Root { get; }
    internal string RepositoryRoot { get; }
    internal string SupervisionSourceRoot => _supervisionRoot;
    internal string QualificationSourcePath => TestPathUtils.PathUnder(RepositoryRoot, "tools", QualificationModule,
        QualificationSourceFile);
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
    internal ObservationCoverageSupplement.ReplayContext ReplayContext => new(Run, RepositoryRoot, "Linux", "true");
    internal ObservationReplayRequest ReplayRequest => new(InputDirectory: InputDirectory, RepositoryRoot: RepositoryRoot,
        CoverageDirectory: CoverageDirectory, Identity: Identity, ReplayContext: ReplayContext, CoverageCliPath: CandidateCli);
    internal string? ScratchRoot { get; private set; }

    internal IReadOnlyDictionary<string, string?> RunWith(string runId, string runAttempt = Attempt) => new Dictionary<string, string?>
    {
        ["GITHUB_REPOSITORY"] = Repository,
        ["GITHUB_RUN_ID"] = runId,
        ["GITHUB_RUN_ATTEMPT"] = runAttempt,
    };

    internal string SelectorDirectory()
        => TestPathUtils.PathUnder(InputDirectory, "observation-coverage-" + Selector + "-" + _inputRunId + "-" + Attempt);

    internal string InputFile(string fileName)
        => TestPathUtils.PathUnder(SelectorDirectory(), fileName);

    internal string RetainedFile(string fileName)
        => TestPathUtils.PathUnder(RetainedSupplement, Selector, fileName);

    internal void RemoveReport()
        => File.Delete(InputFile(ObservationCoverageSupplement.ReportFileName));

    internal void WriteReceipt(string? receiptSelector = null, string? reportSha256 = null,
        bool reportHashFromFile = true, string? sourceCaptureSha256 = null)
    {
        var resultBytes = File.ReadAllBytes(InputFile(ObservationCoverageSupplement.ResultFileName));
        var reportPath = InputFile(ObservationCoverageSupplement.ReportFileName);
        var selectedReportHash = reportHashFromFile && File.Exists(reportPath)
            ? Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(reportPath)))
            : reportSha256;
        var receipt = new
        {
            schemaVersion = 2,
            selector = receiptSelector ?? Selector,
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
        File.WriteAllText(InputFile(ObservationCoverageSupplement.ReceiptFileName),
            JsonSerializer.Serialize(receipt), new UTF8Encoding(false));
    }

    private void WriteResult(string sourceCaptureSha256)
    {
        string[] caseNames = ["N01", "N02", "N03"];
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
            selector = Selector,
            build_receipt_sha256 = new string('a', 64),
            plan_sha256 = new string('b', 64),
            exit = 0,
            skipped = 0,
            cases,
            native_acceptance = false,
        };
        File.WriteAllText(InputFile(ObservationCoverageSupplement.ResultFileName),
            JsonSerializer.Serialize(result), new UTF8Encoding(false));
    }

    internal async Task WriteBoundReportAsync(XDocument report)
    {
        var bytes = Encoding.UTF8.GetBytes(report.ToString(SaveOptions.DisableFormatting));
        await File.WriteAllBytesAsync(InputReport, bytes);
        WriteReceipt();
    }

    internal Task ComposeAsync(Func<string, IReadOnlyList<string>, CancellationToken, Task> merge,
        IReadOnlyDictionary<string, string?>? run = null, IReadOnlyList<string>? rawReports = null,
        string? repositoryRoot = null) =>
        ObservationCoverageSupplement.ComposeAsync(ReplayRequest with
        {
            RepositoryRoot = repositoryRoot ?? RepositoryRoot,
            ReplayContext = ReplayContext with { CurrentRun = run ?? Run },
        }, rawReports ?? RawReports, merge, CancellationToken.None);

    internal async Task AssertInputRejectedAsync(string diagnostic, IReadOnlyDictionary<string, string?>? run = null)
    {
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            ComposeAsync((_, _, _) => throw new Xunit.Sdk.XunitException("Invalid input must not start merge."), run: run));

        Assert.Contains(diagnostic, error.Message, StringComparison.Ordinal);
        Assert.Equal(BaselineReport, await File.ReadAllTextAsync(PrimaryReport));
        Assert.False(Directory.Exists(RetainedSupplement));
    }

    internal async Task AssertCompositionDiagnosticAsync(string check, long expected, long actual,
        int? line = null, long? maximum = null, string? expectedPrimary = null)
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
        Assert.Equal(expectedPrimary ?? BaselineReport, await File.ReadAllTextAsync(PrimaryReport));
        Assert.Equal(expectedPrimary ?? BaselineReport, await File.ReadAllTextAsync(OriginalReport));
        Assert.True(File.Exists(RetainedFile(ObservationCoverageSupplement.ReceiptFileName)));
        Assert.NotNull(ScratchRoot);
        Assert.False(Directory.Exists(ScratchRoot));
        Assert.False(File.Exists(TestPathUtils.PathUnder(CoverageDirectory, "coverage-composed.tmp")));
    }

    internal Func<string, IReadOnlyList<string>, CancellationToken, Task> MergeCallback(string report, bool fail = false)
        => async (executable, arguments, cancellationToken) =>
        {
            Assert.Equal(CandidateCli, executable);
            var argumentArray = arguments.ToArray();
            var source = argumentArray[Array.IndexOf(argumentArray, "--source") + 1];
            var output = argumentArray[Array.IndexOf(argumentArray, "--output") + 1];
            Assert.Equal(new[] { "coverage", "merge", "--source", source, "--output", output,
                "--artifact-retention", "full" }, argumentArray);
            ScratchRoot = Path.GetDirectoryName(source);
            Assert.NotEqual(ProjectRoot, source);
            Assert.NotEqual(CoverageDirectory, source);
            Assert.NotNull(ScratchRoot);
            Assert.Equal(TestPathUtils.PathUnder(ScratchRoot!, "input"), source);
            Assert.Equal(TestPathUtils.PathUnder(ScratchRoot!, "output"), output);
            var expectedDirectories = Enumerable.Range(0, RawReports.Count)
                .Select(index => "project-" + index.ToString("D3", System.Globalization.CultureInfo.InvariantCulture))
                .Append("observation-" + Selector)
                .Order(StringComparer.Ordinal).ToArray();
            var stagedDirectories = Directory.EnumerateDirectories(source)
                .Select(directory => Path.GetFileName(directory)!)
                .Order(StringComparer.Ordinal).ToArray();
            Assert.Equal(expectedDirectories, stagedDirectories);
            var stagedReports = Directory.EnumerateFiles(source, ObservationCoverageSupplement.ReportFileName, SearchOption.AllDirectories);
            Assert.Equal(ReportHashes(RawReports.Append(InputReport)), ReportHashes(stagedReports));
            if (fail) throw new InvalidOperationException("candidate merge failed");
            Directory.CreateDirectory(output);
            await File.WriteAllTextAsync(TestPathUtils.PathUnder(output, ObservationCoverageSupplement.ReportFileName), report,
                cancellationToken).ConfigureAwait(false);
        };

    private static string[] ReportHashes(IEnumerable<string> paths) =>
        paths.Select(path => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))))
            .Order(StringComparer.Ordinal).ToArray();

    internal XDocument MergedReport(IReadOnlyList<ReportLine>? lines = null) =>
        BuildReport(RepositoryRoot, _sourceRelativePath, lines ?? [new(1, true, 2, 2), new(2, true), new(3, true)],
            _qualificationSourceRelativePath);

    internal XDocument ReplayReport(IReadOnlyList<ReportLine> lines) =>
        BuildReport(RepositoryRoot, _sourceRelativePath, lines, _qualificationSourceRelativePath);

    internal XElement SupervisionPackage(XDocument report) => report.Root!.Element("packages")!.Elements("package")
        .Single(package => package.Attribute("name")?.Value == SupervisionModule);

    internal string ReportGeneratorOutput(bool includeKnownDoctype = false)
    {
        var report = MergedReport().ToString(SaveOptions.DisableFormatting);
        return includeKnownDoctype
            ? ReportGeneratorDoctype + "\n" + report
            : report;
    }

    internal static XDocument BuildReport(string sourceRoot, string filename, IReadOnlyList<ReportLine> lines,
        string? qualificationFilename = null)
    {
        var coverageClass = new XElement("class",
            new XAttribute("name", SupervisionModule + ".LinuxWorkerProcess"),
            new XAttribute("filename", filename),
            new XElement("methods"),
            new XElement("lines", lines.Select(BuildLine)));
        var package = new XElement("package", new XAttribute("name", SupervisionModule),
            new XElement("classes", coverageClass));
        var packages = new List<XElement> { package };
        var summaryLines = lines;
        if (qualificationFilename is not null)
        {
            var qualificationLine = new ReportLine(1, true);
            var qualificationClass = new XElement("class",
                new XAttribute("name", QualificationExecutionClass + "/<RunAuthenticatedAsync>d__0"),
                new XAttribute("filename", qualificationFilename),
                new XElement("methods"),
                new XElement("lines", BuildLine(qualificationLine)));
            packages.Add(new XElement("package", new XAttribute("name", QualificationModule),
                new XElement("classes", qualificationClass)));
            summaryLines = [.. lines, qualificationLine];
        }
        return new XDocument(new XElement("coverage",
            new XAttribute("lines-covered", summaryLines.Count(line => line.Hit)),
            new XAttribute("lines-valid", summaryLines.Count),
            new XAttribute("branches-covered", summaryLines.Sum(line => line.BranchesCovered)),
            new XAttribute("branches-valid", summaryLines.Sum(line => line.BranchesValid)),
            new XElement("sources", new XElement("source", sourceRoot)),
            new XElement("packages", packages)));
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
        if (OperatingSystem.IsMacOS() && (root.StartsWith("/var/", StringComparison.Ordinal)
            || root.StartsWith("/tmp/", StringComparison.Ordinal))) root = "/private" + root;
        var path = TestPathUtils.PathUnder(root, "observation-coverage-supplement-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    public void Dispose()
    {
        if (Directory.Exists(_parent)) Directory.Delete(_parent, recursive: true);
    }
}
