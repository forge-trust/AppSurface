using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using static ForgeTrust.AppSurface.Evidence.Validation.PathPolicyCompilerPaths;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Runs the path rules on the compiler's own trees, references and generated symbols during a policy build.</summary>
/// <remarks>The single informational diagnostic carries the complete compilation, including clean inputs.
/// It is collected via the compiler's private SARIF log. Only the verifier can decide which occurrences
/// are new or excepted. Normal product builds do not reference this analyzer.</remarks>
[SuppressMessage("MicrosoftCodeAnalysisCorrectness", "RS1041",
    Justification = "Private SDK-only analyzer loaded by the same .NET 10 compiler as the validator. It never ships to IDEs or consumers.")]
[SuppressMessage("MicrosoftCodeAnalysisCorrectness", "RS1036",
    Justification = "The host is the validation CLI, whose Git, console and MSBuild commands require I/O. The analyzer uses compiler callbacks only.")]
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class PathPolicyAnalyzer : DiagnosticAnalyzer
{
    internal const string RequestProperty = "AppSurfacePathPolicyRequest";
    internal const string DiagnosticId = "ASPATH001";
    internal const string Payload = "pathPolicy";
    private static readonly DiagnosticDescriptor Complete = new(DiagnosticId, "Filesystem path analysis",
        "Analyzed {0} path-policy inputs", "AppSurface", DiagnosticSeverity.Info, isEnabledByDefault: true,
        customTags: [WellKnownDiagnosticTags.NotConfigurable, WellKnownDiagnosticTags.CompilationEnd]);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [Complete];

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.Analyze | GeneratedCodeAnalysisFlags.ReportDiagnostics);
        context.RegisterCompilationStartAction(Analyze);
    }

    private static void Analyze(CompilationStartAnalysisContext context)
    {
        var properties = context.Options.AnalyzerConfigOptionsProvider.GlobalOptions;
        if (!properties.TryGetValue("build_property." + RequestProperty, out var encoded) || string.IsNullOrEmpty(encoded))
            return;

        var inputs = JsonSerializer.Deserialize<PathPolicyAnalyzerInputs>(Convert.FromBase64String(encoded),
            PathPolicyVerifier.ReportOptions) ?? throw new InvalidOperationException("Missing path analysis request.");
        var request = inputs.Request;
        var selected = inputs.Paths.ToHashSet(StringComparer.Ordinal);
        var isTest = properties.TryGetValue("build_property.IsTestProject", out var test) && CompilerCapture.ParseTestFlag(test);
        var sources = new ConcurrentDictionary<string, List<PathPolicyVerifier.Occurrence>>(StringComparer.Ordinal);
        context.RegisterSemanticModelAction(model =>
        {
            var path = model.SemanticModel.SyntaxTree.FilePath;
            if (!Path.IsPathFullyQualified(path) || !IsContainedBy(request.Root, path))
                return;

            var relative = RelativePath(request.Root, path);
            if (!selected.Contains(relative))
                return;

            var input = new PathPolicySourceContext(relative, request.Owner, isTest, model.SemanticModel);
            if (!sources.TryAdd(relative, PathPolicyVerifier.AnalyzeSource(input, model.CancellationToken)))
                throw new InvalidOperationException($"Duplicate compiler input '{relative}'.");
        });
        context.RegisterCompilationEndAction(end =>
        {
            var report = new PathPolicyAnalyzerReport(request, isTest, new(sources, StringComparer.Ordinal));
            var payload = JsonSerializer.Serialize(report, PathPolicyVerifier.ReportOptions);
            end.ReportDiagnostic(Diagnostic.Create(Complete, Location.None,
                ImmutableDictionary<string, string?>.Empty.Add(Payload, payload), sources.Count));
        });
    }
}

/// <summary>Unique compilation identity passed through the SDK-generated editorconfig for one explicit owner.</summary>
internal sealed record PathPolicyAnalyzerRequest(string Root, PathPolicyOwner Owner, string Attempt);

/// <summary>Restricts callbacks to evaluated candidates, retaining the Git spelling used in exception keys.</summary>
internal sealed record PathPolicyAnalyzerInputs(PathPolicyAnalyzerRequest Request, string[] Paths);

/// <summary>Compiler result keyed by repository-relative path. An empty findings list proves the file was scanned.</summary>
internal sealed record PathPolicyAnalyzerReport(PathPolicyAnalyzerRequest Request, bool IsTest,
    Dictionary<string, List<PathPolicyVerifier.Occurrence>> Sources);

/// <summary>Reuses compiler findings only after the SDK's independent capture confirms the source list and identity.</summary>
/// <param name="Report">Verified findings for the requested compiler inputs, including clean sources.</param>
/// <param name="CompilerSourcePaths">Absolute source paths confirmed by the compiler command line.</param>
/// <param name="Model">Retained only when staged programs need the owner's symbols.</param>
internal sealed record AnalyzedProject(PathPolicyAnalyzerReport Report, IReadOnlySet<string> CompilerSourcePaths,
    LoadedProjectContext? Model = null)
    : CapturedProject(Report.Request.Owner, Report.IsTest, CompilerSourcePaths)
{
    /// <inheritdoc />
    internal override LoadedProjectContext? FixtureModel => Model;

    /// <inheritdoc />
    internal override PathPolicySourceContext Source(string fullPath, string relativePath, bool expanded) =>
        new(relativePath, Owner, IsTest, null, expanded) { HostedFindings = Report.Sources[relativePath] };
}
