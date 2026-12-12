using System.Globalization;
using System.Xml.Linq;

namespace ForgeTrust.AppSurface.Evidence.Coverage;

internal static partial class CoverageFanInIndependentVerifier
{
    /// <summary>Computes the async profile's permitted changes to original points before merging report facts.</summary>
    /// <remarks>Each report has its own promotion table. Pairing always reads the original points so a promoted hit
    /// cannot become evidence for another report. Original XML and branch denominators are preserved.</remarks>
    private static Dictionary<XElement, Point>?[] DeriveAsyncPromotions(
        IReadOnlyList<(XDocument Document, string SourceRoot)> inputs,
        IReadOnlyList<IReadOnlyList<CoverageAsyncMethod>> metadata)
    {
        var promotions = new Dictionary<XElement, Point>?[inputs.Count];
        if (inputs.Count < 2 || metadata.Count != inputs.Count || metadata[0].Count == 0)
            return promotions;

        var sourceSymbols = metadata[0];
        var sourceIdentities = sourceSymbols.ToLookup(SymbolIdentity);
        AsyncReport? sourceReport = null;
        for (var index = 1; index < inputs.Count; index++)
        {
            var pairs = (
                from candidates in metadata[index].GroupBy(SymbolIdentity)
                let generated = Unique(candidates)
                let source = Unique(sourceIdentities[candidates.Key])
                where source is not null && generated is not null && source.Fingerprint == generated.Fingerprint
                select (Source: source!, Generated: generated!)).ToArray();
            if (pairs.Length == 0) continue;

            sourceReport ??= new AsyncReport(inputs[0]);
            var generatedReport = new AsyncReport(inputs[index]);
            promotions[0] = sourceReport.Promotions;
            promotions[index] = generatedReport.Promotions;
            foreach (var (source, generated) in pairs)
                RecordPermittedAsyncPromotions(sourceReport, source, sourceSymbols, generatedReport, generated);
        }

        return promotions;
    }

    private static (string Assembly, string File, string Type, string Method, string StateMachine) SymbolIdentity(
        CoverageAsyncMethod method) => (method.Assembly, method.File, method.SourceType, method.SourceMethod, method.StateMachineType);

    private static void RecordPermittedAsyncPromotions(AsyncReport sourceReport, CoverageAsyncMethod source,
        IReadOnlyList<CoverageAsyncMethod> sourceSymbols, AsyncReport generatedReport, CoverageAsyncMethod generated)
    {
        var sourceClasses = sourceReport.Classes[(source.Assembly, source.SourceType, source.File)];
        var outer = OuterType(source.SourceType);
        var flattened = !sourceClasses.Any() && outer != source.SourceType;
        var sourceClass = Unique(flattened ? sourceReport.Classes[(source.Assembly, outer, source.File)] : sourceClasses);
        var generatedClass = Unique(generatedReport.Classes[(generated.Assembly, generated.StateMachineType, generated.File)]);
        if (sourceClass is null || generatedClass is null) return;

        var sourceMethod = Unique(sourceClass.Elements("methods").Elements("method")
            .Where(method => (string?)method.Attribute("name") == source.SourceMethod));
        var generatedMethod = Unique(generatedClass.Elements("methods").Elements("method")
            .Where(method => (string?)method.Attribute("name") == "MoveNext"));
        if (sourceMethod is null || generatedMethod is null) return;

        // Count all method rows, including sibling methods and repeated points on one line.
        var sourceOwners = MethodLinesByNumber(sourceClass);
        var generatedOwners = MethodLinesByNumber(generatedClass);
        var sourceClassLines = sourceClass.Elements("lines").Take(2).ToArray();
        var generatedClassLines = generatedClass.Elements("lines").Take(2).ToArray();
        foreach (var number in source.Lines.Intersect(generated.Lines))
        {
            if (flattened && sourceSymbols.Count(symbol => symbol.Assembly == source.Assembly && symbol.File == source.File
                && symbol.SourceMethod == source.SourceMethod && OuterType(symbol.SourceType) == outer
                && symbol.Lines.Contains(number)) != 1)
                continue;

            var left = Unique(sourceOwners[number]);
            var right = Unique(generatedOwners[number]);
            if (!IsSingleMethodPoint(left, sourceMethod) || !IsSingleMethodPoint(right, generatedMethod)
                || ReadAsyncPoint(left) is not { } leftPoint || ReadAsyncPoint(right) is not { } rightPoint
                || leftPoint.BranchValid != rightPoint.BranchValid)
                continue;

            PermitPromotion(sourceReport, left!, leftPoint, rightPoint);
            PermitPromotion(generatedReport, right!, rightPoint, leftPoint);

            if (sourceClassLines.Length != 1 || generatedClassLines.Length != 1) continue;
            var leftClass = Unique(sourceClassLines[0].Elements("line").Where(line => HasNumber(line, number)));
            var rightClass = Unique(generatedClassLines[0].Elements("line").Where(line => HasNumber(line, number)));
            if (ReadAsyncPoint(leftClass) == leftPoint && ReadAsyncPoint(rightClass) == rightPoint)
            {
                PermitPromotion(sourceReport, leftClass!, leftPoint, rightPoint);
                PermitPromotion(generatedReport, rightClass!, rightPoint, leftPoint);
            }
        }
    }

    private static ILookup<int, XElement> MethodLinesByNumber(XElement cls) =>
        cls.Elements("methods").Elements("method").Elements("lines").Elements("line")
            .ToLookup(line => int.TryParse((string?)line.Attribute("number"), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var number) ? number : 0);

    private static bool HasNumber(XElement line, int number) =>
        int.TryParse((string?)line.Attribute("number"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
        && value == number;

    private static bool IsSingleMethodPoint(XElement? line, XElement method) =>
        line is not null && line.Parent?.Parent == method && method.Elements("lines").Take(2).Count() == 1;

    private static Point? ReadAsyncPoint(XElement? line)
    {
        if (line is null || !int.TryParse((string?)line.Attribute("hits"), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var hits) || hits < 0)
            return null;
        var flag = (string?)line.Attribute("branch");
        var hasBranchCounts = line.Attribute("condition-coverage") is not null;
        if (!string.Equals(flag, hasBranchCounts ? "true" : "false", StringComparison.OrdinalIgnoreCase))
            return null;
        var (covered, valid) = ReadBranches(line);
        return new(hits, covered, valid);
    }

    private static void PermitPromotion(AsyncReport report, XElement target, Point original, Point counterpart)
    {
        var prior = report.Promotions.GetValueOrDefault(target, original);
        var hits = original.Hits == 0 ? Math.Max(prior.Hits, counterpart.Hits) : original.Hits;
        var branches = counterpart.Hits > 0 && counterpart.BranchCovered == original.BranchValid
            ? original.BranchValid : prior.BranchCovered;
        var permitted = new Point(hits, branches, original.BranchValid);
        if (permitted != original) report.Promotions[target] = permitted;
    }

    private static T? Unique<T>(IEnumerable<T> candidates) where T : class
    {
        using var entries = candidates.GetEnumerator();
        if (!entries.MoveNext()) return null;
        var first = entries.Current;
        return entries.MoveNext() ? null : first;
    }

    private static string OuterType(string type)
    {
        var slash = type.IndexOf('/');
        return slash > 0 && slash < type.Length - 1 ? type[..slash] : type;
    }

    private sealed class AsyncReport((XDocument Document, string SourceRoot) input)
    {
        internal ILookup<(string Package, string Name, string File), XElement> Classes { get; } =
            Root(input.Document, CompositionError).Elements("packages").Elements("package")
                .Elements("classes").Elements("class")
                .ToLookup(cls => ((string?)cls.Parent?.Parent?.Attribute("name") ?? string.Empty,
                    RequiredAttribute(cls, "name"),
                    ResolveSourcePath(input.Document, RequiredAttribute(cls, "filename"), input.SourceRoot, CompositionError)));

        internal Dictionary<XElement, Point> Promotions { get; } = new();
    }
}
