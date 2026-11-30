using System.Globalization;
using System.Text;
using System.Security.Cryptography;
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
    internal const string ReportFileName = "coverage.cobertura.xml";
    internal const string ReceiptFileName = "receipt.json";
    private const int MaximumReceiptBytes = 4096;
    private const int MaximumReportBytes = 64 * 1024 * 1024;
    private const string SupervisionModule = "ForgeTrust.AppSurface.Evidence.Supervision";
    private const string SupervisionSourcePrefix = "Evidence/" + SupervisionModule + "/";
    private const string ReportGeneratorDoctype = "<!DOCTYPE coverage SYSTEM \"http://cobertura.sourceforge.net/xml/coverage-04.dtd\">";
    private static readonly string[] ReceiptFields =
    ["schemaVersion", "commit", "tree", "sdk", "repository", "runId", "runAttempt", "reportSha256"];
    private static readonly string[] RunKeys = ["GITHUB_REPOSITORY", "GITHUB_RUN_ID", "GITHUB_RUN_ATTEMPT"];

    /// <summary>
    /// Validates the closed receipt and report, retains the original inputs, merges the collector's canonical raw
    /// project shards with the supplement through the installed candidate CLI, and promotes only a non-regressing
    /// report to the collection's canonical path.
    /// </summary>
    internal static async Task ComposeAsync(string inputDirectory, string repositoryRoot, string coverageDirectory,
        IReadOnlyList<string> canonicalCoverageReports,
        SolutionCoverageIdentity identity, IReadOnlyDictionary<string, string?> run, string? githubWorkspace,
        string? runnerOs, string? githubActions, string coverageCliPath,
        Func<IReadOnlyList<string>, CancellationToken, Task> merge, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(merge);
        identity.Validate();
        if (identity.Sdk != RequiredSdk)
            throw new InvalidDataException("Observation coverage requires the pinned 10.0.402 SDK.");
        if (runnerOs != "Linux" || githubActions != "true")
            throw new InvalidDataException("Observation coverage intake requires a GitHub Linux workflow runner.");
        if (!Path.IsPathFullyQualified(repositoryRoot) || githubWorkspace is null
            || !Path.IsPathFullyQualified(githubWorkspace)
            || !Path.IsPathFullyQualified(inputDirectory) || !Path.IsPathFullyQualified(coverageDirectory)
            || !Path.IsPathFullyQualified(coverageCliPath) || !File.Exists(coverageCliPath))
            throw new InvalidDataException("Observation coverage paths and the installed candidate CLI must be absolute.");

        var root = Path.GetFullPath(repositoryRoot);
        var workspace = Path.GetFullPath(githubWorkspace);
        var input = Path.GetFullPath(inputDirectory);
        var coverage = Path.GetFullPath(coverageDirectory);
        if (!Directory.Exists(root) || !string.Equals(root, workspace, StringComparison.Ordinal))
            throw new InvalidDataException("Observation coverage must be produced in the current GITHUB_WORKSPACE checkout.");
        ValidateRun(run);
        EnsureDisjoint(input, coverage);
        RejectLinkChain(input);
        if (!Directory.Exists(input)) throw new InvalidDataException("Observation coverage input directory is missing.");

        var entries = Directory.EnumerateFileSystemEntries(input).ToArray();
        if (entries.Length != 2 || !entries.Select(Path.GetFileName).ToHashSet(StringComparer.Ordinal)
                .SetEquals([ReportFileName, ReceiptFileName]))
            throw new InvalidDataException("Observation coverage input must contain exactly coverage.cobertura.xml and receipt.json.");

        var reportPath = PathUtils.PathUnder(input, ReportFileName);
        var receiptPath = PathUtils.PathUnder(input, ReceiptFileName);
        var reportBytes = await ReadBoundedRegularFileAsync(reportPath, MaximumReportBytes, cancellationToken).ConfigureAwait(false);
        var receiptBytes = await ReadBoundedRegularFileAsync(receiptPath, MaximumReceiptBytes, cancellationToken).ConfigureAwait(false);
        var receipt = ParseReceipt(receiptBytes);
        var reportSha256 = Convert.ToHexStringLower(SHA256.HashData(reportBytes));
        ValidateReceipt(receipt, identity, run, reportSha256);
        _ = ValidateReport(reportBytes, root, requireSupervisionSource: true);

        var primaryReport = PathUtils.PathUnder(coverage, ReportFileName);
        RejectLinkChain(coverage);
        RejectRegularFile(primaryReport);
        if (!Directory.Exists(coverage)) throw new InvalidDataException("Solution coverage output directory is missing.");
        var originalReport = PathUtils.PathUnder(coverage, "coverage-original.cobertura.xml");
        var retainedSupplement = PathUtils.PathUnder(coverage, "observation-coverage-supplement");
        var composedTemporary = PathUtils.PathUnder(coverage, "coverage-composed.tmp");
        if (new[] { originalReport, retainedSupplement, composedTemporary }
            .Any(path => File.Exists(path) || Directory.Exists(path)))
            throw new InvalidDataException("Observation coverage requires fresh supplement staging paths.");

        var originalHash = await HashRegularFileAsync(primaryReport, cancellationToken).ConfigureAwait(false);
        var primaryBytes = await ReadBoundedRegularFileAsync(primaryReport, MaximumReportBytes, cancellationToken).ConfigureAwait(false);
        var baselineSummary = ReadSummary(ValidateReport(primaryBytes, root, requireSupervisionSource: false,
            allowReportGeneratorDoctype: true));
        File.Copy(primaryReport, originalReport, overwrite: false);
        await VerifyHashAsync(originalReport, originalHash, cancellationToken).ConfigureAwait(false);

        Directory.CreateDirectory(retainedSupplement);
        await File.WriteAllBytesAsync(PathUtils.PathUnder(retainedSupplement, ReportFileName), reportBytes, cancellationToken).ConfigureAwait(false);
        await File.WriteAllBytesAsync(PathUtils.PathUnder(retainedSupplement, ReceiptFileName), receiptBytes, cancellationToken).ConfigureAwait(false);

        var projectsRoot = PathUtils.PathUnder(coverage, "projects");
        RejectLinkChain(projectsRoot);
        if (!Directory.Exists(projectsRoot)) throw new InvalidDataException("Canonical solution coverage project shards are missing.");
        var rawReports = ValidateCanonicalProjectReports(canonicalCoverageReports, projectsRoot);
        var rawHashes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var rawReport in rawReports)
            rawHashes.Add(rawReport, await HashBoundedRegularFileAsync(rawReport, MaximumReportBytes, cancellationToken).ConfigureAwait(false));

        var temporaryRoot = Path.GetFullPath(Path.GetTempPath());
        if (OperatingSystem.IsMacOS() && (temporaryRoot.StartsWith("/var/", StringComparison.Ordinal)
                || temporaryRoot.StartsWith("/tmp/", StringComparison.Ordinal)))
            temporaryRoot = "/private" + temporaryRoot;
        var scratchRoot = Path.GetFullPath(Path.Combine(temporaryRoot, "appsurface-observation-merge-" + Guid.NewGuid().ToString("N")));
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
            Directory.CreateDirectory(mergeSource);
            var stagedReports = new List<string>(rawReports.Count + 1);
            for (var index = 0; index < rawReports.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var shardDirectory = PathUtils.PathUnder(mergeSource, "project-" + index.ToString("D3", CultureInfo.InvariantCulture));
                Directory.CreateDirectory(shardDirectory);
                var stagedReport = PathUtils.PathUnder(shardDirectory, ReportFileName);
                File.Copy(rawReports[index], stagedReport, overwrite: false);
                await VerifyHashAsync(stagedReport, rawHashes[rawReports[index]], cancellationToken).ConfigureAwait(false);
                stagedReports.Add(stagedReport);
            }
            var observationDirectory = PathUtils.PathUnder(mergeSource, "observation");
            Directory.CreateDirectory(observationDirectory);
            var stagedSupplementReport = PathUtils.PathUnder(observationDirectory, ReportFileName);
            await File.WriteAllBytesAsync(stagedSupplementReport, reportBytes, cancellationToken).ConfigureAwait(false);
            stagedReports.Add(stagedSupplementReport);

            var selectedBeforeMerge = Directory.EnumerateFiles(mergeSource, ReportFileName, SearchOption.AllDirectories)
                .Select(Path.GetFullPath).Order(StringComparer.Ordinal).ToArray();
            var expectedBeforeMerge = stagedReports.Select(Path.GetFullPath).Order(StringComparer.Ordinal).ToArray();
            if (selectedBeforeMerge.Length != rawReports.Count + 1
                || !selectedBeforeMerge.SequenceEqual(expectedBeforeMerge, StringComparer.Ordinal))
                throw new InvalidDataException("Raw-shard merge source contains an unexpected or missing Cobertura report.");
            foreach (var selected in selectedBeforeMerge) RejectRegularFile(selected);

            var arguments = new[]
            {
                "coverage", "merge", "--source", mergeSource, "--output", mergeOutput, "--artifact-retention", "full",
            };
            await merge(arguments, cancellationToken).ConfigureAwait(false);

            await VerifyHashAsync(originalReport, originalHash, cancellationToken).ConfigureAwait(false);
            await VerifyHashAsync(PathUtils.PathUnder(retainedSupplement, ReportFileName), reportSha256, cancellationToken).ConfigureAwait(false);
            await VerifyHashAsync(PathUtils.PathUnder(retainedSupplement, ReceiptFileName), Hash(receiptBytes), cancellationToken).ConfigureAwait(false);
            foreach (var (rawReport, hash) in rawHashes)
                await VerifyHashAsync(rawReport, hash, cancellationToken).ConfigureAwait(false);

            var mergedReport = PathUtils.PathUnder(mergeOutput, ReportFileName);
            var mergedBytes = await ReadBoundedRegularFileAsync(mergedReport, MaximumReportBytes, cancellationToken).ConfigureAwait(false);
            var composedBytes = ValidateReport(mergedBytes, root, requireSupervisionSource: false, allowReportGeneratorDoctype: true);
            var composedSummary = ReadSummary(composedBytes);
            EnsureNoCoverageRegression(baselineSummary, composedSummary);

            await File.WriteAllBytesAsync(composedTemporary, composedBytes, cancellationToken).ConfigureAwait(false);
            File.Move(composedTemporary, primaryReport, overwrite: true);
            await VerifyHashAsync(primaryReport, Hash(composedBytes), cancellationToken).ConfigureAwait(false);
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

    private static void ValidateRun(IReadOnlyDictionary<string, string?> run)
    {
        if (run.Count != RunKeys.Length || RunKeys.Any(key => !run.TryGetValue(key, out var value)
                || string.IsNullOrWhiteSpace(value) || value.Length > 128))
            throw new InvalidDataException("Observation coverage requires complete workflow repository, run and attempt identity.");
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
            if (Path.IsPathRooted(relative) || parts.Length != 2 || parts[0] is "." or ".."
                || parts[1] != ReportFileName || !IsSafeProjectSlug(parts[0])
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

    private static bool IsSafeProjectSlug(string value) => value.Length is > 0 and <= 128
        && value is not "." and not ".."
        && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-');

    private static CoberturaSummary ReadSummary(byte[] bytes)
    {
        var root = XDocument.Load(new MemoryStream(bytes, writable: false)).Root;
        if (root?.Name.LocalName != "coverage")
            throw new InvalidDataException("Cobertura report summary is missing.");
        static long ReadCount(XElement root, string name)
        {
            if (!long.TryParse(root.Attribute(name)?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value < 0)
                throw new InvalidDataException("Cobertura report summary contains invalid counts.");
            return value;
        }

        var summary = new CoberturaSummary(ReadCount(root, "lines-covered"), ReadCount(root, "lines-valid"),
            ReadCount(root, "branches-covered"), ReadCount(root, "branches-valid"));
        if (summary.LinesValid == 0 || summary.LinesCovered > summary.LinesValid
            || summary.BranchesCovered > summary.BranchesValid)
            throw new InvalidDataException("Cobertura report summary counts are inconsistent.");
        return summary;
    }

    private static void EnsureNoCoverageRegression(CoberturaSummary baseline, CoberturaSummary composed)
    {
        if (composed.LinesValid != baseline.LinesValid || composed.BranchesValid != baseline.BranchesValid
            || composed.LinesCovered < baseline.LinesCovered || composed.BranchesCovered < baseline.BranchesCovered)
            throw new InvalidDataException("Observation coverage composition changed baseline denominators or reduced covered counts.");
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
            || !root.GetProperty("schemaVersion").TryGetInt32(out var version) || version != 1)
            throw new InvalidDataException("Observation coverage receipt schema version is unsupported.");
        string ReadString(string name)
        {
            var value = root.GetProperty(name);
            if (value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
                throw new InvalidDataException("Observation coverage receipt contains an invalid string field.");
            return value.GetString()!;
        }
        var receipt = new ObservationReceipt(ReadString("commit"), ReadString("tree"), ReadString("sdk"),
            ReadString("repository"), ReadString("runId"), ReadString("runAttempt"), ReadString("reportSha256"));
        if (receipt.ReportSha256.Length != 64 || receipt.ReportSha256.Any(value => value is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
            throw new InvalidDataException("Observation coverage receipt report hash must be lowercase SHA-256.");
        return receipt;
    }

    private static void ValidateReceipt(ObservationReceipt receipt, SolutionCoverageIdentity identity,
        IReadOnlyDictionary<string, string?> run, string actualReportSha256)
    {
        if (receipt.Commit != identity.Commit || receipt.Tree != identity.Tree || receipt.Sdk != RequiredSdk
            || receipt.Repository != run["GITHUB_REPOSITORY"] || receipt.RunId != run["GITHUB_RUN_ID"]
            || receipt.RunAttempt != run["GITHUB_RUN_ATTEMPT"] || receipt.ReportSha256 != actualReportSha256)
            throw new InvalidDataException("Observation coverage receipt is stale or does not match this workflow attempt and report.");
    }

    private static byte[] ValidateReport(byte[] bytes, string repositoryRoot, bool requireSupervisionSource,
        bool allowReportGeneratorDoctype = false)
    {
        var validatedBytes = allowReportGeneratorDoctype ? RemoveKnownReportGeneratorDoctype(bytes) : bytes;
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
        if (requireSupervisionSource && (packages.Length != 1 || packages[0].Attribute("name")?.Value != SupervisionModule))
            throw new InvalidDataException("Observation coverage must contain the single Supervision module.");
        var classes = packages.Elements("classes").Elements("class").ToArray();
        if (classes.Length == 0) throw new InvalidDataException("Observation coverage report contains no class observations.");
        var observedLines = 0;
        foreach (var coverageClass in classes)
        {
            var filename = coverageClass.Attribute("filename")?.Value;
            if (string.IsNullOrWhiteSpace(filename)) throw new InvalidDataException("Observation coverage class is missing its source filename.");
            if (requireSupervisionSource) ValidateSupervisionFilename(filename, sources, repositoryRoot);
            var classLines = coverageClass.Elements("lines").Elements("line");
            var methodLines = coverageClass.Elements("methods").Elements("method").Elements("lines").Elements("line");
            foreach (var line in classLines.Concat(methodLines))
            {
                if (!int.TryParse(line.Attribute("number")?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                    || number <= 0
                    || !int.TryParse(line.Attribute("hits")?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var hits)
                    || hits < 0)
                    throw new InvalidDataException("Observation coverage report contains an invalid line observation.");
                if (hits > 0 && line.Parent?.Parent == coverageClass) observedLines++;
            }
        }
        if (observedLines == 0) throw new InvalidDataException("Observation coverage report contains no observed source lines.");
        return validatedBytes;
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

    private static void ValidateSupervisionFilename(string filename, IReadOnlyList<string> sources, string repositoryRoot)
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
        if (existing.Length == 0 || existing.Any(path => !IsWithin(repositoryRoot, path)
                || !Path.GetRelativePath(repositoryRoot, path).Replace('\\', '/').StartsWith(SupervisionSourcePrefix, StringComparison.Ordinal)))
            throw new InvalidDataException("Observation coverage may contain hit data only for existing Supervision candidate source files.");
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

    private static async Task<string> HashRegularFileAsync(string path, CancellationToken cancellationToken)
    {
        RejectRegularFile(path);
        await using var input = File.OpenRead(path);
        if (input.Length <= 0) throw new InvalidDataException("The original solution coverage report is empty.");
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(input, cancellationToken).ConfigureAwait(false));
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
        var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(input, cancellationToken).ConfigureAwait(false));
        if (input.Length != length) throw new InvalidDataException("Canonical raw coverage report changed while it was read.");
        return hash;
    }

    private static async Task VerifyHashAsync(string path, string expected, CancellationToken cancellationToken)
    {
        RejectRegularFile(path);
        await using var input = File.OpenRead(path);
        var actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(input, cancellationToken).ConfigureAwait(false));
        if (actual != expected) throw new InvalidDataException("Observation coverage staging bytes changed during merge.");
    }

    private static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private sealed record CoberturaSummary(long LinesCovered, long LinesValid, long BranchesCovered, long BranchesValid);

    private sealed record ObservationReceipt(string Commit, string Tree, string Sdk, string Repository,
        string RunId, string RunAttempt, string ReportSha256);
}
