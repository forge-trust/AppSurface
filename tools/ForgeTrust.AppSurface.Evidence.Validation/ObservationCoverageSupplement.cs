using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.Evidence.Aspire;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Validates and merges the same-attempt Observation coverage supplement used by CI collection.</summary>
internal static class ObservationCoverageSupplement
{
    internal const string RequiredSdk = "10.0.402";
    internal const string ReportFileName = CoverageProjectShard.ReportFileName;
    internal const string ReceiptFileName = "receipt.json";
    internal const string ResultFileName = "result.json";
    private const int MaximumReceiptBytes = 4096;
    private const int MaximumResultBytes = 64 * 1024;
    private const int MaximumReportBytes = 64 * 1024 * 1024;
    private const string SupervisionModule = "ForgeTrust.AppSurface.Evidence.Supervision";
    private const string SupervisionSourcePrefix = "Evidence/" + SupervisionModule + "/";
    private const string WorkerContractsNamespace = "ForgeTrust.AppSurface.Evidence.Contracts";
    private const string QualificationModule = "ForgeTrust.AppSurface.Evidence.Observation.Qualification";
    private const string BaselineSelector = "None";
    private const string ComposedTemporaryFileName = "coverage-composed.tmp";
    private const string QualificationSourceFile = "EvidenceObservationWorkerExecution.cs";
    private const string QualificationExecutionClass = QualificationModule + ".EvidenceObservationWorkerExecution";
    private const string QualificationAuthenticatedStateMachinePrefix = QualificationExecutionClass + "/<RunAuthenticatedAsync>d__";
    private const string ReportGeneratorDoctype = "<!DOCTYPE coverage SYSTEM \"http://cobertura.sourceforge.net/xml/coverage-04.dtd\">";
    private static readonly string[] ReceiptFields =
    ["schemaVersion", "commit", "tree", "sdk", "repository", "runId", "runAttempt", "reportSha256",
        "selector", "sourceCaptureSha256", "replayResultSha256"];
    private static readonly string[] ResultFields =
    ["schema", "source", "source_capture_sha256", "selector", "build_receipt_sha256", "plan_sha256", "exit",
        "skipped", "cases", "native_acceptance"];
    private static readonly string[] ResultCaseFields =
    ["case", "passed", "skipped", "procedure_sha256", "evidence_sha256"];
    private static readonly string[] RunKeys = ["GITHUB_REPOSITORY", "GITHUB_RUN_ID", "GITHUB_RUN_ATTEMPT"];

    /// <summary>The GitHub Actions context of the current attempt that produced the Observation replay.</summary>
    /// <param name="CurrentRun">The current repository, run ID, and attempt from the runner environment.</param>
    /// <param name="Workspace">The checkout path advertised by the current runner.</param>
    /// <param name="RunnerOs">The operating system advertised by the current runner.</param>
    /// <param name="GitHubActions">The runner's GitHub Actions marker.</param>
    internal sealed record ReplayContext(IReadOnlyDictionary<string, string?> CurrentRun, string? Workspace,
        string? RunnerOs, string? GitHubActions);

    /// <summary>
    /// Validates the closed receipt and report, retains the original inputs, merges the collector's canonical raw
    /// project shards with the supplement through the installed candidate CLI, and promotes only a non-regressing
    /// report to the collection's canonical path.
    /// </summary>
    /// <remarks>
    /// The replay context identifies the current attempt even when the collection uses an earlier evidence attempt.
    /// The merge callback receives the validated candidate CLI path and its arguments.
    /// A rejected composition retains a single bounded diagnostic in the coverage directory.
    /// </remarks>
    internal static async Task ComposeAsync(string inputDirectory, string repositoryRoot, string coverageDirectory,
        IReadOnlyList<string> canonicalCoverageReports,
        SolutionCoverageIdentity identity, ReplayContext replayContext, string coverageCliPath,
        Func<string, IReadOnlyList<string>, CancellationToken, Task> merge, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(replayContext);
        var run = replayContext.CurrentRun;
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(merge);
        identity.Validate();
        if (identity.Sdk != RequiredSdk)
            throw new InvalidDataException("Observation coverage requires the pinned 10.0.402 SDK.");
        if (replayContext.RunnerOs != "Linux" || replayContext.GitHubActions != "true")
            throw new InvalidDataException("Observation coverage intake requires a GitHub Linux workflow runner.");
        var githubWorkspace = replayContext.Workspace;
        if (!Path.IsPathFullyQualified(repositoryRoot) || githubWorkspace is null
            || !Path.IsPathFullyQualified(githubWorkspace)
            || !Path.IsPathFullyQualified(inputDirectory) || !Path.IsPathFullyQualified(coverageDirectory)
            || !Path.IsPathFullyQualified(coverageCliPath) || !File.Exists(coverageCliPath))
            throw new InvalidDataException("Observation coverage paths and the installed candidate CLI must be absolute.");

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repositoryRoot));
        var workspace = Path.TrimEndingDirectorySeparator(Path.GetFullPath(githubWorkspace));
        var input = Path.GetFullPath(inputDirectory);
        var coverage = Path.GetFullPath(coverageDirectory);
        if (!Directory.Exists(root) || !string.Equals(root, workspace, StringComparison.Ordinal))
            throw new InvalidDataException("Observation coverage must be produced in the current GITHUB_WORKSPACE checkout.");
        ValidateRun(run);
        EnsureDisjoint(input, coverage);
        RejectLinkChain(input);
        if (!Directory.Exists(input)) throw new InvalidDataException("Observation coverage input directory is missing.");

        var (observationInput, replay) = await ReadAndValidateInputAsync(input, root, identity, run, cancellationToken)
            .ConfigureAwait(false);

        var primaryReport = PathUtils.PathUnder(coverage, ReportFileName);
        RejectLinkChain(coverage);
        RejectRegularFile(primaryReport);
        if (!Directory.Exists(coverage)) throw new InvalidDataException("Solution coverage output directory is missing.");
        var originalReport = PathUtils.PathUnder(coverage, "coverage-original.cobertura.xml");
        var retainedSupplement = PathUtils.PathUnder(coverage, "observation-coverage-supplement");
        var composedTemporary = PathUtils.PathUnder(coverage, ComposedTemporaryFileName);
        if (File.Exists(originalReport) || Directory.Exists(originalReport)
            || File.Exists(retainedSupplement) || Directory.Exists(retainedSupplement)
            || File.Exists(composedTemporary) || Directory.Exists(composedTemporary))
            throw new InvalidDataException("Observation coverage requires fresh supplement staging paths.");

        var primaryBytes = await ReadBoundedRegularFileAsync(primaryReport, MaximumReportBytes, cancellationToken).ConfigureAwait(false);
        var originalHash = Hash(primaryBytes);
        var originalReportFile = new ValidatedFile(ReportFileName, originalReport, originalHash, MaximumReportBytes);
        var baseline = ValidateReport(primaryBytes, root, ReportOrigin.ReportGenerator);
        File.Copy(primaryReport, originalReport, overwrite: false);
        await VerifyBoundedHashAsync(originalReportFile, cancellationToken).ConfigureAwait(false);

        Directory.CreateDirectory(retainedSupplement);
        var retainedSelector = PathUtils.PathUnder(retainedSupplement, BaselineSelector);
        Directory.CreateDirectory(retainedSelector);
        foreach (var (original, retained) in observationInput.GetRetainedFiles(retainedSelector))
        {
            File.Copy(original.Path, retained.Path, overwrite: false);
            await VerifyBoundedHashAsync(original, cancellationToken).ConfigureAwait(false);
            await VerifyBoundedHashAsync(retained, cancellationToken).ConfigureAwait(false);
        }

        var projectsRoot = PathUtils.PathUnder(coverage, CoverageProjectShard.DirectoryName);
        RejectLinkChain(projectsRoot);
        if (!Directory.Exists(projectsRoot)) throw new InvalidDataException("Canonical solution coverage project shards are missing.");
        var rawReports = ValidateCanonicalProjectReports(canonicalCoverageReports, projectsRoot);
        var rawReportFiles = new List<ValidatedFile>(rawReports.Count);
        foreach (var rawReport in rawReports)
            rawReportFiles.Add(new ValidatedFile(ReportFileName, rawReport,
                await HashBoundedRegularFileAsync(rawReport, MaximumReportBytes, cancellationToken).ConfigureAwait(false),
                MaximumReportBytes));

        var temporaryRoot = Path.GetFullPath(Path.GetTempPath());
        if (OperatingSystem.IsMacOS() && (temporaryRoot.StartsWith("/var/", StringComparison.Ordinal)
                || temporaryRoot.StartsWith("/tmp/", StringComparison.Ordinal)))
            temporaryRoot = "/private" + temporaryRoot;
        var scratchRoot = PathUtils.PathUnder(temporaryRoot, "appsurface-observation-merge-" + Guid.NewGuid().ToString("N"));
        var mergeSource = PathUtils.PathUnder(scratchRoot, "input");
        var mergeOutput = PathUtils.PathUnder(scratchRoot, "output");
        EnsureDisjoint(coverage, scratchRoot);
        EnsureDisjoint(input, scratchRoot);
        if (Directory.Exists(scratchRoot) || File.Exists(scratchRoot))
            throw new InvalidDataException("Observation coverage requires fresh raw-shard merge staging paths.");
        var scratchCreated = false;
        try
        {
            Directory.CreateDirectory(scratchRoot);
            scratchCreated = true;
            if (File.GetAttributes(scratchRoot).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("Observation merge scratch cannot be a symbolic link or reparse point.");
            var stagedReports = await StageMergeInputsAsync(mergeSource, rawReportFiles, observationInput.Report,
                cancellationToken).ConfigureAwait(false);

            var arguments = new[]
            {
                "coverage", "merge", "--source", mergeSource, "--output", mergeOutput, "--artifact-retention", "full",
            };
            await merge(coverageCliPath, arguments, cancellationToken).ConfigureAwait(false);

            await VerifyBoundedHashAsync(originalReportFile, cancellationToken).ConfigureAwait(false);
            ValidateSelectorInventory(input, run);
            if (!File.Exists(observationInput.Report.Path))
                throw new InvalidDataException("Observation selector report presence changed during merge.");
            ReadSelectorDirectory(observationInput.Directory);
            foreach (var (original, retained) in observationInput.GetRetainedFiles(retainedSelector))
            {
                await VerifyBoundedHashAsync(original, cancellationToken).ConfigureAwait(false);
                await VerifyBoundedHashAsync(retained, cancellationToken).ConfigureAwait(false);
            }
            foreach (var rawReport in rawReportFiles)
                await VerifyBoundedHashAsync(rawReport, cancellationToken).ConfigureAwait(false);
            foreach (var stagedReport in stagedReports)
                await VerifyBoundedHashAsync(stagedReport, cancellationToken).ConfigureAwait(false);

            await ValidateAndPromoteReportAsync(mergeOutput, root, coverage, baseline, replay,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (scratchCreated && Directory.Exists(scratchRoot))
            {
                if (File.GetAttributes(scratchRoot).HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidDataException("Observation merge scratch changed into a symbolic link or reparse point.");
                Directory.Delete(scratchRoot, recursive: true);
            }
        }
    }

    /// <summary>Stages the exact report inventory and verifies the copies before invoking the candidate CLI.</summary>
    private static async Task<IReadOnlyList<ValidatedFile>> StageMergeInputsAsync(string mergeSource,
        IReadOnlyList<ValidatedFile> rawReportFiles, ValidatedFile supplement, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(mergeSource);
        var stagedReports = new List<ValidatedFile>(rawReportFiles.Count + 1);
        for (var index = 0; index < rawReportFiles.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var shardDirectory = PathUtils.PathUnder(mergeSource, "project-" + index.ToString("D3", CultureInfo.InvariantCulture));
            Directory.CreateDirectory(shardDirectory);
            var rawReport = rawReportFiles[index];
            var stagedReport = rawReport with { Path = PathUtils.PathUnder(shardDirectory, rawReport.Name) };
            File.Copy(rawReport.Path, stagedReport.Path, overwrite: false);
            await VerifyBoundedHashAsync(stagedReport, cancellationToken).ConfigureAwait(false);
            stagedReports.Add(stagedReport);
        }
        cancellationToken.ThrowIfCancellationRequested();
        var observationDirectory = PathUtils.PathUnder(mergeSource, "observation-" + BaselineSelector);
        Directory.CreateDirectory(observationDirectory);
        var stagedSupplementReport = supplement with
        {
            Path = PathUtils.PathUnder(observationDirectory, supplement.Name),
        };
        File.Copy(supplement.Path, stagedSupplementReport.Path, overwrite: false);
        await VerifyBoundedHashAsync(supplement, cancellationToken).ConfigureAwait(false);
        await VerifyBoundedHashAsync(stagedSupplementReport, cancellationToken).ConfigureAwait(false);
        stagedReports.Add(stagedSupplementReport);

        var selectedBeforeMerge = Directory.EnumerateFiles(mergeSource, ReportFileName, SearchOption.AllDirectories)
            .Select(Path.GetFullPath).Order(StringComparer.Ordinal).ToArray();
        var expectedBeforeMerge = stagedReports.Select(report => Path.GetFullPath(report.Path)).Order(StringComparer.Ordinal).ToArray();
        if (selectedBeforeMerge.Length != stagedReports.Count
            || !selectedBeforeMerge.SequenceEqual(expectedBeforeMerge, StringComparer.Ordinal))
            throw new InvalidDataException("Raw-shard merge source contains an unexpected or missing Cobertura report.");
        foreach (var selected in selectedBeforeMerge) RejectRegularFile(selected);
        return stagedReports;
    }

    /// <summary>Checks the merged points and summary before replacing the collection's primary report.</summary>
    private static async Task ValidateAndPromoteReportAsync(string mergeOutput, string repositoryRoot, string coverage,
        ValidatedCoverage baseline, ValidatedCoverage replay,
        CancellationToken cancellationToken)
    {
        var mergedReport = PathUtils.PathUnder(mergeOutput, ReportFileName);
        var mergedBytes = await ReadBoundedRegularFileAsync(mergedReport, MaximumReportBytes, cancellationToken).ConfigureAwait(false);
        ValidatedCoverage composed;
        try
        {
            composed = ValidateReport(mergedBytes, repositoryRoot, ReportOrigin.ReportGenerator,
                preserveSummaryRejection: true);
        }
        catch (InconsistentCoberturaSummaryException exception)
        {
            var message = $"Observation coverage composition rejected ({exception.Rejection.Check}).";
            await WriteCompositionDiagnosticAsync(coverage, exception.Rejection, message).ConfigureAwait(false);
            throw new InvalidDataException(message, exception);
        }
        if (FindCompositionRejection(baseline, replay, composed) is { } rejection)
        {
            var message = $"Observation coverage composition rejected ({rejection.Check}).";
            await WriteCompositionDiagnosticAsync(coverage, rejection, message).ConfigureAwait(false);
            throw new InvalidDataException(message);
        }

        var composedTemporary = PathUtils.PathUnder(coverage, ComposedTemporaryFileName);
        var primaryReport = PathUtils.PathUnder(coverage, ReportFileName);
        await File.WriteAllBytesAsync(composedTemporary, composed.Bytes, cancellationToken).ConfigureAwait(false);
        File.Move(composedTemporary, primaryReport, overwrite: true);
        var promotedReport = new ValidatedFile(ReportFileName, primaryReport, Hash(composed.Bytes), MaximumReportBytes);
        await VerifyBoundedHashAsync(promotedReport, cancellationToken).ConfigureAwait(false);
    }

    private static async Task WriteCompositionDiagnosticAsync(string coverage, CompositionRejection rejection, string message)
    {
        try
        {
            var diagnosticPath = PathUtils.PathUnder(coverage, "observation-composition-diagnostic.json");
            await using var diagnostic = new FileStream(diagnosticPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await JsonSerializer.SerializeAsync(diagnostic, new
            {
                check = rejection.Check,
                expected = rejection.Expected,
                actual = rejection.Actual,
                line = rejection.Line,
                maximum = rejection.Maximum,
            }, cancellationToken: CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new InvalidDataException(message, error);
        }
    }

    private static void ValidateRun(IReadOnlyDictionary<string, string?> run)
    {
        if (run.Count != RunKeys.Length || RunKeys.Any(key => !run.TryGetValue(key, out var value)
                || string.IsNullOrWhiteSpace(value) || value.Length > 128))
            throw new InvalidDataException("Observation coverage requires complete workflow repository, run and attempt identity.");
        if (!IsPositiveDecimal(run["GITHUB_RUN_ID"]!) || !IsPositiveDecimal(run["GITHUB_RUN_ATTEMPT"]!))
            throw new InvalidDataException("Observation coverage workflow run ID and attempt must be positive ASCII decimal values.");
    }

    private static bool IsPositiveDecimal(string value) => value.Length > 0
        && value[0] is >= '1' and <= '9' && value.All(char.IsAsciiDigit);

    private static async Task<(ObservationInput Input, ValidatedCoverage Report)>
        ReadAndValidateInputAsync(string input,
        string repositoryRoot, SolutionCoverageIdentity identity, IReadOnlyDictionary<string, string?> run,
        CancellationToken cancellationToken)
    {
        ValidateSelectorInventory(input, run);
        cancellationToken.ThrowIfCancellationRequested();
        var directory = PathUtils.PathUnder(input, SelectorDirectoryName(run));
        var files = ReadSelectorDirectory(directory);
        var receiptBytes = await ReadBoundedRegularFileAsync(files.ReceiptPath, MaximumReceiptBytes, cancellationToken)
            .ConfigureAwait(false);
        var receipt = ParseReceipt(receiptBytes);
        var resultBytes = await ReadBoundedRegularFileAsync(files.ResultPath, MaximumResultBytes, cancellationToken)
            .ConfigureAwait(false);
        if (Hash(resultBytes) != receipt.ReplayResultSha256)
            throw new InvalidDataException("Observation replay result does not match its receipt hash.");

        var reportBytes = await ReadBoundedRegularFileAsync(files.ReportPath, MaximumReportBytes, cancellationToken)
            .ConfigureAwait(false);
        var reportFile = new ValidatedFile(ReportFileName, files.ReportPath, Hash(reportBytes), MaximumReportBytes);
        var report = ValidateReport(reportBytes, repositoryRoot, ReportOrigin.NativeReplay);
        ValidateReceipt(receipt, identity, run, reportFile.Sha256);
        ValidateResult(resultBytes, receipt);

        return (new ObservationInput(directory,
            new ValidatedFile(ReceiptFileName, files.ReceiptPath, Hash(receiptBytes), MaximumReceiptBytes),
            new ValidatedFile(ResultFileName, files.ResultPath, Hash(resultBytes), MaximumResultBytes), reportFile), report);
    }

    private static void ValidateSelectorInventory(string input, IReadOnlyDictionary<string, string?> run)
    {
        var entries = Directory.EnumerateFileSystemEntries(input).Take(2).ToArray();
        if (entries.Length != 1 || !string.Equals(Path.GetFileName(entries[0]), SelectorDirectoryName(run), StringComparison.Ordinal))
            throw new InvalidDataException("Observation coverage input must contain exactly the None selector directory.");
    }

    private static string SelectorDirectoryName(IReadOnlyDictionary<string, string?> run)
        => "observation-coverage-" + BaselineSelector + "-" + run["GITHUB_RUN_ID"] + "-" + run["GITHUB_RUN_ATTEMPT"];

    private static SelectorFiles ReadSelectorDirectory(string directory)
    {
        RejectLinkChain(directory);
        if (!Directory.Exists(directory) || (File.GetAttributes(directory) & FileAttributes.Directory) == 0)
            throw new InvalidDataException("Observation selector input must be an unlinked directory.");
        var entries = Directory.EnumerateFileSystemEntries(directory).Take(4).ToArray();
        var names = entries.Select(Path.GetFileName).ToHashSet(StringComparer.Ordinal);
        var required = new HashSet<string>([ReceiptFileName, ResultFileName], StringComparer.Ordinal);
        required.Add(ReportFileName);
        if (entries.Length != 3 || !names.SetEquals(required))
            throw new InvalidDataException("The None observation input must contain exactly its receipt, replay result and report.");

        return new SelectorFiles(PathUtils.PathUnder(directory, ReceiptFileName), PathUtils.PathUnder(directory, ResultFileName),
            PathUtils.PathUnder(directory, ReportFileName));
    }

    private static void EnsureDisjoint(string input, string output)
    {
        static bool Contains(string parent, string candidate) =>
            candidate.Equals(parent, StringComparison.Ordinal)
            || candidate.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.Ordinal);

        if (Contains(input, output) || Contains(output, input))
            throw new InvalidDataException("Observation coverage input and collection output must be disjoint.");
    }

    private static void RejectLinkChain(string path)
    {
        try
        {
            for (var current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
                if (File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidDataException("Observation coverage paths cannot contain symbolic links or reparse points.");
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new InvalidDataException("Observation coverage input path is missing.", exception);
        }
    }

    private static void RejectRegularFile(string path)
    {
        RejectLinkChain(path);
        if (!File.Exists(path) || (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new InvalidDataException("Solution coverage report must be a regular unlinked file.");
    }

    private static async Task VerifyBoundedHashAsync(ValidatedFile file, CancellationToken cancellationToken)
    {
        var actual = await HashBoundedRegularFileAsync(file.Path, file.MaximumBytes, cancellationToken).ConfigureAwait(false);
        if (actual != file.Sha256) throw new InvalidDataException("Observation coverage staging bytes changed during merge.");
    }

    private static IReadOnlyList<string> ValidateCanonicalProjectReports(IReadOnlyList<string> reports, string projectsRoot)
    {
        if (reports is null || reports.Count == 0)
            throw new InvalidDataException("Raw solution coverage must contain the exact timings-attested project reports.");

        var selected = new HashSet<string>(StringComparer.Ordinal);
        foreach (var requested in reports)
        {
            if (!Path.IsPathFullyQualified(requested))
                throw new InvalidDataException("Timings-attested raw coverage paths must be absolute after resolution.");
            var fullPath = Path.GetFullPath(requested);
            var relative = Path.GetRelativePath(projectsRoot, fullPath);
            var parts = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
            if (Path.IsPathRooted(relative) || parts.Length != 2
                || parts[1] != ReportFileName || !CoverageProjectShard.IsSafeSlug(parts[0])
                || !IsWithin(projectsRoot, fullPath) || !selected.Add(fullPath))
                throw new InvalidDataException("Timings-attested raw coverage paths must be unique canonical project shards under coverage/projects.");
            RejectRegularFile(fullPath);
        }

        var discovered = Directory.EnumerateFiles(projectsRoot, ReportFileName, SearchOption.AllDirectories)
            .Select(Path.GetFullPath).Order(StringComparer.Ordinal).ToArray();
        var expected = selected.Order(StringComparer.Ordinal).ToArray();
        if (discovered.Length != reports.Count || !discovered.SequenceEqual(expected, StringComparer.Ordinal))
            throw new InvalidDataException("Coverage project tree does not contain exactly the timings-attested raw reports.");
        return expected;
    }

    private static CoberturaSummary ReadSummary(XElement root)
    {
        static long ReadCount(XElement root, string name)
        {
            if (!long.TryParse(root.Attribute(name)?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value < 0)
                throw new InvalidDataException("Cobertura report summary contains invalid counts.");
            return value;
        }

        var summary = new CoberturaSummary(ReadCount(root, "lines-covered"), ReadCount(root, "lines-valid"),
            ReadCount(root, "branches-covered"), ReadCount(root, "branches-valid"));
        if (summary.LinesValid == 0)
            throw new InconsistentCoberturaSummaryException(
                "Cobertura report summary counts are inconsistent.", new("summary-lines-valid", 1, 0));
        if (summary.LinesCovered > summary.LinesValid)
            throw new InconsistentCoberturaSummaryException("Cobertura report summary counts are inconsistent.",
                new("summary-lines-covered", summary.LinesValid, summary.LinesCovered));
        if (summary.BranchesCovered > summary.BranchesValid)
            throw new InconsistentCoberturaSummaryException("Cobertura report summary counts are inconsistent.",
                new("summary-branches-covered", summary.BranchesValid, summary.BranchesCovered));
        return summary;
    }

    private static Dictionary<SourceLine, ExpectedLineCoverage> ExpectedPoints(
        IReadOnlyDictionary<SourceLine, LineCoverage> baseline, IReadOnlyDictionary<SourceLine, LineCoverage> replay)
    {
        var expected = new Dictionary<SourceLine, ExpectedLineCoverage>(baseline.Count);
        foreach (var line in replay.Keys.Union(baseline.Keys))
        {
            var original = baseline.GetValueOrDefault(line);
            var measured = replay.GetValueOrDefault(line);
            // ReportGenerator repeats a local function's branch row under the enclosing method.
            // Coverlet has one class row and one identical method row. Count that observation once
            // for each baseline row only when all copies have the same number of valid branches.
            var mirrors = original.Mirrors is { Count: > 1 } methods && measured.Mirrors is { Count: 1 }
                && original.BranchesValid / (methods.Count + 1) == measured.BranchesValid / 2 ? methods : null;
            var replayHits = mirrors is null ? measured.BranchesCovered
                : checked(measured.BranchesCovered / 2 * (mirrors.Count + 1));
            // Builds for different selectors can expose different branches at the same source line.
            // Repeating a line across reports does not increase the number of measured points.
            expected[line] = new ExpectedLineCoverage(original.Hit || measured.Hit,
                Math.Max(original.BranchesCovered, replayHits), (long)original.BranchesCovered + replayHits,
                Math.Max(original.BranchesValid, measured.BranchesValid), mirrors);
        }
        return expected;
    }

    private static CompositionRejection? FindCompositionRejection(ValidatedCoverage baseline, ValidatedCoverage replay,
        ValidatedCoverage composed)
    {
        var expected = ExpectedPoints(baseline.Points, replay.Points);
        if (FindPointRejection(expected, composed.Points, "") is { } rejection)
            return rejection;
        var expectedGatePoints = ExpectedPoints(baseline.GatePoints, replay.GatePoints);
        if (FindPointRejection(expectedGatePoints, composed.GatePoints, "gate-") is { } gateRejection)
            return gateRejection;

        var addedLineHits = 0L;
        var addedBranches = 0L;
        var addedBranchHits = 0L;
        foreach (var (line, point) in expected)
        {
            var actual = composed.Points[line];
            var original = baseline.Points.GetValueOrDefault(line);
            if (actual.Hit && !original.Hit) addedLineHits++;
            addedBranches += actual.BranchesValid - original.BranchesValid;
            addedBranchHits += actual.BranchesCovered - original.BranchesCovered;
        }

        var expectedSummary = new CoberturaSummary(baseline.Summary.LinesCovered + addedLineHits,
            baseline.Summary.LinesValid + (expected.Count - baseline.Points.Count),
            baseline.Summary.BranchesCovered + addedBranchHits, baseline.Summary.BranchesValid + addedBranches);
        var actualSummary = composed.Summary;
        if (actualSummary.LinesValid != expectedSummary.LinesValid)
            return new("summary-lines-valid", expectedSummary.LinesValid, actualSummary.LinesValid);
        if (actualSummary.BranchesValid != expectedSummary.BranchesValid)
            return new("summary-branches-valid", expectedSummary.BranchesValid, actualSummary.BranchesValid);
        if (actualSummary.LinesCovered != expectedSummary.LinesCovered)
            return new("summary-lines-covered", expectedSummary.LinesCovered, actualSummary.LinesCovered);
        if (actualSummary.BranchesCovered != expectedSummary.BranchesCovered)
            return new("summary-branches-covered", expectedSummary.BranchesCovered, actualSummary.BranchesCovered);
        return null;
    }

    private static CompositionRejection? FindPointRejection(
        IReadOnlyDictionary<SourceLine, ExpectedLineCoverage> expected,
        IReadOnlyDictionary<SourceLine, LineCoverage> actual, string prefix)
    {
        if (expected.Count != actual.Count)
            return new(prefix + "source-point-count", expected.Count, actual.Count);
        foreach (var (line, point) in expected)
        {
            if (!actual.TryGetValue(line, out var observed))
                return new(prefix + "missing-source-point", 1, 0, line.Number);
            if (observed.Hit != point.Hit)
                return new(prefix + "source-line-hit", point.Hit ? 1 : 0, observed.Hit ? 1 : 0, line.Number);
            if (observed.BranchesValid != point.BranchesValid)
                return new(prefix + "branch-denominator", point.BranchesValid, observed.BranchesValid, line.Number);
            if (point.Mirrors is { } mirrors && (observed.Mirrors is null || !mirrors.SetEquals(observed.Mirrors)))
                return new(prefix + "method-projection", mirrors.Count, observed.Mirrors?.Count(mirrors.Contains) ?? 0, line.Number);
            if (observed.BranchesCovered < point.MinimumCoveredBranches
                || observed.BranchesCovered > point.TotalReportedBranchHits)
                return new(prefix + "branch-hits-out-of-range", point.MinimumCoveredBranches, observed.BranchesCovered,
                    line.Number, Math.Min(point.TotalReportedBranchHits, point.BranchesValid));
        }
        return null;
    }

    private static async Task<byte[]> ReadBoundedRegularFileAsync(string path, int maximumBytes, CancellationToken cancellationToken)
    {
        RejectRegularFile(path);
        var length = new FileInfo(path).Length;
        if (length is <= 0 || length > maximumBytes)
            throw new InvalidDataException("Observation coverage input file is empty or exceeds its size bound.");
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length != length) throw new InvalidDataException("Observation coverage input changed while it was opened.");
        var bytes = new byte[checked((int)length)];
        await stream.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
        if (stream.ReadByte() != -1 || stream.Length != length)
            throw new InvalidDataException("Observation coverage input changed while it was read.");
        return bytes;
    }

    private static ObservationReceipt ParseReceipt(byte[] bytes)
    {
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 2 });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Observation coverage receipt must be an object.");
        var fields = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in root.EnumerateObject())
            if (!fields.Add(property.Name)) throw new InvalidDataException("Observation coverage receipt contains a duplicate property.");
        if (fields.Count != ReceiptFields.Length || !fields.SetEquals(ReceiptFields))
            throw new InvalidDataException("Observation coverage receipt has an unknown or missing property.");
        if (root.GetProperty("schemaVersion").ValueKind != JsonValueKind.Number
            || !root.GetProperty("schemaVersion").TryGetInt32(out var version) || version != 2)
            throw new InvalidDataException("Observation coverage receipt schema version is unsupported.");
        string ReadString(string name)
        {
            var value = root.GetProperty(name);
            if (value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
                throw new InvalidDataException("Observation coverage receipt contains an invalid string field.");
            return value.GetString()!;
        }
        var reportHashElement = root.GetProperty("reportSha256");
        var reportSha256 = reportHashElement.ValueKind switch
        {
            JsonValueKind.Null => null,
            JsonValueKind.String => reportHashElement.GetString(),
            _ => throw new InvalidDataException("Observation coverage receipt contains an invalid report hash."),
        };
        var receipt = new ObservationReceipt(ReadString("selector"), ReadString("commit"), ReadString("tree"),
            ReadString("sdk"), ReadString("repository"), ReadString("runId"), ReadString("runAttempt"),
            ReadString("sourceCaptureSha256"), ReadString("replayResultSha256"), reportSha256);
        if ((receipt.ReportSha256 is { } report && !IsLowercaseSha256(report))
            || !IsLowercaseSha256(receipt.SourceCaptureSha256) || !IsLowercaseSha256(receipt.ReplayResultSha256))
            throw new InvalidDataException("Observation coverage receipt hashes must be lowercase SHA-256.");
        return receipt;
    }

    private static void ValidateReceipt(ObservationReceipt receipt, SolutionCoverageIdentity identity,
        IReadOnlyDictionary<string, string?> run, string actualReportSha256)
    {
        if (receipt.Selector != BaselineSelector || receipt.Commit != identity.Commit || receipt.Tree != identity.Tree || receipt.Sdk != RequiredSdk
            || receipt.Repository != run["GITHUB_REPOSITORY"] || receipt.RunId != run["GITHUB_RUN_ID"]
            || receipt.RunAttempt != run["GITHUB_RUN_ATTEMPT"] || receipt.ReportSha256 != actualReportSha256)
            throw new InvalidDataException("Observation coverage receipt is stale or does not match this workflow attempt and report.");
    }

    private static void ValidateResult(byte[] bytes, ObservationReceipt receipt)
    {
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 8 });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Observation replay result must be an object.");
        var fields = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in root.EnumerateObject())
            if (!fields.Add(property.Name)) throw new InvalidDataException("Observation replay result contains a duplicate property.");
        if (!fields.SetEquals(ResultFields))
            throw new InvalidDataException("Observation replay result has an unknown or missing property.");

        string ReadString(string name)
        {
            var value = root.GetProperty(name);
            if (value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
                throw new InvalidDataException("Observation replay result contains an invalid string field.");
            return value.GetString()!;
        }

        if (ReadString("schema") != "issue779-checkpoint1-result-v1"
            || ReadString("source") != receipt.Commit
            || ReadString("source_capture_sha256") != receipt.SourceCaptureSha256
            || ReadString("selector") != BaselineSelector
            || !IsLowercaseSha256(ReadString("build_receipt_sha256"))
            || !IsLowercaseSha256(ReadString("plan_sha256"))
            || root.GetProperty("exit").ValueKind != JsonValueKind.Number
            || !root.GetProperty("exit").TryGetInt32(out var exit) || exit != 0
            || root.GetProperty("skipped").ValueKind != JsonValueKind.Number
            || !root.GetProperty("skipped").TryGetInt32(out var skipped) || skipped != 0
            || root.GetProperty("native_acceptance").ValueKind != JsonValueKind.False)
            throw new InvalidDataException("Observation replay result is not a successful selector-bound measurement.");

        string[] expectedCases = ["N01", "N02", "N03"];
        var cases = root.GetProperty("cases");
        if (cases.ValueKind != JsonValueKind.Array || cases.GetArrayLength() != expectedCases.Length)
            throw new InvalidDataException("Observation replay result has an invalid selector case set.");
        for (var index = 0; index < expectedCases.Length; index++)
        {
            var item = cases[index];
            if (item.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Observation replay result contains an invalid case record.");
            var caseFields = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in item.EnumerateObject())
                if (!caseFields.Add(property.Name)) throw new InvalidDataException("Observation replay result contains a duplicate case property.");
            if (!caseFields.SetEquals(ResultCaseFields))
                throw new InvalidDataException("Observation replay result contains an unknown or missing case field.");
            var caseName = item.GetProperty("case");
            var procedureHash = item.GetProperty("procedure_sha256");
            var evidenceHash = item.GetProperty("evidence_sha256");
            if (caseName.ValueKind != JsonValueKind.String
                || caseName.GetString() != expectedCases[index]
                || item.GetProperty("passed").ValueKind != JsonValueKind.True
                || item.GetProperty("skipped").ValueKind != JsonValueKind.False
                || procedureHash.ValueKind != JsonValueKind.String
                || !IsLowercaseSha256(procedureHash.GetString() ?? "")
                || evidenceHash.ValueKind != JsonValueKind.String
                || !IsLowercaseSha256(evidenceHash.GetString() ?? ""))
                throw new InvalidDataException("Observation replay result contains an unsuccessful or unbound case record.");
        }
    }

    private static bool IsLowercaseSha256(string value) => value.Length == 64
        && value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static ValidatedCoverage ValidateReport(byte[] bytes, string repositoryRoot, ReportOrigin origin,
        bool preserveSummaryRejection = false)
    {
        var validatedBytes = origin == ReportOrigin.ReportGenerator ? RemoveKnownReportGeneratorDoctype(bytes) : bytes;
        XDocument document;
        try
        {
            using var input = new MemoryStream(validatedBytes, writable: false);
            using var reader = XmlReader.Create(input, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = MaximumReportBytes,
            });
            document = XDocument.Load(reader, LoadOptions.None);
        }
        catch (XmlException exception)
        {
            throw new InvalidDataException("Observation coverage report is not safe Cobertura XML.", exception);
        }

        if (document.DocumentType is not null || document.DescendantNodes().OfType<XProcessingInstruction>().Any())
            throw new InvalidDataException("Observation coverage report cannot contain a DTD or processing instruction.");
        foreach (var element in document.Descendants())
        {
            if (element.Name.LocalName.Equals("include", StringComparison.OrdinalIgnoreCase)
                || element.Name.NamespaceName.Contains("xinclude", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Observation coverage report cannot include external XML resources.");
            foreach (var attribute in element.Attributes())
                if (attribute.Name.LocalName is "href" or "schemaLocation" or "noNamespaceSchemaLocation"
                    || ContainsExternalUri(attribute.Value))
                    throw new InvalidDataException("Observation coverage report cannot reference external resources.");
            if (element.Name.LocalName == "source" && ContainsExternalUri(element.Value))
                throw new InvalidDataException("Observation coverage source paths cannot be external URIs.");
        }

        var root = document.Root;
        if (root?.Name != "coverage")
            throw new InvalidDataException("Observation coverage report root must be Cobertura coverage.");
        var sources = root.Elements("sources").Elements("source")
            .Select(source => source.Value.Trim()).Where(source => source.Length > 0).ToArray();
        foreach (var source in sources)
        {
            var sourcePath = Path.IsPathFullyQualified(source) ? Path.GetFullPath(source) : Path.GetFullPath(source, repositoryRoot);
            if (!IsWithin(repositoryRoot, sourcePath))
                throw new InvalidDataException("Observation coverage source roots must remain in the current checkout.");
        }

        var packages = root.Elements("packages").Elements("package").ToArray();
        if (origin == ReportOrigin.NativeReplay)
        {
            var expectedPackages = new HashSet<string>([SupervisionModule, QualificationModule], StringComparer.Ordinal);
            var packageNames = packages.Select(package => package.Attribute("name")?.Value ?? string.Empty).ToArray();
            if (packages.Length != expectedPackages.Count
                || !expectedPackages.SetEquals(packageNames))
                throw new InvalidDataException("Observation coverage selector report must contain its exact module package inventory.");
        }

        if (!packages.Elements("classes").Elements("class").Any())
            throw new InvalidDataException("Observation coverage report contains no class observations.");
        var points = new Dictionary<SourceLine, LineCoverage>();
        var gatePoints = new Dictionary<SourceLine, LineCoverage>();
        foreach (var package in packages)
        {
            var isQualificationReplay = origin == ReportOrigin.NativeReplay
                && package.Attribute("name")?.Value == QualificationModule;
            var packageHasHit = false;
            var packageHasAuthenticatedStateMachineHit = false;
            foreach (var coverageClass in package.Elements("classes").Elements("class"))
            {
                var className = coverageClass.Attribute("name")?.Value;
                if (origin == ReportOrigin.NativeReplay && !(isQualificationReplay
                        ? IsQualificationExecutionClass(className)
                        : IsSupervisionClass(className)))
                    throw new InvalidDataException("Observation coverage class falls outside its native replay module scope.");
                var filename = coverageClass.Attribute("filename")?.Value;
                if (string.IsNullOrWhiteSpace(filename)) throw new InvalidDataException("Observation coverage class is missing its source filename.");
                var sourcePath = origin == ReportOrigin.NativeReplay
                    ? isQualificationReplay
                        ? ResolveQualificationFilename(filename, sources, repositoryRoot)
                        : ResolveSupervisionFilename(filename, sources, repositoryRoot)
                    : Path.GetFullPath(filename, repositoryRoot);
                var isAuthenticatedStateMachine = isQualificationReplay && IsAuthenticatedStateMachine(className);
                foreach (var line in coverageClass.Elements("lines").Elements("line"))
                {
                    var (number, hits) = ReadLineObservation(line);
                    var (branchesCovered, branchesValid) = ReadBranches(line);
                    packageHasHit |= hits > 0;
                    packageHasAuthenticatedStateMachineHit |= hits > 0 && isAuthenticatedStateMachine;
                    IncludeReportLine(points, sourcePath, number, hits, branchesCovered, branchesValid);
                    IncludeReportLine(gatePoints, sourcePath, number, hits, branchesCovered, branchesValid,
                        trackMirrors: package.Attribute("name")?.Value is SupervisionModule or QualificationModule);
                }

                foreach (var method in coverageClass.Elements("methods").Elements("method"))
                {
                    var identity = new MethodIdentity(className, method.Attribute("name")?.Value, method.Attribute("signature")?.Value);
                    foreach (var line in method.Elements("lines").Elements("line"))
                    {
                        var (number, hits) = ReadLineObservation(line);
                        var (branchesCovered, branchesValid) = ReadBranches(line);
                        IncludeReportLine(gatePoints, sourcePath, number, hits, branchesCovered, branchesValid, method: identity);
                    }
                }
            }
            if (origin == ReportOrigin.NativeReplay && !packageHasHit)
                throw new InvalidDataException("Observation coverage report contains a module with no observed source lines.");
            if (isQualificationReplay && !packageHasAuthenticatedStateMachineHit)
                throw new InvalidDataException("Observation coverage Qualification package contains no hits from the authenticated worker execution.");
        }
        if (!points.Values.Any(point => point.Hit))
            throw new InvalidDataException("Observation coverage report contains no observed source lines.");
        CoberturaSummary summary;
        try { summary = ReadSummary(root); }
        catch (InconsistentCoberturaSummaryException exception) when (!preserveSummaryRejection)
        {
            throw new InvalidDataException(exception.Message, exception);
        }
        return new ValidatedCoverage(validatedBytes, summary, points, gatePoints);
    }

    private static void IncludeReportLine(Dictionary<SourceLine, LineCoverage> points, string sourcePath,
        int number, int hits, int branchesCovered, int branchesValid, bool trackMirrors = false, MethodIdentity? method = null)
    {
        var key = new SourceLine(sourcePath, number);
        var exists = points.TryGetValue(key, out var previous);
        // A second class row, duplicate method, or differing observation disqualifies the projection.
        // All rows still contribute to the gate totals, including rows ineligible for projection.
        HashSet<MethodIdentity>? mirrors = !exists && trackMirrors && branchesValid > 0 ? [] : null;
        if (previous.Mirrors is { } rows && method is { ClassName.Length: > 0, Name.Length: > 0, Signature.Length: > 0 } identity
            && previous.Hit == (hits > 0) && previous.BranchesValid == (rows.Count + 1L) * branchesValid
            && previous.BranchesCovered == (rows.Count + 1L) * branchesCovered && rows.Add(identity))
            mirrors = rows;
        points[key] = new LineCoverage(previous.Hit || hits > 0,
            checked(previous.BranchesCovered + branchesCovered), checked(previous.BranchesValid + branchesValid), mirrors);
    }

    private static (int Number, int Hits) ReadLineObservation(XElement line)
    {
        if (!int.TryParse(line.Attribute("number")?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            || number <= 0
            || !int.TryParse(line.Attribute("hits")?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var hits)
            || hits < 0)
            throw new InvalidDataException("Observation coverage report contains an invalid line observation.");

        return (number, hits);
    }

    private static (int Covered, int Valid) ReadBranches(XElement line)
    {
        var condition = line.Attribute("condition-coverage");
        if (condition is null && line.Attribute("branch")?.Value != "true")
            return (0, 0);

        var value = (condition?.Value).AsSpan();
        var start = value.IndexOf(" (", StringComparison.Ordinal) + 2;
        var separator = value.IndexOf('/');
        if (start > 1 && separator > start && separator < value.Length - 2 && value[^1] == ')'
            && int.TryParse(value[start..separator], NumberStyles.None, CultureInfo.InvariantCulture, out var covered)
            && int.TryParse(value[(separator + 1)..^1], NumberStyles.None, CultureInfo.InvariantCulture, out var valid)
            && valid > 0 && covered <= valid)
            return (covered, valid);
        throw new InvalidDataException("Observation coverage report contains an invalid branch observation.");
    }

    private static byte[] RemoveKnownReportGeneratorDoctype(byte[] bytes)
    {
        var marker = Encoding.ASCII.GetBytes("<!DOCTYPE");
        var first = bytes.AsSpan().IndexOf(marker);
        if (first < 0) return bytes;
        if (bytes.AsSpan(first + marker.Length).IndexOf(marker) >= 0)
            throw new InvalidDataException("Merged coverage report contains an unexpected DTD declaration.");
        var end = Array.IndexOf(bytes, (byte)'>', first);
        if (end < 0 || Encoding.ASCII.GetString(bytes, first, end - first + 1) != ReportGeneratorDoctype)
            throw new InvalidDataException("Merged coverage report contains an unrecognized DTD declaration.");
        var remainingLength = bytes.Length - (end - first + 1);
        var sanitized = new byte[remainingLength];
        Buffer.BlockCopy(bytes, 0, sanitized, 0, first);
        Buffer.BlockCopy(bytes, end + 1, sanitized, first, bytes.Length - end - 1);
        return sanitized;
    }

    private static string ResolveSupervisionFilename(string filename, IReadOnlyList<string> sources, string repositoryRoot)
    {
        return ResolveCandidateFilename(filename, sources, repositoryRoot,
            candidate => Path.GetRelativePath(repositoryRoot, candidate).Replace('\\', '/').StartsWith(SupervisionSourcePrefix, StringComparison.Ordinal),
            "Observation coverage must identify one existing Supervision candidate source file per class.");
    }

    private static string ResolveQualificationFilename(string filename, IReadOnlyList<string> sources, string repositoryRoot)
    {
        var exactPath = Path.GetFullPath(PathUtils.PathUnder(repositoryRoot, "tools", QualificationModule,
            QualificationSourceFile));
        if (!File.Exists(exactPath))
            throw new InvalidDataException("Observation coverage must identify the existing Qualification candidate source file.");
        RejectLinkChain(exactPath);

        return ResolveCandidateFilename(filename, sources, repositoryRoot,
            candidate => string.Equals(candidate, exactPath, StringComparison.Ordinal),
            "Observation coverage must identify the exact Qualification candidate source file per class.");
    }

    private static string ResolveCandidateFilename(string filename, IReadOnlyList<string> sources, string repositoryRoot,
        Func<string, bool> isAllowed, string diagnostic)
    {
        var candidates = new List<string>();
        if (Path.IsPathFullyQualified(filename))
            candidates.Add(Path.GetFullPath(filename));
        else if (sources.Count == 0)
            candidates.Add(Path.GetFullPath(filename, repositoryRoot));
        else
        {
            foreach (var source in sources)
            {
                var sourceRoot = Path.IsPathFullyQualified(source) ? Path.GetFullPath(source) : Path.GetFullPath(source, repositoryRoot);
                candidates.Add(Path.GetFullPath(filename, sourceRoot));
            }
        }

        var existing = candidates.Where(File.Exists).Distinct(StringComparer.Ordinal).ToArray();
        if (existing.Length != 1 || !IsWithin(repositoryRoot, existing[0]) || !isAllowed(existing[0]))
            throw new InvalidDataException(diagnostic);
        return existing[0];
    }

    private static bool IsSupervisionClass(string? className) => className is not null
        && (className.StartsWith(SupervisionModule + ".", StringComparison.Ordinal)
            || className.StartsWith(WorkerContractsNamespace + ".", StringComparison.Ordinal));

    private static bool IsQualificationExecutionClass(string? className) =>
        className == QualificationExecutionClass
        || className is not null && className.StartsWith(QualificationExecutionClass + "/<", StringComparison.Ordinal);

    private static bool IsAuthenticatedStateMachine(string? className)
    {
        if (className is null || !className.StartsWith(QualificationAuthenticatedStateMachinePrefix, StringComparison.Ordinal))
            return false;

        var suffix = className.AsSpan(QualificationAuthenticatedStateMachinePrefix.Length);
        if (suffix.Length == 0) return false;
        foreach (var character in suffix)
            if (character is < '0' or > '9') return false;
        return true;
    }

    private static bool ContainsExternalUri(string value)
    {
        var candidate = value.Trim();
        if (candidate.StartsWith("//", StringComparison.Ordinal) || candidate.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            return true;
        if (Path.IsPathFullyQualified(candidate)) return false;
        return Uri.TryCreate(candidate, UriKind.Absolute, out var uri) && !uri.IsFile;
    }

    private static bool IsWithin(string root, string candidate)
    {
        var relative = Path.GetRelativePath(root, candidate);
        return !Path.IsPathRooted(relative) && relative != ".."
            && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static async Task<string> HashBoundedRegularFileAsync(string path, int maximumBytes, CancellationToken cancellationToken)
    {
        RejectRegularFile(path);
        var length = new FileInfo(path).Length;
        if (length is <= 0 || length > maximumBytes)
            throw new InvalidDataException("Canonical raw coverage report is empty or exceeds its size bound.");
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (input.Length != length) throw new InvalidDataException("Canonical raw coverage report changed while it was opened.");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        var bytesRemaining = length;
        while (bytesRemaining > 0)
        {
            var bytesToRead = (int)Math.Min(buffer.Length, bytesRemaining);
            try
            {
                await input.ReadExactlyAsync(buffer.AsMemory(0, bytesToRead), cancellationToken).ConfigureAwait(false);
            }
            catch (EndOfStreamException error)
            {
                throw new InvalidDataException("Canonical raw coverage report changed while it was read.", error);
            }
            hash.AppendData(buffer, 0, bytesToRead);
            bytesRemaining -= bytesToRead;
        }
        var extraBytesRead = await input.ReadAsync(buffer.AsMemory(0, 1), cancellationToken).ConfigureAwait(false);
        var finalLength = input.Length;
        if (extraBytesRead != 0 || finalLength != length)
            throw new InvalidDataException("Canonical raw coverage report changed while it was read.");
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private enum ReportOrigin
    {
        NativeReplay,
        ReportGenerator,
    }

    private sealed record CoberturaSummary(long LinesCovered, long LinesValid, long BranchesCovered, long BranchesValid);

    private sealed record CompositionRejection(string Check, long Expected, long Actual, int? Line = null, long? Maximum = null);

    private sealed class InconsistentCoberturaSummaryException(string message, CompositionRejection rejection)
        : Exception(message)
    {
        internal CompositionRejection Rejection { get; } = rejection;
    }

    private readonly record struct SourceLine(string Path, int Number);

    private readonly record struct MethodIdentity(string? ClassName, string? Name, string? Signature);

    private readonly record struct LineCoverage(bool Hit, int BranchesCovered, int BranchesValid,
        HashSet<MethodIdentity>? Mirrors);

    // ReportGenerator retains branch counts but not branch identities. A composed count can include
    // complementary hits, bounded by the valid branches and the total number of hits reported by the inputs.
    private readonly record struct ExpectedLineCoverage(bool Hit, int MinimumCoveredBranches, long TotalReportedBranchHits,
        int BranchesValid, HashSet<MethodIdentity>? Mirrors);

    private sealed record ValidatedCoverage(byte[] Bytes, CoberturaSummary Summary, Dictionary<SourceLine, LineCoverage> Points,
        Dictionary<SourceLine, LineCoverage> GatePoints);

    private sealed record SelectorFiles(string ReceiptPath, string ResultPath, string ReportPath);

    private sealed record ValidatedFile(string Name, string Path, string Sha256, int MaximumBytes);

    private sealed record ObservationInput(string Directory, ValidatedFile Receipt, ValidatedFile Result,
        ValidatedFile Report)
    {
        /// <summary>Pairs the validated inputs with their retained paths and original hash and size limits.</summary>
        internal IEnumerable<(ValidatedFile Original, ValidatedFile Retained)> GetRetainedFiles(string retainedDirectory)
        {
            yield return Pair(Receipt);
            yield return Pair(Result);
            yield return Pair(Report);

            (ValidatedFile Original, ValidatedFile Retained) Pair(ValidatedFile file)
                => (file, file with { Path = PathUtils.PathUnder(retainedDirectory, file.Name) });
        }
    }

    private sealed record ObservationReceipt(string Selector, string Commit, string Tree, string Sdk, string Repository,
        string RunId, string RunAttempt, string SourceCaptureSha256, string ReplayResultSha256, string? ReportSha256);
}
