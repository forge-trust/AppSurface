using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using ForgeTrust.AppSurface.Core;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Reads bounded Cobertura reports into validated source-point and summary data for Observation composition.</summary>
internal static partial class ObservationCoberturaReader
{
    /// <summary>Maximum number of bytes accepted for a Cobertura report.</summary>
    internal const int MaximumReportBytes = 64 * 1024 * 1024;

    private const string SupervisionModule = "ForgeTrust.AppSurface.Evidence.Supervision";
    private const string WorkerContractsNamespace = "ForgeTrust.AppSurface.Evidence.Contracts";
    private const string QualificationModule = "ForgeTrust.AppSurface.Evidence.Observation.Qualification";
    private const string QualificationSourceFile = "EvidenceObservationWorkerExecution.cs";
    private const string QualificationExecutionClass = QualificationModule + ".EvidenceObservationWorkerExecution";
    private const string QualificationAuthenticatedStateMachinePrefix = QualificationExecutionClass + "/<RunAuthenticatedAsync>d__";
    private const string ReportGeneratorDoctype = "<!DOCTYPE coverage SYSTEM \"http://cobertura.sourceforge.net/xml/coverage-04.dtd\">";

    /// <summary>Identifies the report source so its supported XML and package rules can be applied.</summary>
    internal enum ReportOrigin
    {
        /// <summary>A report captured from the bounded native Observation replay.</summary>
        NativeReplay,

        /// <summary>A report emitted by the repository's ReportGenerator merge.</summary>
        ReportGenerator,
    }

    /// <summary>Reads one bounded Cobertura report, resolves its sources, and aggregates its line and method observations.</summary>
    /// <param name="bytes">The report bytes already read under <see cref="MaximumReportBytes"/>.</param>
    /// <param name="repositoryRoot">The checkout root against which report source paths are resolved.</param>
    /// <param name="origin">The producer whose report-specific rules apply.</param>
    /// <param name="preserveSummaryRejection">Preserves an inconsistent-summary diagnostic for composition rejection reporting.</param>
    /// <returns>The sanitized bytes, validated summary, ordinary points, and gate-scored points.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="bytes"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="origin"/> is not a supported report origin.</exception>
    /// <exception cref="InvalidDataException">The report is malformed, out of scope, or references an invalid source.</exception>
    /// <exception cref="InconsistentCoberturaSummaryException">A caller requested the structured inconsistent-summary diagnostic.</exception>
    internal static ValidatedCoverage Read(byte[] bytes, string repositoryRoot, ReportOrigin origin,
        bool preserveSummaryRejection = false)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length is <= 0 or > MaximumReportBytes)
            throw new InvalidDataException("Observation coverage input file is empty or exceeds its size bound.");
        if (origin is not (ReportOrigin.NativeReplay or ReportOrigin.ReportGenerator))
            throw new ArgumentOutOfRangeException(nameof(origin));

        var validatedBytes = origin == ReportOrigin.ReportGenerator ? RemoveKnownReportGeneratorDoctype(bytes) : bytes;
        var root = ReadSafeDocument(validatedBytes);
        var sources = ReadSources(root, repositoryRoot);
        var packages = ReadPackages(root, origin);
        var (points, gatePoints) = ReadPackageObservations(packages, sources, repositoryRoot, origin);
        CoberturaSummary summary;
        try { summary = ReadSummary(root); }
        catch (InconsistentCoberturaSummaryException exception) when (!preserveSummaryRejection)
        {
            throw new InvalidDataException(exception.Message, exception);
        }
        return new ValidatedCoverage(validatedBytes, summary, points, gatePoints);
    }

    /// <summary>Parses sanitized bytes with external resolution disabled and rejects indirect resource references.</summary>
    private static XElement ReadSafeDocument(byte[] validatedBytes)
    {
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
        return root;
    }

    /// <summary>Checks each declared source root while preserving its authored spelling for filename resolution.</summary>
    private static string[] ReadSources(XElement root, string repositoryRoot)
    {
        var declarations = root.Elements("sources").ToArray();
        if (declarations.Length > 1 || declarations.Any(declaration => declaration.HasAttributes
                || declaration.Elements().Any(element => element.Name != "source" || element.HasAttributes || element.HasElements)
                || declaration.Nodes().OfType<XText>().Any(text => !string.IsNullOrWhiteSpace(text.Value))))
            throw new InvalidDataException("Observation coverage source declarations are malformed.");

        var sources = declarations.Elements("source")
            .Select(source => source.Value.Trim()).Where(source => source.Length > 0).ToArray();
        foreach (var source in sources)
        {
            // Cobertura source values are authored report paths, so preserve platform resolution against the checkout root.
            var sourcePath = Path.IsPathFullyQualified(source) ? Path.GetFullPath(source) : Path.GetFullPath(source, repositoryRoot);
            if (!CoveragePaths.IsSameOrDescendant(repositoryRoot, sourcePath))
                throw new InvalidDataException("Observation coverage source roots must remain in the current checkout.");
        }
        return sources;
    }

    /// <summary>Requires class observations and, for a native replay, the exact module inventory.</summary>
    private static XElement[] ReadPackages(XElement root, ReportOrigin origin)
    {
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
        return packages;
    }

    /// <summary>Verifies replay scope and hits while keeping class totals independent of the gate's method rows.</summary>
    private static (Dictionary<SourceLine, LineCoverage> Points, Dictionary<SourceLine, LineCoverage> GatePoints)
        ReadPackageObservations(IReadOnlyList<XElement> packages, IReadOnlyList<string> sources,
            string repositoryRoot, ReportOrigin origin)
    {
        var points = new Dictionary<SourceLine, LineCoverage>();
        var gatePoints = new Dictionary<SourceLine, LineCoverage>();
        foreach (var package in packages)
        {
            var packageName = package.Attribute("name")?.Value;
            var isQualificationReplay = origin == ReportOrigin.NativeReplay && packageName == QualificationModule;
            var packageHasHit = false;
            var packageHasAuthenticatedStateMachineHit = false;
            foreach (var coverageClass in package.Elements("classes").Elements("class"))
            {
                foreach (var line in coverageClass.Descendants("line"))
                {
                    var lines = line.Parent;
                    var parent = lines?.Parent;
                    if (lines?.Name != "lines" || !(parent == coverageClass
                            || parent?.Name == "method" && parent.Parent?.Name == "methods"
                            && parent.Parent.Parent == coverageClass))
                        throw new InvalidDataException("Observation coverage contains a line outside the class or method lines.");
                }
                var className = coverageClass.Attribute("name")?.Value;
                if (origin == ReportOrigin.NativeReplay && !(isQualificationReplay
                        ? IsQualificationExecutionClass(className)
                        : IsSupervisionClass(className)))
                    throw new InvalidDataException("Observation coverage class falls outside its native replay module scope.");
                var filename = coverageClass.Attribute("filename")?.Value;
                if (string.IsNullOrWhiteSpace(filename)) throw new InvalidDataException("Observation coverage class is missing its source filename.");
                // ReportGenerator filenames are authored report paths, resolved against the checkout root as before.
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
                        trackMirrors: packageName is SupervisionModule or QualificationModule);
                }

                IncludeMethodLines(coverageClass, className, sourcePath, gatePoints);
            }
            if (origin == ReportOrigin.NativeReplay && !packageHasHit)
                throw new InvalidDataException("Observation coverage report contains a module with no observed source lines.");
            if (isQualificationReplay && !packageHasAuthenticatedStateMachineHit)
                throw new InvalidDataException("Observation coverage Qualification package contains no hits from the authenticated worker execution.");
        }
        if (!points.Values.Any(point => point.Hit))
            throw new InvalidDataException("Observation coverage report contains no observed source lines.");
        return (points, gatePoints);
    }

    /// <summary>Retains each method identity for branch-mirror accounting in the gate projection only.</summary>
    private static void IncludeMethodLines(XElement coverageClass, string? className, string sourcePath,
        Dictionary<SourceLine, LineCoverage> gatePoints)
    {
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

    /// <summary>Verifies nonnegative and internally consistent aggregate counts from a Cobertura root.</summary>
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

    private static void IncludeReportLine(Dictionary<SourceLine, LineCoverage> points, string sourcePath,
        int number, int hits, int branchesCovered, int branchesValid, bool trackMirrors = false, MethodIdentity? method = null)
    {
        var key = new SourceLine(sourcePath, number);
        points[key] = points.TryGetValue(key, out var previous)
            ? previous.Include(hits > 0, branchesCovered, branchesValid, method)
            : LineCoverage.FirstRow(hits > 0, branchesCovered, branchesValid, trackMirrors);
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
        var supervisionRoot = Path.GetFullPath(PathUtils.PathUnder(repositoryRoot, "Evidence", SupervisionModule));
        return ResolveCandidateFilename(filename, sources, repositoryRoot,
            candidate => CoveragePaths.IsDescendant(supervisionRoot, candidate),
            "Observation coverage must identify one existing Supervision candidate source file per class.");
    }

    private static string ResolveQualificationFilename(string filename, IReadOnlyList<string> sources, string repositoryRoot)
    {
        var exactPath = Path.GetFullPath(PathUtils.PathUnder(repositoryRoot, "tools", QualificationModule,
            QualificationSourceFile));
        if (!File.Exists(exactPath))
            throw new InvalidDataException("Observation coverage must identify the existing Qualification candidate source file.");

        return ResolveCandidateFilename(filename, sources, repositoryRoot,
            candidate => string.Equals(candidate, exactPath, StringComparison.Ordinal),
            "Observation coverage must identify the exact Qualification candidate source file per class.");
    }

    private static string ResolveCandidateFilename(string filename, IReadOnlyList<string> sources, string repositoryRoot,
        Func<string, bool> isAllowed, string diagnostic)
    {
        // Cobertura filenames are authored report values; keep platform resolution for absolute and relative paths.
        var candidates = new List<string>();
        if (Path.IsPathFullyQualified(filename))
            candidates.Add(Path.GetFullPath(filename));
        else if (sources.Count == 0)
            candidates.Add(Path.GetFullPath(filename, repositoryRoot));
        else
        {
            // Resolve each authored filename against every declared source root to preserve ambiguity detection.
            foreach (var source in sources)
            {
                var sourceRoot = Path.IsPathFullyQualified(source) ? Path.GetFullPath(source) : Path.GetFullPath(source, repositoryRoot);
                candidates.Add(Path.GetFullPath(filename, sourceRoot));
            }
        }

        var existing = candidates.Where(File.Exists).Distinct(StringComparer.Ordinal).ToArray();
        if (existing.Length != 1 || !CoveragePaths.IsDescendant(repositoryRoot, existing[0]) || !isAllowed(existing[0]))
            throw new InvalidDataException(diagnostic);
        CoveragePaths.RejectObservationLinks(existing[0]);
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

    /// <summary>Summary totals declared at the Cobertura report root.</summary>
    /// <param name="LinesCovered">Covered source lines.</param>
    /// <param name="LinesValid">Valid source lines.</param>
    /// <param name="BranchesCovered">Covered branches.</param>
    /// <param name="BranchesValid">Valid branches.</param>
    internal sealed record CoberturaSummary(long LinesCovered, long LinesValid, long BranchesCovered, long BranchesValid);

    /// <summary>Identifies a summary or point-level rejection to be reported by the composition orchestrator.</summary>
    /// <param name="Check">The stable rejection check identifier.</param>
    /// <param name="Expected">The required value.</param>
    /// <param name="Actual">The observed value.</param>
    /// <param name="Line">The source line associated with the rejection, if any.</param>
    /// <param name="Maximum">The maximum accepted value, if any.</param>
    internal sealed record CompositionRejection(string Check, long Expected, long Actual, int? Line = null, long? Maximum = null);

    /// <summary>An inconsistent Cobertura summary that retains its structured composition diagnostic.</summary>
    /// <param name="message">The summary validation message.</param>
    /// <param name="rejection">The structured composition diagnostic.</param>
    internal sealed class InconsistentCoberturaSummaryException(string message, CompositionRejection rejection)
        : Exception(message)
    {
        /// <summary>Gets the structured summary failure for the composition diagnostic.</summary>
        internal CompositionRejection Rejection { get; } = rejection;
    }

    /// <summary>Identifies a source line in the normalized repository checkout.</summary>
    /// <param name="Path">The normalized source file path.</param>
    /// <param name="Number">The one-based source line number.</param>
    internal readonly record struct SourceLine(string Path, int Number);

    /// <summary>Identifies one Cobertura method row for branch-mirror accounting.</summary>
    /// <param name="ClassName">The declaring class name.</param>
    /// <param name="Name">The method name.</param>
    /// <param name="Signature">The method signature.</param>
    internal readonly record struct MethodIdentity(string? ClassName, string? Name, string? Signature);

    // Coverlet retains compiler-generated names. ReportGenerator represents a local function
    // as two methods on the declaring class. Require both names on this exact source line.
    [GeneratedRegex(@"\A<(?<outer>[A-Za-z0-9_]+)>g__(?<local>[A-Za-z0-9_]+)\|[0-9]+(?:_[0-9]+)?\z")]
    private static partial Regex LocalFunction();

    [GeneratedRegex(@"\A<>c__DisplayClass[0-9]+_[0-9]+\z")]
    private static partial Regex ClosureClass();

    [GeneratedRegex(@"\A<RunAuthenticatedAsync>b__[0-9]+\z")]
    private static partial Regex AuthenticatedLambda();

    private static bool MatchesMirror(ImmutableHashSet<MethodIdentity> mirrors, MethodIdentity replay)
    {
        if (mirrors.Contains(replay)) return true;
        if (mirrors.Count != 2) return false;

        var parts = replay.ClassName!.Split('/', 4);
        var method = replay.Name!;
        if (parts.Length == 3 && method == "MoveNext" && replay.Signature == "()"
            && parts[2].StartsWith("<<", StringComparison.Ordinal) && parts[2].EndsWith(">d", StringComparison.Ordinal))
            method = parts[2][1..^2];
        else if (parts.Length > 2) return false;
        if (parts.Length > 1 && !ClosureClass().IsMatch(parts[1])) return false;

        if (parts.Length == 3 && parts[0] == QualificationExecutionClass && AuthenticatedLambda().IsMatch(method))
            return mirrors.Contains(new(parts[0], "RunAuthenticatedAsync", "()"))
                && mirrors.Contains(new(parts[0], "<RunAuthenticatedAsync", "()"));

        var local = LocalFunction().Match(method);
        return local.Success && mirrors.Contains(new(parts[0], local.Groups["local"].Value, "()"))
            && mirrors.Any(m => m.ClassName == parts[0] && m.Name == local.Groups["outer"].Value);
    }

    /// <summary>Aggregated ordinary and gate-scored coverage for one source line.</summary>
    /// <param name="Hit">Whether any observation hit the line.</param>
    /// <param name="BranchesCovered">The sum of reported covered branches.</param>
    /// <param name="BranchesValid">The sum of reported valid branches.</param>
    internal readonly record struct LineCoverage(bool Hit, int BranchesCovered, int BranchesValid)
    {
        // Keep the class observation separate from the raw totals. Only exact method copies can mirror it.
        private sealed record BranchRows(int Covered, int Valid, ImmutableHashSet<MethodIdentity> Methods);
        private BranchRows? Rows { get; init; }

        /// <summary>Gets the distinct method identities matching the class row, or null for ineligible lines.</summary>
        internal IReadOnlySet<MethodIdentity>? MirroredMethods => Rows?.Methods;

        /// <summary>Starts a line. Only a gate-scored branch in a tracked class can seed a projection.</summary>
        internal static LineCoverage FirstRow(bool hit, int covered, int valid, bool trackMirrors) =>
            new(hit, covered, valid) { Rows = trackMirrors && valid > 0 ? new(covered, valid, []) : null };

        /// <summary>
        /// Adds every row to the raw totals. A second class, duplicate method or different observation
        /// permanently disqualifies the line from projection without changing earlier snapshots.
        /// </summary>
        internal LineCoverage Include(bool hit, int covered, int valid, MethodIdentity? method)
        {
            BranchRows? next = null;
            if (Rows is { } rows && Hit == hit && rows.Covered == covered && rows.Valid == valid
                && method is { ClassName.Length: > 0, Name.Length: > 0, Signature.Length: > 0 } identity
                && !rows.Methods.Contains(identity))
                next = rows with { Methods = rows.Methods.Add(identity) };

            return new LineCoverage(Hit || hit, checked(BranchesCovered + covered), checked(BranchesValid + valid))
            { Rows = next };
        }

        /// <summary>
        /// Projects Coverlet's single mirrored method onto each identical ReportGenerator baseline row,
        /// including the class. Otherwise returns the raw replay hits without imposing method identities.
        /// </summary>
        internal (int Covered, IReadOnlySet<MethodIdentity>? Methods) ProjectReplay(LineCoverage replay)
        {
            if (Rows is not { Methods.Count: > 1 } baseline || replay.Rows is not { Methods.Count: 1 } measured
                || baseline.Valid != measured.Valid || !MatchesMirror(baseline.Methods, measured.Methods.Single()))
                return (replay.BranchesCovered, null);

            return (checked(measured.Covered * (baseline.Methods.Count + 1)), baseline.Methods);
        }
    }

    /// <summary>Validated report bytes and their ordinary and gate-scored source observations.</summary>
    /// <param name="Bytes">Sanitized report bytes used for promotion.</param>
    /// <param name="Summary">Validated root totals.</param>
    /// <param name="Points">Ordinary report-level source points.</param>
    /// <param name="GatePoints">Class and method rows used to verify the installed coverage gate score.</param>
    internal sealed record ValidatedCoverage(byte[] Bytes, CoberturaSummary Summary,
        Dictionary<SourceLine, LineCoverage> Points, Dictionary<SourceLine, LineCoverage> GatePoints);
}
