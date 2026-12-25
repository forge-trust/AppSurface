using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace ForgeTrust.AppSurface.Evidence.Coverage;

/// <summary>
/// Composes normalized Cobertura observations using the producer's conservative fan-in rules.
/// </summary>
/// <remarks>
/// Record occurrences remain distinct because the downstream patch gate consumes class and method line
/// collections. Branch observations are never summed: an observation can promote a point only when it proves
/// full coverage with the denominator already retained for that point.
/// </remarks>
internal static class CoverageFanInComposer
{
    private const string InvalidCoverageDataMessage = "Coverage report data is invalid.";
    private const string OutputVersion = "appsurface-verified-fanin-v1";

    private static readonly Regex BranchCoveragePattern = new(
        @"\A[0-9.]+% \((\d+)/(\d+)\)\z",
        RegexOptions.CultureInvariant);

    /// <summary>
    /// Composes the supplied primary and supplementary reports into a conservative Cobertura document.
    /// </summary>
    /// <param name="inputs">Reports paired with the source root against which their filenames are resolved.</param>
    /// <returns>A new document containing every retained class, method, and measurable line occurrence.</returns>
    /// <exception cref="InvalidDataException">An input has invalid identity, path, line, or branch data.</exception>
    internal static XDocument Compose(IReadOnlyList<(XDocument Document, string SourceRoot)> inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        if (inputs.Count == 0)
        {
            throw InvalidCoverageData();
        }

        var classes = new Dictionary<ClassIdentity, ClassAccumulator>();

        foreach (var (document, sourceRoot) in inputs)
        {
            if (document is null)
            {
                throw InvalidCoverageData();
            }

            var portableRoot = CoverageSourcePath.ParseRoot(sourceRoot);
            var classOccurrences = new Dictionary<ClassBaseIdentity, int>();
            long documentClassLineCount = 0;

            foreach (var package in GetPackages(document))
            {
                var packageName = package.Attribute("name")?.Value;
                if (packageName is null)
                {
                    throw InvalidCoverageData();
                }

                foreach (var sourceClass in package.Elements("classes").SelectMany(element => element.Elements("class")))
                {
                    var className = sourceClass.Attribute("name")?.Value;
                    var filename = sourceClass.Attribute("filename")?.Value;
                    if (className is null || filename is null)
                    {
                        throw InvalidCoverageData();
                    }

                    var relativeFilename = ResolveFilename(document, filename, portableRoot);
                    var baseIdentity = new ClassBaseIdentity(packageName, className, relativeFilename);
                    var occurrence = classOccurrences.TryGetValue(baseIdentity, out var previousOccurrence)
                        ? previousOccurrence
                        : 0;
                    classOccurrences[baseIdentity] = occurrence + 1;

                    var identity = new ClassIdentity(packageName, className, relativeFilename, occurrence);
                    if (!classes.TryGetValue(identity, out var accumulator))
                    {
                        accumulator = new ClassAccumulator();
                        classes.Add(identity, accumulator);
                    }

                    documentClassLineCount += ObserveLines(sourceClass.Element("lines"), accumulator.Lines);

                    var methodOccurrences = new Dictionary<MethodBaseIdentity, int>();
                    foreach (var method in sourceClass.Elements("methods").SelectMany(element => element.Elements("method")))
                    {
                        var methodName = method.Attribute("name")?.Value ?? string.Empty;
                        var signature = method.Attribute("signature")?.Value ?? string.Empty;
                        var methodBaseIdentity = new MethodBaseIdentity(methodName, signature);
                        var methodOccurrence = methodOccurrences.TryGetValue(methodBaseIdentity, out var previousMethodOccurrence)
                            ? previousMethodOccurrence
                            : 0;
                        methodOccurrences[methodBaseIdentity] = methodOccurrence + 1;

                        var methodIdentity = new MethodIdentity(methodName, signature, methodOccurrence);
                        if (!accumulator.Methods.TryGetValue(methodIdentity, out var methodLines))
                        {
                            methodLines = [];
                            accumulator.Methods.Add(methodIdentity, methodLines);
                        }

                        _ = ObserveLines(method.Element("lines"), methodLines);
                    }
                }
            }

            if (documentClassLineCount == 0)
            {
                throw InvalidCoverageData();
            }
        }

        return WriteComposition(classes);
    }

    /// <summary>
    /// Rewrites every Cobertura class filename as a source-root-relative portable path and returns the document.
    /// </summary>
    /// <param name="document">Cobertura document to normalize in place.</param>
    /// <param name="sourceRoot">Explicit absolute source root, in either Windows or POSIX spelling.</param>
    /// <param name="verifyOriginal">For fresh v3 primary captures, independently check every mapping before
    /// replacing the producer's source bases. Other projections retain the original for later verification.</param>
    /// <exception cref="InvalidDataException">A filename is an alias, escapes the source root, or has an invalid spelling.</exception>
    internal static XDocument NormalizePaths(XDocument document, string sourceRoot, bool verifyOriginal = false)
    {
        ArgumentNullException.ThrowIfNull(document);
        var portableRoot = CoverageSourcePath.ParseRoot(sourceRoot);
        var changes = new List<(XAttribute Attribute, string RelativePath)>();

        foreach (var sourceClass in GetClasses(document))
        {
            var filename = sourceClass.Attribute("filename");
            if (filename is null)
            {
                throw CoverageSourcePath.InvalidCoveragePath();
            }

            changes.Add((filename, ResolveFilename(document, filename.Value, portableRoot)));
        }

        if (verifyOriginal)
            CoverageFanInIndependentVerifier.VerifyPrimaryPaths(document, sourceRoot, changes);

        foreach (var (attribute, relativePath) in changes)
        {
            attribute.Value = relativePath;
        }

        document.Root?.Element("sources")?.ReplaceWith(
            new XElement("sources", new XElement("source", portableRoot.Prefix)));

        return document;
    }

    /// <summary>Checks whether a captured primary already has exactly the source bases and filenames
    /// that path normalization would produce. Older or imported captures can still require a projection.</summary>
    internal static bool HasNormalizedPaths(XDocument document, string sourceRoot)
    {
        var root = CoverageSourcePath.ParseRoot(sourceRoot);
        var sources = document.Root?.Element("sources");
        return (sources is null || XNode.DeepEquals(sources, new XElement("sources", new XElement("source", root.Prefix))))
            && GetClasses(document).All(c => c.Attribute("filename") is { } name
                && name.Value == ResolveFilename(document, name.Value, root));
    }

    private static XDocument WriteComposition(Dictionary<ClassIdentity, ClassAccumulator> classes)
    {
        var root = new XElement("coverage",
            new XAttribute("version", OutputVersion),
            new XElement("packages"));
        var packageContainer = root.Element("packages")!;
        long linesCovered = 0;
        long linesValid = 0;
        long branchesCovered = 0;
        long branchesValid = 0;

        foreach (var (identity, accumulator) in classes
                     .OrderBy(item => item.Key.Package, StringComparer.Ordinal)
                     .ThenBy(item => item.Key.Class, StringComparer.Ordinal)
                     .ThenBy(item => item.Key.Filename, StringComparer.Ordinal)
                     .ThenBy(item => item.Key.Occurrence))
        {
            var classElement = new XElement("class",
                new XAttribute("name", identity.Class),
                new XAttribute("filename", identity.Filename));
            packageContainer.Add(new XElement("package",
                new XAttribute("name", identity.Package),
                new XElement("classes", classElement)));

            if (accumulator.Methods.Count > 0)
            {
                var methods = new XElement("methods");
                foreach (var (methodIdentity, lines) in accumulator.Methods
                             .OrderBy(item => item.Key.Name, StringComparer.Ordinal)
                             .ThenBy(item => item.Key.Signature, StringComparer.Ordinal)
                             .ThenBy(item => item.Key.Occurrence))
                {
                    var method = new XElement("method",
                        new XAttribute("name", methodIdentity.Name),
                        new XAttribute("signature", methodIdentity.Signature));
                    WriteLines(method, lines);
                    methods.Add(method);
                }

                classElement.Add(methods);
            }

            WriteLines(classElement, accumulator.Lines);
            foreach (var fact in accumulator.Lines.Values)
            {
                try
                {
                    linesValid = checked(linesValid + 1);
                    if (fact.Hits > 0)
                    {
                        linesCovered = checked(linesCovered + 1);
                    }

                    branchesCovered = checked(branchesCovered + fact.BranchesCovered);
                    branchesValid = checked(branchesValid + fact.BranchesValid);
                }
                catch (OverflowException)
                {
                    throw InvalidCoverageData();
                }
            }
        }

        if (linesValid == 0)
        {
            throw InvalidCoverageData();
        }

        root.SetAttributeValue("lines-covered", linesCovered.ToString(CultureInfo.InvariantCulture));
        root.SetAttributeValue("lines-valid", linesValid.ToString(CultureInfo.InvariantCulture));
        root.SetAttributeValue("branches-covered", branchesCovered.ToString(CultureInfo.InvariantCulture));
        root.SetAttributeValue("branches-valid", branchesValid.ToString(CultureInfo.InvariantCulture));
        root.SetAttributeValue("line-rate", ((double)linesCovered / linesValid).ToString("R", CultureInfo.InvariantCulture));
        root.SetAttributeValue("branch-rate", (branchesValid == 0 ? 1d : (double)branchesCovered / branchesValid)
            .ToString("R", CultureInfo.InvariantCulture));
        return new XDocument(root);
    }

    private static void WriteLines(XElement parent, Dictionary<LineIdentity, LineFact> lines)
    {
        var linesElement = new XElement("lines");
        foreach (var (identity, fact) in lines
                     .OrderBy(item => item.Key.Number)
                     .ThenBy(item => item.Key.Occurrence))
        {
            var line = new XElement("line",
                new XAttribute("number", identity.Number.ToString(CultureInfo.InvariantCulture)),
                new XAttribute("hits", fact.Hits.ToString(CultureInfo.InvariantCulture)),
                new XAttribute("branch", (fact.BranchesValid > 0).ToString().ToLowerInvariant()));
            if (fact.BranchesValid > 0)
            {
                var percentage = ((double)fact.BranchesCovered * 100 / fact.BranchesValid)
                    .ToString("G6", CultureInfo.InvariantCulture);
                line.SetAttributeValue("condition-coverage",
                    $"{percentage}% ({fact.BranchesCovered.ToString(CultureInfo.InvariantCulture)}/{fact.BranchesValid.ToString(CultureInfo.InvariantCulture)})");
            }

            linesElement.Add(line);
        }

        parent.Add(linesElement);
    }

    private static long ObserveLines(XElement? sourceLines, Dictionary<LineIdentity, LineFact> target)
    {
        if (sourceLines is null)
        {
            return 0;
        }

        var occurrences = new Dictionary<long, int>();
        long count = 0;
        foreach (var line in sourceLines.Elements("line"))
        {
            var number = ReadLineInteger(line, "number");
            var hits = ReadLineInteger(line, "hits");
            if (number <= 0 || hits < 0)
            {
                throw InvalidCoverageData();
            }

            var occurrence = occurrences.TryGetValue(number, out var previousOccurrence) ? previousOccurrence : 0;
            occurrences[number] = occurrence + 1;
            var identity = new LineIdentity(number, occurrence);
            var (branchesCovered, branchesValid) = ReadBranchCounts(line);
            var observation = new LineFact(hits, branchesCovered, branchesValid);

            if (target.TryGetValue(identity, out var previous))
            {
                var retainedBranchesCovered = previous.BranchesCovered;
                if (branchesValid == previous.BranchesValid && branchesCovered == branchesValid)
                {
                    retainedBranchesCovered = branchesCovered;
                }

                observation = new LineFact(
                    Math.Max(previous.Hits, hits),
                    retainedBranchesCovered,
                    previous.BranchesValid);
            }

            target[identity] = observation;
            count++;
        }

        return count;
    }

    internal static (long Covered, long Valid) ReadBranchCounts(XElement line)
    {
        var conditionCoverage = line.Attribute("condition-coverage")?.Value;
        if (conditionCoverage is null)
        {
            if (string.Equals(line.Attribute("branch")?.Value, "true", StringComparison.OrdinalIgnoreCase))
            {
                throw InvalidCoverageData();
            }

            return (0, 0);
        }

        var match = BranchCoveragePattern.Match(conditionCoverage);
        if (!match.Success
            || !long.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var covered)
            || !long.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var valid)
            || valid <= 0
            || covered > valid)
        {
            throw InvalidCoverageData();
        }

        return (covered, valid);
    }

    private static long ReadLineInteger(XElement line, string name)
    {
        if (!long.TryParse(line.Attribute(name)?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
        {
            throw InvalidCoverageData();
        }

        return value;
    }

    private static IEnumerable<XElement> GetPackages(XDocument document)
    {
        if (document.Root is null || document.Root.Name != "coverage")
        {
            throw InvalidCoverageData();
        }

        return document.Root.Elements("packages").SelectMany(element => element.Elements("package"));
    }

    private static IEnumerable<XElement> GetClasses(XDocument document)
    {
        return GetPackages(document)
            .SelectMany(package => package.Elements("classes"))
            .SelectMany(classes => classes.Elements("class"));
    }

    /// <summary>Resolves a Cobertura filename through its declared source bases and the trusted repository root.</summary>
    /// <remarks>Collector filenames can be relative to a filesystem root rather than the repository.
    /// Every accepted interpretation must identify one repository-relative file; no host filesystem probing is used.</remarks>
    private static string ResolveFilename(XDocument document, string filename, CoverageSourcePath.Root sourceRoot)
    {
        if (CoverageSourcePath.IsAbsolute(filename))
            return sourceRoot.NormalizeFilename(filename);
        var sources = document.Root?.Element("sources")?.Elements("source").Select(x => x.Value).ToArray() ?? [];
        if (sources.Length == 0) return sourceRoot.NormalizeFilename(filename);
        var matches = new HashSet<string>(StringComparer.Ordinal);
        foreach (var source in sources)
        {
            var spelling = source.Replace('\\', '/');
            var basis = !CoverageSourcePath.IsAbsolute(spelling)
                ? sourceRoot.Prefix + spelling.TrimEnd('/') : spelling.TrimEnd('/');
            try { matches.Add(sourceRoot.NormalizeFilename(basis + "/" + filename.Replace('\\', '/'))); }
            catch (InvalidDataException) { /* A source base outside this repository cannot resolve this point. */ }
        }
        if (matches.Count != 1) throw CoverageSourcePath.InvalidCoveragePath();
        return matches.Single();
    }


    private static InvalidDataException InvalidCoverageData()
    {
        return new InvalidDataException(InvalidCoverageDataMessage);
    }

    private readonly record struct ClassBaseIdentity(string Package, string Class, string Filename);

    private readonly record struct ClassIdentity(string Package, string Class, string Filename, int Occurrence);

    private readonly record struct MethodBaseIdentity(string Name, string Signature);

    private readonly record struct MethodIdentity(string Name, string Signature, int Occurrence);

    private readonly record struct LineIdentity(long Number, int Occurrence);


    private readonly record struct LineFact(long Hits, long BranchesCovered, long BranchesValid);

    private sealed class ClassAccumulator
    {
        internal Dictionary<LineIdentity, LineFact> Lines { get; } = [];

        internal Dictionary<MethodIdentity, Dictionary<LineIdentity, LineFact>> Methods { get; } = [];
    }
}
