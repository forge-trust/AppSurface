using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.Evidence.Aspire;
using static ForgeTrust.AppSurface.Evidence.Validation.ObservationCoberturaReader;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Identifies the same replay for collection preflight and post-collection composition.</summary>
/// <param name="InputDirectory">Absolute location of the downloaded same-attempt artifacts.</param>
/// <param name="RepositoryRoot">Absolute checkout root matching the workflow workspace.</param>
/// <param name="CoverageDirectory">Absolute collection output, disjoint from the replay inputs.</param>
/// <param name="Identity">The checked-out commit, tree and SDK.</param>
/// <param name="ReplayContext">The current runner and attempt, even for an earlier selected collection.</param>
/// <param name="CoverageCliPath">Absolute path to the installed candidate CLI.</param>
/// <remarks>Contains no validation result. Each pass must recheck the files on disk.</remarks>
internal sealed record ObservationReplayRequest(string InputDirectory, string RepositoryRoot, string CoverageDirectory,
    SolutionCoverageIdentity Identity, ObservationCoverageSupplement.ReplayContext ReplayContext, string CoverageCliPath);

/// <summary>Validates and merges the same-attempt Observation coverage supplement used by CI collection.</summary>
internal static class ObservationCoverageSupplement
{
    internal const string RequiredSdk = "10.0.402";
    internal const string ReportFileName = CoverageProjectShard.ReportFileName;
    internal const string ReceiptFileName = "receipt.json";
    internal const string ResultFileName = "result.json";
    private const int MaximumReceiptBytes = 4096;
    private const int MaximumResultBytes = 64 * 1024;
    private const int FileBufferBytes = 64 * 1024;
    private const string BaselineSelector = "None";
    private const string ComposedTemporaryFileName = "coverage-composed.tmp";
    private const string RawReportDescription = "Canonical raw coverage report";
    private const string ReceiptDescription = "Observation coverage receipt";
    private const string ResultDescription = "Observation replay result";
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
    /// If composition and scratch cleanup both fail, the cleanup diagnostic takes priority and the
    /// inner aggregate retains both exceptions in cleanup-first order.
    /// </remarks>
    internal static async Task ComposeAsync(ObservationReplayRequest request, IReadOnlyList<string> canonicalCoverageReports,
        Func<string, IReadOnlyList<string>, CancellationToken, Task> merge, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(merge);
        var (observationInput, replay) = await ValidateReplayAsync(request, cancellationToken).ConfigureAwait(false);
        var root = Path.GetFullPath(request.RepositoryRoot);
        var input = Path.GetFullPath(request.InputDirectory);
        var coverage = Path.GetFullPath(request.CoverageDirectory);
        var run = request.ReplayContext.CurrentRun;

        var primaryReport = PathUtils.PathUnder(coverage, ReportFileName);
        CoveragePaths.RejectObservationLinks(coverage);
        RequireRegularUnlinkedFile(primaryReport);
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
        var originalReportFile = new ValidatedFile(ReportFileName, originalReport, originalHash, MaximumReportBytes,
            "Original solution coverage report");
        var baseline = ObservationCoberturaReader.Read(primaryBytes, root, ReportOrigin.ReportGenerator);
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
        CoveragePaths.RejectObservationLinks(projectsRoot);
        if (!Directory.Exists(projectsRoot)) throw new InvalidDataException("Canonical solution coverage project shards are missing.");
        var rawReports = ValidateCanonicalProjectReports(canonicalCoverageReports, projectsRoot);
        var rawReportFiles = new List<ValidatedFile>(rawReports.Count);
        foreach (var rawReport in rawReports)
        {
            var digest = await HashBoundedRegularFileAsync(rawReport, MaximumReportBytes, RawReportDescription,
                cancellationToken).ConfigureAwait(false);
            rawReportFiles.Add(new ValidatedFile(ReportFileName, rawReport, digest, MaximumReportBytes, RawReportDescription));
        }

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
        Exception? compositionFailure = null;
        Directory.CreateDirectory(scratchRoot);
        try
        {
            if (File.GetAttributes(scratchRoot).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("Observation merge scratch cannot be a symbolic link or reparse point.");
            var stagedReports = await StageMergeInputsAsync(mergeSource, rawReportFiles, observationInput.Report,
                cancellationToken).ConfigureAwait(false);

            var arguments = new[]
            {
                "coverage", "merge", "--source", mergeSource, "--output", mergeOutput, "--artifact-retention", "full",
            };
            await merge(request.CoverageCliPath, arguments, cancellationToken).ConfigureAwait(false);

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
        catch (Exception failure) when (EvidenceHostBootstrap.IsNonFatalException(failure))
        {
            compositionFailure = failure;
            throw;
        }
        finally
        {
            RemoveMergeScratch(scratchRoot, compositionFailure);
        }
    }

    /// <summary>Checks the replay before creating collection output. Composition reads the inputs again.</summary>
    internal static Task ValidateReplayInputsAsync(ObservationReplayRequest request, CancellationToken cancellationToken) =>
        ValidateReplayAsync(request, cancellationToken);

    private static async Task<(ObservationInput Input, ValidatedCoverage Report)> ValidateReplayAsync(
        ObservationReplayRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var identity = request.Identity;
        var replayContext = request.ReplayContext;
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(replayContext);
        var run = replayContext.CurrentRun;
        ArgumentNullException.ThrowIfNull(run);
        identity.Validate();
        if (identity.Sdk != RequiredSdk)
            throw new InvalidDataException("Observation coverage requires the pinned " + RequiredSdk + " SDK.");
        if (replayContext.RunnerOs != "Linux" || replayContext.GitHubActions != "true")
            throw new InvalidDataException("Observation coverage intake requires a GitHub Linux workflow runner.");
        var githubWorkspace = replayContext.Workspace;
        if (!Path.IsPathFullyQualified(request.RepositoryRoot) || githubWorkspace is null
            || !Path.IsPathFullyQualified(githubWorkspace)
            || !Path.IsPathFullyQualified(request.InputDirectory) || !Path.IsPathFullyQualified(request.CoverageDirectory)
            || !Path.IsPathFullyQualified(request.CoverageCliPath) || !File.Exists(request.CoverageCliPath))
            throw new InvalidDataException("Observation coverage paths and the installed candidate CLI must be absolute.");

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(request.RepositoryRoot));
        var workspace = Path.TrimEndingDirectorySeparator(Path.GetFullPath(githubWorkspace));
        var input = Path.GetFullPath(request.InputDirectory);
        if (!Directory.Exists(root) || !string.Equals(root, workspace, StringComparison.Ordinal))
            throw new InvalidDataException("Observation coverage must be produced in the current GITHUB_WORKSPACE checkout.");
        ValidateRun(run);
        EnsureDisjoint(input, Path.GetFullPath(request.CoverageDirectory));
        CoveragePaths.RejectObservationLinks(input);
        if (!Directory.Exists(input)) throw new InvalidDataException("Observation coverage input directory is missing.");

        return await ReadAndValidateInputAsync(input, root, identity, run, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Removes the owned staging directory without following a replacement link or losing a prior failure.</summary>
    private static void RemoveMergeScratch(string scratchRoot, Exception? compositionFailure)
    {
        try
        {
            if (!Directory.Exists(scratchRoot)) return;
            if (File.GetAttributes(scratchRoot).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("Observation merge scratch changed into a symbolic link or reparse point.");
            Directory.Delete(scratchRoot, recursive: true);
        }
        catch (Exception cleanupFailure) when (compositionFailure is not null && EvidenceHostBootstrap.IsNonFatalException(cleanupFailure))
        {
            throw new InvalidDataException(cleanupFailure.Message, new AggregateException(cleanupFailure, compositionFailure));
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
        foreach (var selected in selectedBeforeMerge) RequireRegularUnlinkedFile(selected);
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
            composed = ObservationCoberturaReader.Read(mergedBytes, repositoryRoot, ReportOrigin.ReportGenerator,
                preserveSummaryRejection: true);
        }
        catch (InconsistentCoberturaSummaryException exception)
        {
            var message = $"Observation coverage composition rejected ({exception.Rejection.Check}).";
            await WriteCompositionDiagnosticAsync(coverage, exception.Rejection, message).ConfigureAwait(false);
            throw new InvalidDataException(message, exception);
        }
        catch (InvalidDataException exception)
        {
            var malformed = new CompositionRejection("merged-report-malformed", 1, 0);
            var message = $"Observation coverage composition rejected ({malformed.Check}).";
            await WriteCompositionDiagnosticAsync(coverage, malformed, message).ConfigureAwait(false);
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
        var promotedReport = new ValidatedFile(ReportFileName, primaryReport, Hash(composed.Bytes), MaximumReportBytes,
            "Promoted solution coverage report");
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
        var reportFile = new ValidatedFile(ReportFileName, files.ReportPath, Hash(reportBytes), MaximumReportBytes,
            "Observation replay coverage report");
        var report = ObservationCoberturaReader.Read(reportBytes, repositoryRoot, ReportOrigin.NativeReplay);
        ValidateReceipt(receipt, identity, run, reportFile.Sha256);
        ValidateResult(resultBytes, receipt);

        return (new ObservationInput(directory,
            new ValidatedFile(ReceiptFileName, files.ReceiptPath, Hash(receiptBytes), MaximumReceiptBytes, ReceiptDescription),
            new ValidatedFile(ResultFileName, files.ResultPath, Hash(resultBytes), MaximumResultBytes, ResultDescription),
            reportFile), report);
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
        CoveragePaths.RejectObservationLinks(directory);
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

    internal static void EnsureDisjoint(string input, string output)
    {
        if (CoveragePaths.Overlap(input, output, StringComparison.Ordinal))
            throw new InvalidDataException("Observation coverage input and collection output must be disjoint.");
    }

    private static void RequireRegularUnlinkedFile(string path, string description = "Solution coverage input")
    {
        CoveragePaths.RejectObservationLinks(path);
        if (!File.Exists(path) || (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new InvalidDataException($"{description} must be a regular unlinked file.");
    }

    private static async Task VerifyBoundedHashAsync(ValidatedFile file, CancellationToken cancellationToken)
    {
        var actual = await HashBoundedRegularFileAsync(file.Path, file.MaximumBytes, file.Description, cancellationToken)
            .ConfigureAwait(false);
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
                || !CoveragePaths.IsDescendant(projectsRoot, fullPath) || !selected.Add(fullPath))
                throw new InvalidDataException("Timings-attested raw coverage paths must be unique canonical project shards under coverage/projects.");
            RequireRegularUnlinkedFile(fullPath);
        }

        var discovered = Directory.EnumerateFiles(projectsRoot, ReportFileName, SearchOption.AllDirectories)
            .Select(Path.GetFullPath).Order(StringComparer.Ordinal).ToArray();
        var expected = selected.Order(StringComparer.Ordinal).ToArray();
        if (discovered.Length != reports.Count || !discovered.SequenceEqual(expected, StringComparer.Ordinal))
            throw new InvalidDataException("Coverage project tree does not contain exactly the timings-attested raw reports.");
        return expected;
    }

    private static Dictionary<SourceLine, ExpectedLineCoverage> ExpectedPoints(
        IReadOnlyDictionary<SourceLine, LineCoverage> baseline, IReadOnlyDictionary<SourceLine, LineCoverage> replay)
    {
        var expected = new Dictionary<SourceLine, ExpectedLineCoverage>(baseline.Count);
        foreach (var line in replay.Keys.Union(baseline.Keys))
        {
            var original = baseline.GetValueOrDefault(line);
            var measured = replay.GetValueOrDefault(line);
            var (replayHits, mirrors) = original.ProjectReplay(measured);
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
            if (point.Mirrors is { } mirrors
                && (observed.MirroredMethods is not { } methods || !mirrors.SetEquals(methods)))
                return new(prefix + "method-projection", mirrors.Count,
                    observed.MirroredMethods?.Count(mirrors.Contains) ?? 0, line.Number);
            if (observed.BranchesCovered < point.MinimumCoveredBranches
                || observed.BranchesCovered > point.TotalReportedBranchHits)
                return new(prefix + "branch-hits-out-of-range", point.MinimumCoveredBranches, observed.BranchesCovered,
                    line.Number, Math.Min(point.TotalReportedBranchHits, point.BranchesValid));
        }
        return null;
    }

    // JsonElement.GetProperty accepts the last duplicate. Reject repeats before reading any values.
    private static void RequireExactFields(JsonElement item, string[] expected, string duplicateMessage,
        string unexpectedMessage)
    {
        var fields = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in item.EnumerateObject())
            if (!fields.Add(property.Name)) throw new InvalidDataException(duplicateMessage);
        if (!fields.SetEquals(expected)) throw new InvalidDataException(unexpectedMessage);
    }

    private static string ReadRequiredString(JsonElement root, string name, string description)
    {
        var value = root.GetProperty(name);
        var text = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        if (string.IsNullOrWhiteSpace(text))
            throw new InvalidDataException($"{description} contains an invalid string field.");
        return text;
    }

    private static ObservationReceipt ParseReceipt(byte[] bytes)
    {
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 2 });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Observation coverage receipt must be an object.");
        RequireExactFields(root, ReceiptFields, "Observation coverage receipt contains a duplicate property.",
            "Observation coverage receipt has an unknown or missing property.");
        if (root.GetProperty("schemaVersion").ValueKind != JsonValueKind.Number
            || !root.GetProperty("schemaVersion").TryGetInt32(out var version) || version != 2)
            throw new InvalidDataException("Observation coverage receipt schema version is unsupported.");
        string ReadString(string name) => ReadRequiredString(root, name, ReceiptDescription);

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
        RequireExactFields(root, ResultFields, "Observation replay result contains a duplicate property.",
            "Observation replay result has an unknown or missing property.");
        string ReadString(string name) => ReadRequiredString(root, name, ResultDescription);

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
            RequireExactFields(item, ResultCaseFields, "Observation replay result contains a duplicate case property.",
                "Observation replay result contains an unknown or missing case field.");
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

    private static Task<byte[]> ReadBoundedRegularFileAsync(string path, int maximumBytes, CancellationToken cancellationToken) =>
        WithBoundedRegularFileAsync(path, maximumBytes, "Observation coverage input file", static async (input, length, token) =>
        {
            var bytes = new byte[length];
            await input.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
            return bytes;
        }, cancellationToken);

    private static Task<string> HashBoundedRegularFileAsync(string path, int maximumBytes, string description,
        CancellationToken cancellationToken) =>
        WithBoundedRegularFileAsync(path, maximumBytes, description, static async (input, remaining, token) =>
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[Math.Min(FileBufferBytes, remaining)];
            while (remaining > 0)
            {
                var count = Math.Min(buffer.Length, remaining);
                await input.ReadExactlyAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                hash.AppendData(buffer, 0, count);
                remaining -= count;
            }
            return Convert.ToHexStringLower(hash.GetHashAndReset());
        }, cancellationToken);

    /// <summary>Opens a fresh handle for each verification. The reader must consume exactly the sampled length.</summary>
    private static async Task<TResult> WithBoundedRegularFileAsync<TResult>(string path, int maximumBytes, string description,
        Func<Stream, int, CancellationToken, Task<TResult>> read, CancellationToken cancellationToken)
    {
        RequireRegularUnlinkedFile(path, description);
        var length = new FileInfo(path).Length;
        if (length is <= 0 || length > maximumBytes)
            throw new InvalidDataException($"{description} is empty or exceeds its size bound.");
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, FileBufferBytes,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return await ReadStableLengthAsync(input, checked((int)length), description, read, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Rejects length changes between sampling, opening and consuming one replay input.</summary>
    /// <param name="input">Borrowed stream at offset zero. The caller retains ownership.</param>
    /// <param name="length">Size already checked against the role-specific file limit before opening.</param>
    /// <param name="description">Fixed artifact label used in diagnostics.</param>
    /// <param name="read">Reads or hashes exactly the sampled bytes, leaving the stream at EOF.</param>
    /// <param name="cancellationToken">Original collection cancellation, also applied to the EOF probe.</param>
    /// <remarks>Use after file and size validation. This check alone cannot establish content identity.</remarks>
    internal static async Task<TResult> ReadStableLengthAsync<TResult>(Stream input, int length, string description,
        Func<Stream, int, CancellationToken, Task<TResult>> read, CancellationToken cancellationToken)
    {
        if (input.Length != length) throw new InvalidDataException($"{description} changed while it was opened.");
        TResult result;
        try
        {
            result = await read(input, length, cancellationToken).ConfigureAwait(false);
        }
        catch (EndOfStreamException error)
        {
            throw new InvalidDataException($"{description} changed while it was read.", error);
        }
        var extraBytesRead = await input.ReadAsync(new byte[1], cancellationToken).ConfigureAwait(false);
        if (extraBytesRead != 0 || input.Length != length)
            throw new InvalidDataException($"{description} changed while it was read.");
        return result;
    }

    private static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private readonly record struct ExpectedLineCoverage(bool Hit, int MinimumCoveredBranches, long TotalReportedBranchHits,
        int BranchesValid, IReadOnlySet<MethodIdentity>? Mirrors);

    private sealed record SelectorFiles(string ReceiptPath, string ResultPath, string ReportPath);

    // Description is a fixed artifact label, never a path supplied by the runner.
    private sealed record ValidatedFile(string Name, string Path, string Sha256, int MaximumBytes, string Description);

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
