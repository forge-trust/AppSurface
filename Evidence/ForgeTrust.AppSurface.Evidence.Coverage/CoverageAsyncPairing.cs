using System.Globalization;
using System.Xml.Linq;

namespace ForgeTrust.AppSurface.Evidence.Coverage;

/// <summary>
/// Projects symbol-confirmed async observations between retained coverage report copies.
/// </summary>
internal static class CoverageAsyncPairing
{
    /// <summary>Projects eligible async observations for composition. The primary report is first.</summary>
    /// <remarks>Unpaired reports keep their original documents. Paired reports are copied before promotion.
    /// Pass the original inputs to independent verification.</remarks>
    internal static IReadOnlyList<(XDocument Document, string SourceRoot)> Project(
        IReadOnlyList<CoverageFanInCompositionInput> inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        var result = inputs.Select(input => (input.Document, input.SourceRoot)).ToArray();

        if (inputs.Count < 2 || inputs[0].CompilerMethods.Count == 0)
        {
            return result;
        }

        var primarySymbols = inputs[0].CompilerMethods;
        var primaryMethods = GetUniqueMethods(primarySymbols);
        // Keep every symbol in the ownership lookup, including duplicates excluded from pairing.
        var primaryOwners = primarySymbols.ToLookup(method =>
            (method.Assembly, GetProjectedClassName(method.SourceType), method.File, method.SourceMethod));
        var promotions = new Dictionary<XElement, LinePromotion>();
        ProjectedReport? primaryReport = null;
        for (var index = 1; index < inputs.Count; index++)
        {
            var nativeMethods = GetUniqueMethods(inputs[index].CompilerMethods);
            var pairs = primaryMethods.Select(entry => (Primary: entry.Value, Native: nativeMethods.GetValueOrDefault(entry.Key)))
                .Where(pair => pair.Native is not null && pair.Primary.Fingerprint == pair.Native.Fingerprint)
                .ToArray();
            if (pairs.Length == 0) continue;

            primaryReport ??= new ProjectedReport(inputs[0]);
            var nativeReport = new ProjectedReport(inputs[index]);
            result[index] = (nativeReport.Document, inputs[index].SourceRoot);
            foreach (var pair in pairs)
                AddObservations(primaryReport, pair.Primary, primaryOwners, nativeReport, pair.Native!, promotions);
        }
        if (primaryReport is null) return result;
        result[0] = (primaryReport.Document, inputs[0].SourceRoot);

        foreach (var (line, promotion) in promotions)
        {
            if (promotion.Hits > 0)
                line.SetAttributeValue("hits", promotion.Hits.ToString(CultureInfo.InvariantCulture));
            if (promotion.FullBranches is { } branches)
            {
                var denominator = branches.ToString(CultureInfo.InvariantCulture);
                line.SetAttributeValue("condition-coverage", $"100% ({denominator}/{denominator})");
            }
        }

        return result;
    }

    private static Dictionary<(string Assembly, string File, string SourceType, string SourceMethod, string StateMachineType), CoverageAsyncMethod> GetUniqueMethods(
        IReadOnlyList<CoverageAsyncMethod> methods)
    {
        return methods
            .GroupBy(method => (method.Assembly, method.File, method.SourceType, method.SourceMethod, method.StateMachineType))
            .Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single());
    }

    private static void AddObservations(
        ProjectedReport sourceReport,
        CoverageAsyncMethod sourceMetadata,
        ILookup<(string Assembly, string ClassName, string File, string Method), CoverageAsyncMethod> sourceOwners,
        ProjectedReport generatedReport,
        CoverageAsyncMethod generatedMetadata,
        Dictionary<XElement, LinePromotion> promotions)
    {
        var sourceClass = sourceReport.FindSourceClass(sourceMetadata, out var projectedClassName);
        var generatedClass = generatedReport.FindUniqueClass(generatedMetadata.Assembly,
            generatedMetadata.StateMachineType, generatedMetadata.File);
        if (sourceClass is null || generatedClass is null)
        {
            return;
        }

        var sourceMethod = FindUniqueMethod(sourceClass, sourceMetadata.SourceMethod);
        var moveNext = FindUniqueMethod(generatedClass, "MoveNext");
        if (sourceMethod is null || moveNext is null
            || sourceMethod.Elements("lines").Take(2).Count() != 1
            || moveNext.Elements("lines").Take(2).Count() != 1)
        {
            return;
        }

        var sourceRows = sourceReport.GetMethodRows(sourceClass);
        var generatedRows = generatedReport.GetMethodRows(generatedClass);
        var projectedOwners = projectedClassName is null ? null
            : sourceOwners[(sourceMetadata.Assembly, projectedClassName, sourceMetadata.File, sourceMetadata.SourceMethod)];
        foreach (var lineNumber in sourceMetadata.Lines.Intersect(generatedMetadata.Lines))
        {
            if (projectedOwners is not null && projectedOwners.Count(symbol => symbol.Lines.Contains(lineNumber)) != 1)
            {
                continue;
            }

            var sourceLine = sourceRows.GetValueOrDefault(lineNumber);
            var generatedLine = generatedRows.GetValueOrDefault(lineNumber);
            if (sourceLine is null || sourceLine.Parent?.Parent != sourceMethod
                || generatedLine is null || generatedLine.Parent?.Parent != moveNext)
            {
                continue;
            }

            var sourceObservation = ReadObservation(sourceLine);
            var generatedObservation = ReadObservation(generatedLine);
            if (sourceObservation is null || generatedObservation is null
                || !HaveSameBranchDenominator(sourceObservation, generatedObservation))
            {
                continue;
            }

            AddPromotion(sourceObservation, generatedLine, generatedObservation, promotions);
            AddPromotion(generatedObservation, sourceLine, sourceObservation, promotions);

            AddClassPromotion(sourceClass, sourceObservation, generatedClass, generatedObservation, lineNumber, promotions);
        }
    }

    private static bool TryGetOuterClassName(string sourceType, out string outerClassName)
    {
        var nestingSeparator = sourceType.IndexOf('/');
        if (nestingSeparator <= 0 || nestingSeparator == sourceType.Length - 1)
        {
            outerClassName = string.Empty;
            return false;
        }

        outerClassName = sourceType[..nestingSeparator];
        return true;
    }

    private static string GetProjectedClassName(string sourceType)
    {
        return TryGetOuterClassName(sourceType, out var outerClassName) ? outerClassName : sourceType;
    }

    private static XElement? FindUniqueMethod(XElement sourceClass, string methodName)
    {
        var methods = sourceClass.Elements("methods")
            .SelectMany(container => container.Elements("method"))
            .Where(method => string.Equals(method.Attribute("name")?.Value, methodName, StringComparison.Ordinal))
            .ToArray();
        return methods.Length == 1 ? methods[0] : null;
    }

    private static bool TryFindUniqueLine(XElement owner, int lineNumber, out XElement line)
    {
        var containers = owner.Elements("lines").ToArray();
        if (containers.Length != 1)
        {
            line = null!;
            return false;
        }

        var matches = containers[0].Elements("line")
            .Where(candidate => ReadLineNumber(candidate) == lineNumber)
            .ToArray();
        line = matches.Length == 1 ? matches[0] : null!;
        return matches.Length == 1;
    }

    private static void AddClassPromotion(
        XElement sourceClass,
        LineObservation sourceMethodObservation,
        XElement generatedClass,
        LineObservation generatedMethodObservation,
        int lineNumber,
        Dictionary<XElement, LinePromotion> promotions)
    {
        if (!TryFindUniqueLine(sourceClass, lineNumber, out var sourceClassLine)
            || !TryFindUniqueLine(generatedClass, lineNumber, out var generatedClassLine))
        {
            return;
        }

        var sourceClassObservation = ReadObservation(sourceClassLine);
        var generatedClassObservation = ReadObservation(generatedClassLine);
        if (sourceClassObservation is null || generatedClassObservation is null
            || sourceClassObservation != sourceMethodObservation
            || generatedClassObservation != generatedMethodObservation)
        {
            return;
        }

        AddPromotion(sourceClassObservation, generatedClassLine, generatedClassObservation, promotions);
        AddPromotion(generatedClassObservation, sourceClassLine, sourceClassObservation, promotions);
    }

    private static int? ReadLineNumber(XElement line) =>
        int.TryParse(line.Attribute("number")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
            ? number : null;

    private static void AddPromotion(
        LineObservation sourceObservation,
        XElement targetLine,
        LineObservation targetObservation,
        Dictionary<XElement, LinePromotion> promotions)
    {
        var hit = targetObservation.Hits == 0 ? sourceObservation.Hits : 0;
        var fullBranches = sourceObservation.Hits > 0 && sourceObservation.HasBranches
            && sourceObservation.CoveredBranches == sourceObservation.ValidBranches
            && targetObservation.CoveredBranches < targetObservation.ValidBranches
            ? sourceObservation.ValidBranches : (long?)null;
        if (hit == 0 && fullBranches is null) return;
        var existing = promotions.GetValueOrDefault(targetLine);
        promotions[targetLine] = new LinePromotion(Math.Max(existing.Hits, hit), existing.FullBranches ?? fullBranches);
    }

    private static bool HaveSameBranchDenominator(LineObservation left, LineObservation right)
    {
        return left.HasBranches == right.HasBranches && left.ValidBranches == right.ValidBranches;
    }

    private static LineObservation? ReadObservation(XElement line)
    {
        if (!long.TryParse(line.Attribute("hits")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var hits)
            || hits < 0)
            return null;
        var flag = line.Attribute("branch")?.Value;
        var hasBranches = string.Equals(flag, "true", StringComparison.OrdinalIgnoreCase);
        if (hasBranches != (line.Attribute("condition-coverage") is not null)
            || (!hasBranches && !string.Equals(flag, "false", StringComparison.OrdinalIgnoreCase)))
            return null;

        var (covered, valid) = CoverageFanInComposer.ReadBranchCounts(line);
        return new LineObservation(hits, hasBranches, covered, valid);
    }

    /// <summary>Owns the normalized report copy and indexes its classes and method rows for pairing.</summary>
    private sealed class ProjectedReport
    {
        private readonly Dictionary<(string? Assembly, string? Name, string? File), XElement?> classes = new();
        private readonly Dictionary<XElement, Dictionary<int, XElement?>> methodRows = new();

        internal ProjectedReport(CoverageFanInCompositionInput input)
        {
            Document = CoverageFanInComposer.NormalizePaths(new XDocument(input.Document), input.SourceRoot);
            var packages = Document.Root?.Elements("packages").Elements("package") ?? [];
            foreach (var package in packages)
            {
                var assembly = (string?)package.Attribute("name");
                foreach (var coverageClass in package.Elements("classes").Elements("class"))
                {
                    var key = (assembly, (string?)coverageClass.Attribute("name"), (string?)coverageClass.Attribute("filename"));
                    if (!classes.TryAdd(key, coverageClass))
                        classes[key] = null;
                }
            }
        }

        /// <summary>The report copy that receives the deferred promotions.</summary>
        internal XDocument Document { get; }

        /// <summary>Returns a uniquely named source class. An absent nested class can fall back to its outer class.</summary>
        internal XElement? FindSourceClass(CoverageAsyncMethod metadata, out string? projectedClassName)
        {
            projectedClassName = null;
            // A present key with a null value is ambiguous and cannot fall back.
            if (classes.TryGetValue((metadata.Assembly, metadata.SourceType, metadata.File), out var exactClass))
                return exactClass;

            if (!TryGetOuterClassName(metadata.SourceType, out var outerClassName))
                return null;

            var outerClass = FindUniqueClass(metadata.Assembly, outerClassName, metadata.File);
            if (outerClass is not null)
                projectedClassName = outerClassName;
            return outerClass;
        }

        /// <summary>Returns the class when exactly one row matches the assembly, type and normalized file.</summary>
        internal XElement? FindUniqueClass(string assembly, string typeName, string file) =>
            classes.GetValueOrDefault((assembly, typeName, file));

        /// <summary>Returns the sole method row for each line, or a null entry when multiple rows claim it.</summary>
        internal IReadOnlyDictionary<int, XElement?> GetMethodRows(XElement sourceClass)
        {
            if (methodRows.TryGetValue(sourceClass, out var rows)) return rows;

            rows = new Dictionary<int, XElement?>();
            foreach (var line in sourceClass.Elements("methods").Elements("method").Elements("lines").Elements("line"))
            {
                if (ReadLineNumber(line) is { } number && !rows.TryAdd(number, line))
                    rows[number] = null;
            }
            methodRows.Add(sourceClass, rows);
            return rows;
        }
    }

    private readonly record struct LinePromotion(long Hits, long? FullBranches);

    private sealed record LineObservation(long Hits, bool HasBranches, long CoveredBranches, long ValidBranches);
}
