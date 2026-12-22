using System.Text.Json;
using System.Xml.Linq;
using ForgeTrust.AppSurface.Core;

namespace ForgeTrust.AppSurface.Evidence.Validation;

internal static partial class PathPolicyCompilation
{
    // Keep each log private to one explicit top-level compiler invocation. In particular, never
    // overwrite a project's own diagnostics or inject this analyzer into its dependencies.
    private static void AttachAnalyzer(XElement targets, CompilerWorkspace workspace,
        IReadOnlyList<ProjectCaptureKey> group, string directory)
    {
        foreach (var key in group)
        {
            if (!workspace.AnalyzerPaths.TryGetValue(key, out var paths) || paths.Length == 0)
                continue;
            var request = new PathPolicyAnalyzerRequest(workspace.SnapshotRoot, workspace.OwnerFor(key), directory);
            var inputs = new PathPolicyAnalyzerInputs(request, paths);
            var encoded = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(inputs, PathPolicyVerifier.ReportOptions));
            var project = PathPolicyMsBuild.EscapePath(key.ProjectPath);
            var log = PathPolicyMsBuild.EscapePath(AnalysisLog(directory, key));
            targets.Add(new XElement("PropertyGroup",
                new XAttribute("Condition", $"'$(MSBuildProjectFullPath)' == '{project}' and '$(ErrorLog)' == ''"),
                new XElement(PathPolicyAnalyzer.RequestProperty, encoded),
                new XElement("ErrorLog", log + ",version=2.1")));
        }

        targets.Add(new XElement("ItemGroup",
            new XAttribute("Condition", $"'$({PathPolicyAnalyzer.RequestProperty})' != ''"),
            new XElement("CompilerVisibleProperty", new XAttribute("Include", PathPolicyAnalyzer.RequestProperty)),
            new XElement("CompilerVisibleProperty", new XAttribute("Include", "IsTestProject")),
            new XElement("Analyzer", new XAttribute("Include", PathPolicyMsBuild.EscapePath(typeof(PathPolicyAnalyzer).Assembly.Location)))));
    }

    private static string AnalysisLog(string directory, ProjectCaptureKey key) =>
        PathUtils.PathUnder(directory, PathPolicyCompilerPaths.Hash(key.ProjectPath + "|" + key.TargetFramework) + ".sarif");

    private static async Task<PathPolicyAnalyzerReport?> ReadAnalysisAsync(CompilerWorkspace workspace,
        string directory, ProjectCaptureKey key, CancellationToken cancellationToken)
    {
        var file = AnalysisLog(directory, key);
        if (!File.Exists(file))
            return null;
        await using var stream = File.OpenRead(file);
        using var sarif = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        return ReadAnalyzerResult(sarif.RootElement, new(workspace.SnapshotRoot, workspace.OwnerFor(key), directory));
    }

    /// <summary>Validates an isolated compiler diagnostic. Missing completion requires full local reconstruction.</summary>
    /// <remarks>Never interpret an empty diagnostics list as proof of a clean compilation.</remarks>
    internal static PathPolicyAnalyzerReport? ReadAnalyzerResult(JsonElement sarif, PathPolicyAnalyzerRequest expected)
    {
        var results = sarif.GetProperty("runs").EnumerateArray()
            .SelectMany(run => run.GetProperty("results").EnumerateArray())
            .Where(result => result.GetProperty("ruleId").GetString() == PathPolicyAnalyzer.DiagnosticId).ToArray();
        if (results.Length == 0)
            return null;
        if (results.Length != 1)
            throw new InvalidDataException($"Duplicate compiler analysis for '{expected.Owner}'.");

        var json = results[0].GetProperty("properties").GetProperty("customProperties")
            .GetProperty(PathPolicyAnalyzer.Payload).GetString();
        var report = JsonSerializer.Deserialize<PathPolicyAnalyzerReport>(json ?? "", PathPolicyVerifier.ReportOptions);
        if (report is null || report.Request != expected || report.Sources.Any(pair =>
            pair.Value is null || pair.Value.Any(finding => finding is null || finding.Owner != expected.Owner || finding.Path != pair.Key)))
            throw new InvalidDataException($"Invalid compiler analysis for '{expected.Owner}'.");
        return report;
    }
}
