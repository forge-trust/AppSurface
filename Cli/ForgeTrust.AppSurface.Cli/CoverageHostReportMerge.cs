using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace ForgeTrust.AppSurface.Evidence.Coverage;

/// <summary>
/// One test host's raw Coverlet reports for a project that <c>coverage run</c> split across test hosts.
/// </summary>
/// <param name="Host">The host name, used in failure causes.</param>
/// <param name="JsonPath">Absolute path of the host's Coverlet <c>coverage.json</c>.</param>
/// <param name="CoberturaPath">Absolute path of the host's <c>coverage.cobertura.xml</c>.</param>
internal sealed record CoverageHostReport(string Host, string JsonPath, string CoberturaPath);

/// <summary>
/// Raised when the reports of a project's test hosts cannot be combined into one report without guessing.
/// </summary>
/// <param name="cause">A bounded, stable description of the first disagreement found.</param>
internal sealed class CoverageHostReportMergeException(string cause) : Exception(cause);

/// <summary>
/// Combines the coverage reports of the test hosts of one project into the single Cobertura report that a
/// one-host run of the same build would have written.
/// </summary>
/// <remarks>
/// <para>
/// Every host instruments its own copy of the same build, so every host reports the same modules, documents,
/// classes, methods, lines and branch arms and differs only in hit counts. The merge sums hit counts per line and
/// per branch arm from the Coverlet JSON reports, then rewrites the first host's Cobertura report with the summed
/// values and recomputed rates.
/// </para>
/// <para>
/// Cobertura alone is not enough. It records a covered count per branch line, not which arms were taken, so two
/// hosts that take different arms of one branch cannot be combined from Cobertura. The JSON report keeps each arm
/// (line, offset, end offset, path and ordinal), which is why hosts collect both formats.
/// </para>
/// <para>
/// The merge refuses to guess. Any difference in shape between two hosts, or between the JSON and the Cobertura
/// template, raises <see cref="CoverageHostReportMergeException"/> and the project produces no report.
/// </para>
/// </remarks>
internal static class CoverageHostReportMerge
{
    private static readonly XmlReaderSettings ReaderSettings = new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        Async = true,
    };

    /// <summary>
    /// Writes the combined Cobertura report for <paramref name="hosts"/> to <paramref name="destination"/>.
    /// </summary>
    /// <param name="hosts">The hosts' raw reports; at least one. The first supplies the Cobertura template.</param>
    /// <param name="destination">Absolute path of the report to create. It must not exist.</param>
    /// <param name="cancellationToken">Cancels reading and writing.</param>
    /// <returns>A task that completes when the report is written.</returns>
    /// <exception cref="CoverageHostReportMergeException">The hosts' reports disagree in shape.</exception>
    public static async Task MergeAsync(
        IReadOnlyList<CoverageHostReport> hosts,
        string destination,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(hosts);
        if (hosts.Count == 0)
        {
            throw new CoverageHostReportMergeException("no host reports");
        }

        var merged = await ReadAsync(hosts[0], cancellationToken).ConfigureAwait(false);
        var index = Index(merged, hosts[0].Host);
        for (var i = 1; i < hosts.Count; i++)
        {
            var other = await ReadAsync(hosts[i], cancellationToken).ConfigureAwait(false);
            Add(index, other, hosts[0].Host, hosts[i].Host);
        }

        XDocument template;
        await using (var input = new FileStream(hosts[0].CoberturaPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true))
        using (var reader = XmlReader.Create(input, ReaderSettings))
        {
            template = await XDocument.LoadAsync(reader, LoadOptions.None, cancellationToken).ConfigureAwait(false);
        }

        Rewrite(template, merged, hosts[0].Host);

        await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        await using var writer = XmlWriter.Create(output, new XmlWriterSettings { Async = true, Indent = true, Encoding = new UTF8Encoding(false) });
        await template.SaveAsync(writer, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<List<ModuleReport>> ReadAsync(CoverageHostReport host, CancellationToken cancellationToken)
    {
        try
        {
            await using var input = new FileStream(host.JsonPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
            using var document = await JsonDocument.ParseAsync(input, cancellationToken: cancellationToken).ConfigureAwait(false);
            var modules = new List<ModuleReport>();
            foreach (var module in Members(document.RootElement))
            {
                var documents = new List<DocumentReport>();
                foreach (var source in Members(module.Value))
                {
                    var classes = new List<ClassReport>();
                    foreach (var type in Members(source.Value))
                    {
                        var methods = new List<MethodReport>();
                        foreach (var method in Members(type.Value))
                        {
                            methods.Add(ReadMethod(method));
                        }

                        classes.Add(new ClassReport(type.Name, methods));
                    }

                    documents.Add(new DocumentReport(source.Name, classes));
                }

                modules.Add(new ModuleReport(module.Name, documents));
            }

            return modules;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or FormatException or KeyNotFoundException or OverflowException)
        {
            throw new CoverageHostReportMergeException($"host '{host.Host}': malformed Coverlet JSON ({exception.GetType().Name})");
        }
    }

    private static JsonElement.ObjectEnumerator Members(JsonElement element) =>
        element.ValueKind == JsonValueKind.Object
            ? element.EnumerateObject()
            : throw new FormatException("Expected a JSON object.");

    private static MethodReport ReadMethod(JsonProperty method)
    {
        var lines = new List<LineReport>();
        if (method.Value.TryGetProperty("Lines", out var lineMembers))
        {
            foreach (var line in Members(lineMembers))
            {
                lines.Add(new LineReport(int.Parse(line.Name, NumberStyles.None, CultureInfo.InvariantCulture), line.Value.GetInt64()));
            }
        }

        var branches = new List<BranchReport>();
        if (method.Value.TryGetProperty("Branches", out var branchItems))
        {
            foreach (var branch in branchItems.EnumerateArray())
            {
                branches.Add(new BranchReport(
                    branch.GetProperty("Line").GetInt32(),
                    branch.GetProperty("Offset").GetInt32(),
                    branch.GetProperty("EndOffset").GetInt32(),
                    branch.GetProperty("Path").GetInt32(),
                    branch.GetProperty("Ordinal").GetInt64(),
                    branch.GetProperty("Hits").GetInt64()));
            }
        }

        return new MethodReport(method.Name, lines, branches);
    }

    private static Dictionary<(string Module, string Document, string Class, string Method), MethodReport> Index(
        List<ModuleReport> modules,
        string host)
    {
        var index = new Dictionary<(string, string, string, string), MethodReport>();
        foreach (var (key, method) in Methods(modules))
        {
            if (!index.TryAdd(key, method))
            {
                throw new CoverageHostReportMergeException($"host '{host}': duplicate method '{method.Signature}'");
            }
        }

        return index;
    }

    /// <summary>Every method of a host's report with the identity two hosts must agree on.</summary>
    private static IEnumerable<((string Module, string Document, string Class, string Method) Key, MethodReport Method)> Methods(
        List<ModuleReport> modules) =>
        from module in modules
        from document in module.Documents
        from type in document.Classes
        from method in type.Methods
        select ((module.Name, document.Path, type.Name, method.Signature), method);

    private static void Add(
        Dictionary<(string Module, string Document, string Class, string Method), MethodReport> index,
        List<ModuleReport> other,
        string firstHost,
        string otherHost)
    {
        // Index the later host the same way as the first, so a method it reports twice is refused rather than
        // standing in for one it left out.
        var theirs = Index(other, otherHost);
        foreach (var (key, method) in theirs)
        {
            if (!index.TryGetValue(key, out var target))
            {
                throw Disagreement(firstHost, otherHost, $"method '{method.Signature}' is reported by only one of them");
            }

            AddMethod(target, method, firstHost, otherHost);
        }

        // Every method of the later host is one of the first host's, each once; equal counts make the sets equal.
        if (theirs.Count != index.Count)
        {
            throw Disagreement(firstHost, otherHost, $"{index.Count} and {theirs.Count} methods");
        }
    }

    private static void AddMethod(MethodReport target, MethodReport source, string firstHost, string otherHost)
    {
        if (target.Lines.Count != source.Lines.Count || target.Branches.Count != source.Branches.Count)
        {
            throw Disagreement(firstHost, otherHost, $"method '{target.Signature}' has a different number of lines or branch arms");
        }

        for (var i = 0; i < target.Lines.Count; i++)
        {
            if (target.Lines[i].Number != source.Lines[i].Number)
            {
                throw Disagreement(firstHost, otherHost, $"method '{target.Signature}' reports different lines");
            }

            target.Lines[i] = target.Lines[i] with { Hits = Sum(target.Lines[i].Hits, source.Lines[i].Hits) };
        }

        for (var i = 0; i < target.Branches.Count; i++)
        {
            var mine = target.Branches[i];
            var theirs = source.Branches[i];
            if (mine.Line != theirs.Line || mine.Offset != theirs.Offset || mine.EndOffset != theirs.EndOffset
                || mine.Path != theirs.Path || mine.Ordinal != theirs.Ordinal)
            {
                throw Disagreement(firstHost, otherHost, $"method '{target.Signature}' reports different branch arms");
            }

            target.Branches[i] = mine with { Hits = Sum(mine.Hits, theirs.Hits) };
        }
    }

    private static long Sum(long left, long right)
    {
        // Coverlet stores hits as nonnegative 32-bit integers. A count outside that range is not a Coverlet report,
        // and refusing it here also keeps the sum below from overflowing.
        if (left is < 0 or > int.MaxValue || right is < 0 or > int.MaxValue)
        {
            throw new CoverageHostReportMergeException("hit count outside the 32-bit range Coverlet writes");
        }

        // Saturate the same way Coverlet's own multi-process merge does.
        return Math.Min(int.MaxValue, left + right);
    }

    private static CoverageHostReportMergeException Disagreement(string firstHost, string otherHost, string detail) =>
        new($"hosts '{firstHost}' and '{otherHost}' disagree: {detail}");

    private static void Rewrite(XDocument template, List<ModuleReport> modules, string host)
    {
        var root = template.Root;
        if (root is null || root.Name.LocalName != "coverage")
        {
            throw new CoverageHostReportMergeException($"host '{host}': the Cobertura root element is not coverage");
        }

        var packages = root.Element("packages")?.Elements("package").ToArray() ?? [];
        if (packages.Length != modules.Count)
        {
            throw Template(host, $"{packages.Length} packages for {modules.Count} modules");
        }

        var total = default(Tally);
        for (var m = 0; m < modules.Count; m++)
        {
            var module = modules[m];
            var package = packages[m];
            if (!string.Equals((string?)package.Attribute("name"), Path.GetFileNameWithoutExtension(module.Name), StringComparison.Ordinal))
            {
                throw Template(host, $"package '{(string?)package.Attribute("name")}' does not match module '{module.Name}'");
            }

            var classElements = package.Element("classes")?.Elements("class").ToArray() ?? [];
            var classReports = module.Documents.SelectMany(document => document.Classes).ToArray();
            if (classElements.Length != classReports.Length)
            {
                throw Template(host, $"package '{module.Name}' has {classElements.Length} classes for {classReports.Length} reported");
            }

            var packageTally = default(Tally);
            for (var c = 0; c < classReports.Length; c++)
            {
                packageTally += RewriteClass(classElements[c], classReports[c], host);
            }

            SetRates(package, packageTally);
            total += packageTally;
        }

        SetRates(root, total);
        root.SetAttributeValue("lines-covered", total.LinesCovered.ToString(CultureInfo.InvariantCulture));
        root.SetAttributeValue("lines-valid", total.LinesValid.ToString(CultureInfo.InvariantCulture));
        root.SetAttributeValue("branches-covered", total.BranchesCovered.ToString(CultureInfo.InvariantCulture));
        root.SetAttributeValue("branches-valid", total.BranchesValid.ToString(CultureInfo.InvariantCulture));
    }

    private static Tally RewriteClass(XElement classElement, ClassReport report, string host)
    {
        if (!string.Equals((string?)classElement.Attribute("name"), report.Name, StringComparison.Ordinal))
        {
            throw Template(host, $"class '{(string?)classElement.Attribute("name")}' does not match '{report.Name}'");
        }

        // Coverlet writes no method element for a method without lines.
        var methodReports = report.Methods.Where(method => method.Lines.Count > 0).ToArray();
        var methodElements = classElement.Element("methods")?.Elements("method").ToArray() ?? [];
        if (methodElements.Length != methodReports.Length)
        {
            throw Template(host, $"class '{report.Name}' has {methodElements.Length} methods for {methodReports.Length} reported");
        }

        var classLines = classElement.Element("lines")?.Elements("line").ToArray() ?? [];
        var classLineIndex = 0;
        var classTally = default(Tally);
        for (var i = 0; i < methodReports.Length; i++)
        {
            var method = methodReports[i];
            var methodLines = methodElements[i].Element("lines")?.Elements("line").ToArray() ?? [];
            if (methodLines.Length != method.Lines.Count || classLineIndex + methodLines.Length > classLines.Length)
            {
                throw Template(host, $"method '{method.Signature}' has a different number of lines");
            }

            var methodTally = new Tally(0, method.Lines.Count, 0, method.Branches.Count);
            for (var l = 0; l < method.Lines.Count; l++)
            {
                var line = method.Lines[l];
                RewriteLine(methodLines[l], line, method, host);
                RewriteLine(classLines[classLineIndex++], line, method, host);
                if (line.Hits > 0)
                {
                    methodTally = methodTally with { LinesCovered = methodTally.LinesCovered + 1 };
                }
            }

            methodTally = methodTally with { BranchesCovered = method.Branches.Count(branch => branch.Hits > 0) };
            SetRates(methodElements[i], methodTally);
            classTally += methodTally;
        }

        if (classLineIndex != classLines.Length)
        {
            throw Template(host, $"class '{report.Name}' has lines outside its methods");
        }

        // Branch arms of methods without lines still count toward the class, as they do in Coverlet's summary.
        foreach (var method in report.Methods.Where(method => method.Lines.Count == 0))
        {
            classTally += new Tally(0, 0, method.Branches.Count(branch => branch.Hits > 0), method.Branches.Count);
        }

        SetRates(classElement, classTally);
        return classTally;
    }

    private static void RewriteLine(XElement element, LineReport line, MethodReport method, string host)
    {
        if (!string.Equals((string?)element.Attribute("number"), line.Number.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal))
        {
            throw Template(host, $"method '{method.Signature}' reports different lines");
        }

        element.SetAttributeValue("hits", line.Hits.ToString(CultureInfo.InvariantCulture));
        var arms = method.Branches.Where(branch => branch.Line == line.Number).ToArray();
        var isBranch = string.Equals((string?)element.Attribute("branch"), "True", StringComparison.OrdinalIgnoreCase);
        if (isBranch != arms.Length > 0)
        {
            throw Template(host, $"method '{method.Signature}' line {line.Number} disagrees on being a branch");
        }

        if (!isBranch)
        {
            return;
        }

        var covered = arms.Count(arm => arm.Hits > 0);
        element.SetAttributeValue(
            "condition-coverage",
            $"{Percent(covered, arms.Length).ToString(CultureInfo.InvariantCulture)}% ({covered.ToString(CultureInfo.InvariantCulture)}/{arms.Length.ToString(CultureInfo.InvariantCulture)})");
        var conditions = element.Element("conditions")?.Elements("condition").ToArray() ?? [];
        var byOffset = arms.GroupBy(arm => arm.Offset).ToArray();
        if (conditions.Length != byOffset.Length)
        {
            throw Template(host, $"method '{method.Signature}' line {line.Number} has a different number of conditions");
        }

        for (var i = 0; i < byOffset.Length; i++)
        {
            if (!string.Equals((string?)conditions[i].Attribute("number"), byOffset[i].Key.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal))
            {
                throw Template(host, $"method '{method.Signature}' line {line.Number} reports different conditions");
            }

            conditions[i].SetAttributeValue(
                "coverage",
                $"{Percent(byOffset[i].Count(arm => arm.Hits > 0), byOffset[i].Count()).ToString(CultureInfo.InvariantCulture)}%");
        }
    }

    private static void SetRates(XElement element, Tally tally)
    {
        element.SetAttributeValue("line-rate", (Percent(tally.LinesCovered, tally.LinesValid) / 100).ToString(CultureInfo.InvariantCulture));
        element.SetAttributeValue("branch-rate", (Percent(tally.BranchesCovered, tally.BranchesValid) / 100).ToString(CultureInfo.InvariantCulture));
    }

    // Coverlet's own rounding: floor to two decimal places, and 100 when there is nothing to cover.
    private static double Percent(double covered, double total) =>
        total <= 0 ? 100D : Math.Floor(covered / total * 10000) / 100;

    private static CoverageHostReportMergeException Template(string host, string detail) =>
        new($"host '{host}': the Cobertura report does not match its JSON report: {detail}");

    private sealed record ModuleReport(string Name, List<DocumentReport> Documents);

    private sealed record DocumentReport(string Path, List<ClassReport> Classes);

    private sealed record ClassReport(string Name, List<MethodReport> Methods);

    private sealed record MethodReport(string Signature, List<LineReport> Lines, List<BranchReport> Branches);

    private readonly record struct LineReport(int Number, long Hits);

    private readonly record struct BranchReport(int Line, int Offset, int EndOffset, int Path, long Ordinal, long Hits);

    private readonly record struct Tally(int LinesCovered, int LinesValid, int BranchesCovered, int BranchesValid)
    {
        public static Tally operator +(Tally left, Tally right) => new(
            left.LinesCovered + right.LinesCovered,
            left.LinesValid + right.LinesValid,
            left.BranchesCovered + right.BranchesCovered,
            left.BranchesValid + right.BranchesValid);
    }
}
