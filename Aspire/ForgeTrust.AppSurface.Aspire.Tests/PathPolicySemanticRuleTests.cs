using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using ForgeTrust.AppSurface.Evidence.Validation;
using ForgeTrust.AppSurface.Testing;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace ForgeTrust.AppSurface.Aspire.Tests;

public sealed class PathPolicySemanticRuleTests
{
    private static readonly MetadataReference[] References = GetFrameworkReferences();

    [Theory]
    [InlineData(null, false)]
    [InlineData("false", false)]
    [InlineData("True", true)]
    public async Task Analyzer_ReportsSelectedCompilerInputsWithTheSameFindingsAsLocalBinding(string? testFlag, bool isTest)
    {
        var root = TestPathUtils.PathUnder(AppContext.BaseDirectory, "snapshot");
        var request = new PathPolicyAnalyzerRequest(root, new("src/Sample.csproj", "net10.0", "Debug"), "first");
        const string relative = "src/Paths.cs";
        const string clean = "src/Clean.cs";
        const string source = """
            using System.IO;
            public class Paths
            {
                public bool Read(string root)
                {
                    var file = $"{root}/input.txt";
                    return File.Exists(file) || File.Exists(Path.Combine(root, "child"));
                }
            }
            """;
        var tree = CSharpSyntaxTree.ParseText(source, path: TestPathUtils.PathUnder(root, "src", "Paths.cs"));
        var compilation = CSharpCompilation.Create("HostedPathRules",
            [
                tree,
                CSharpSyntaxTree.ParseText("// Clean", path: TestPathUtils.PathUnder(root, "src", "Clean.cs")),
                CSharpSyntaxTree.ParseText("// Other spelling", path: TestPathUtils.PathUnder(root, "src", "Other.cs")),
                CSharpSyntaxTree.ParseText("// Unselected", path: TestPathUtils.PathUnder(root, "BuildOnly.cs")),
                CSharpSyntaxTree.ParseText("// Outside", path: TestPathUtils.PathUnder(AppContext.BaseDirectory, "Outside.cs")),
                CSharpSyntaxTree.ParseText("// Generated", path: "Relative.cs")
            ], References, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var inputs = new PathPolicyAnalyzerInputs(request, [relative, clean, "src/other.cs", "Relative.cs", "Outside.cs"]);
        var diagnostics = await RunAnalyzerAsync(compilation, EncodeInputs(inputs), testFlag);
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("ASPATH001", diagnostic.Id);
        Assert.Equal(DiagnosticSeverity.Info, diagnostic.Severity);
        var payload = diagnostic.Properties["pathPolicy"];
        Assert.NotNull(payload);
        var report = JsonSerializer.Deserialize<PathPolicyAnalyzerReport>(payload, PathPolicyVerifier.ReportOptions);
        Assert.NotNull(report);
        Assert.Equal(request, report.Request);
        Assert.Equal(isTest, report.IsTest);
        Assert.Equal([clean, relative], report.Sources.Keys.Order(StringComparer.Ordinal));
        Assert.Empty(report.Sources[clean]);

        var captured = new AnalyzedProject(report, new HashSet<string> { tree.FilePath });
        var hosted = captured.Source(tree.FilePath, relative, expanded: true);
        Assert.True(hosted.ExpandedOwner);
        var findings = Assert.IsType<AnalyzedSourceContext>(hosted).Findings;
        Assert.Same(findings, hosted.GetFindings(CancellationToken.None));
        Assert.Contains(findings, finding => finding.Rule == "Path.Combine");
        Assert.Contains(findings, finding => finding.SinkStart is not null);
        Assert.All(findings, finding => Assert.Equal(
            isTest ? PathPolicyVerifier.PathHelper.TestPathUnder : PathPolicyVerifier.PathHelper.ProductionPathUnder, finding.Helper));
        var local = PathPolicyVerifier.AnalyzeSource(new(relative, request.Owner, isTest, compilation.GetSemanticModel(tree)), CancellationToken.None);
        Assert.Equal(JsonSerializer.Serialize(local, PathPolicyVerifier.ReportOptions),
            JsonSerializer.Serialize(findings, PathPolicyVerifier.ReportOptions));

        // A completion for another file or a different owner must not authorize even valid findings.
        var altered = new PathPolicyAnalyzerReport(request, isTest, new() { [clean] = [.. findings] });
        Assert.Throws<InvalidDataException>(() => ReadReport(altered));
        altered.Sources.Clear();
        altered.Sources[relative] = [findings[0] with { Owner = request.Owner with { Configuration = "Release" } }];
        Assert.Throws<InvalidDataException>(() => ReadReport(altered));
        altered.Sources[relative] = [null!];
        Assert.Throws<InvalidDataException>(() => ReadReport(altered));

        PathPolicyAnalyzerReport? ReadReport(PathPolicyAnalyzerReport candidate)
        {
            var serialized = JsonSerializer.Serialize(candidate, PathPolicyVerifier.ReportOptions);
            var result = new { ruleId = diagnostic.Id, properties = new { customProperties = new { pathPolicy = serialized } } };
            var log = JsonSerializer.SerializeToElement(new { runs = new[] { new { results = new[] { result } } } });
            return PathPolicyCompilation.ReadAnalyzerResult(log, request);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task Analyzer_RemainsInactiveWithoutARequest(string? request)
    {
        var compilation = CSharpCompilation.Create("Unconfigured", references: References);
        Assert.Empty(await RunAnalyzerAsync(compilation, request, null));
    }

    [Fact]
    public async Task Analyzer_ReportsMissingRequestAndDuplicateInputToTheCompiler()
    {
        var root = TestPathUtils.PathUnder(AppContext.BaseDirectory, "snapshot");
        var path = TestPathUtils.PathUnder(root, "Duplicate.cs");
        var compilation = CSharpCompilation.Create("DuplicateInputs",
            [CSharpSyntaxTree.ParseText("// One", path: path), CSharpSyntaxTree.ParseText("// Two", path: path)], References);
        var request = new PathPolicyAnalyzerRequest(root, new("Owner.csproj", "net10.0", "Release"), "second");
        var duplicate = await RunAnalyzerAsync(compilation, EncodeInputs(new(request, ["Duplicate.cs"])), null);
        Assert.Contains(duplicate, diagnostic => diagnostic.Id == "AD0001" && diagnostic.GetMessage().Contains("Duplicate compiler input", StringComparison.Ordinal));
        var missing = await RunAnalyzerAsync(compilation, EncodeInputs(null), null);
        Assert.Contains(missing, diagnostic => diagnostic.Id == "AD0001" && diagnostic.GetMessage().Contains("Missing path analysis request", StringComparison.Ordinal));
    }

    private static string EncodeInputs(PathPolicyAnalyzerInputs? inputs) =>
        Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(inputs, PathPolicyVerifier.ReportOptions));

    private static async Task<ImmutableArray<Diagnostic>> RunAnalyzerAsync(CSharpCompilation compilation, string? request, string? testFlag)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (request is not null)
            values.Add("build_property.AppSurfacePathPolicyRequest", request);
        if (testFlag is not null)
            values.Add("build_property.IsTestProject", testFlag);
        var options = new AnalyzerOptions([], new CompilerOptions(values));
        return await compilation.WithAnalyzers([new PathPolicyAnalyzer()], options).GetAnalyzerDiagnosticsAsync();
    }

    private sealed class CompilerOptions(Dictionary<string, string> values) : AnalyzerConfigOptionsProvider
    {
        public override AnalyzerConfigOptions GlobalOptions { get; } = new GlobalProperties(values);
        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => GlobalOptions;
        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => GlobalOptions;
    }

    private sealed class GlobalProperties(Dictionary<string, string> values) : AnalyzerConfigOptions
    {
        public override bool TryGetValue(string key, [NotNullWhen(true)] out string? value) => values.TryGetValue(key, out value);
    }

    [Fact]
    public void Scan_RequestsOperationsOnlyForCandidateCallsEvenInsideUnrelatedInvocations()
    {
        var tree = CSharpSyntaxTree.ParseText("""
            using P = System.IO.Path;
            using static System.IO.File;
            static class Source
            {
                static string Combine(string first, string second) => first + second;
                static bool Plain(string s) => Combine(s.Trim(), s).Contains(P.GetFileName(s));
                static bool Nested(string s) => Exists(P.@Combine(s.Trim(), "child"));
                static bool Sink(string root) => Exists(root + "/file");
            }
            """, path: "src/Operations.cs");
        var compilation = CSharpCompilation.Create("OperationFixture", [tree], References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        Assert.DoesNotContain(compilation.GetDiagnostics(), item => item.Severity == DiagnosticSeverity.Error);
        var requests = new List<string>();

        var findings = PathPolicyRules.Scan(compilation.GetSemanticModel(tree), CancellationToken.None,
            operationRequested: syntax => requests.Add(syntax.Expression.ToString()));

        Assert.Equal(["Exists", "P.@Combine", "Exists"], requests);
        Assert.Equal(["Path.Combine", "HandBuiltPath.Concatenation"], findings.Select(item => item.Rule));
    }

    [Fact]
    public void Scan_BuildsGraphsOnlyForPossiblePathFlowsAndRelativeProofs()
    {
        var graphs = new List<SyntaxNode>();
        var findings = Scan("""
            using System.IO;
            using static System.IO.Path;
            static class Source
            {
                static void Plain(string input)
                {
                    File.Exists(input);
                    Directory.Exists(Combine(input, "child"));
                }
                static void Relative(string root)
                {
                    var name = "leaf";
                    GetFullPath(basePath: root, path: name);
                }
                static void Append(string root)
                {
                    var path = root;
                    path += "/file";
                    File.Exists(path);
                }
                static void Nested(string root)
                {
                    bool Check() => Directory.Exists($"{root}/nested");
                    Check();
                }
            }
            """, graphCreated: graphs.Add);

        Assert.Equal(["Relative", "Append", "Nested"], graphs.Select(node =>
            Assert.IsType<Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax>(node).Identifier.ValueText));
        Assert.Equal(["Path.Combine", "Path.GetFullPath", "HandBuiltPath.Concatenation", "HandBuiltPath.Interpolation"],
            findings.Select(item => item.Rule));
    }

    [Fact]
    public void Scan_PreservesArgumentOrderAndClearsAnOverwrittenOrigin()
    {
        var findings = Scan("""
            using System.IO;
            static class Source
            {
                static void Copy(string root, string replacement)
                {
                    var path = root + "/first";
                    File.Copy(destFileName: path, sourceFileName: path = replacement);
                    File.Exists(path);
                }
            }
            """);

        var finding = Assert.Single(findings);
        Assert.Equal("HandBuiltPath.Concatenation", finding.Rule);
        Assert.Contains("destFileName[1]", finding.Binding, StringComparison.Ordinal);
    }

    [Fact]
    public void Scan_IncludesOuterGraphsForNestedAndTopLevelFilesystemUses()
    {
        var findings = Scan("""
            using Files = System.IO.File;
            using static System.IO.Directory;

            string root = args[0];
            var name = $"{root}/top";
            Files.Exists(name);

            class Paths(string directory)
            {
                bool field = Exists($"{directory}/field");
                bool Property => Files.Exists($"{directory}/property");
                bool Accessor { get => Files.Exists($"{directory}/accessor"); }
                void Check()
                {
                    void Local() => Files.Exists($"{directory}/local");
                    System.Action callback = () => Exists($"{directory}/lambda");
                    Local();
                    callback();
                }
            }
            """, OutputKind.ConsoleApplication);

        Assert.Equal(["top", "field", "property", "accessor", "local", "lambda"],
            findings.Select(finding => finding.Segments!.Last().Trim('"')));
    }

    [Fact]
    public void Scan_TransfersTupleElementsBeforeOverwritingTheTargetLocals()
    {
        var findings = Scan("""
            using System.IO;

            static class Source
            {
                internal static void Check(string root, string child)
                {
                    var path = "fixed.txt";
                    (path, _) = ($"{root}/{child}", 0);
                    File.Exists(path);

                    var (other, (_, backup)) = ("old.txt", (0, $"{root}/backup"));
                    (path, other) = (other, path);
                    File.Exists(path);
                    Directory.Exists(other);
                    Directory.CreateDirectory(backup);

                    (other, backup) = OpaqueTuple();
                    File.Exists(other);
                    File.Exists(backup);
                }

                private static (string, string) OpaqueTuple() => ("a", "b");
            }
            """);

        Assert.Equal(["path", "other", "backup"], findings.Select(finding => finding.Sink!.ToString()));
    }

    [Fact]
    public void Scan_KeepsOriginsThroughFullPathAndClearsRelativeProof()
    {
        var findings = Scan("""
            using System.IO;

            static class Source
            {
                internal static void Check(string root, string child)
                {
                    File.Exists(Path.GetFullPath(root + "/" + child));
                    var name = "report";
                    var relative = $"assets/{name}";
                    Directory.Exists(Path.GetFullPath(relative));
                    var normalized = Path.GetFullPath(path: relative, basePath: root);
                    File.Exists(normalized);
                    _ = Path.GetFullPath(normalized, root);
                    _ = Path.GetFullPath(child);
                }
            }
            """);

        Assert.Equal(["HandBuiltPath.Concatenation", "HandBuiltPath.Interpolation",
            "HandBuiltPath.Interpolation", "Path.GetFullPath"], findings.Select(finding => finding.Rule));
        Assert.All(findings.Where(finding => finding.Sink is not null),
            finding => Assert.False(finding.SupportsRelativeReplacement));
    }

    [Fact]
    public void Scan_DropsOnlyRelativeProofForWritableRefAndIgnoresScalarProjections()
    {
        var findings = Scan("""
            using System.IO;

            static class Source
            {
                internal static void Check(string root, string child)
                {
                    var relative = "notes.txt";
                    Read(in relative);
                    _ = Path.GetFullPath(relative, root);
                    MaybeReplace(ref relative);
                    _ = Path.GetFullPath(relative, root);

                    var label = $"{root}/{child}";
                    MaybeReplace(ref label);
                    File.Exists($"{label.Length}.txt");
                    File.Exists($"{label[0]}.txt");
                    File.Exists($"{new Label(label).Length}.txt");
                    File.Exists($"{label}");

                    var constructed = "other.txt";
                    _ = new Label(ref constructed, out label)
                    {
                        Initial = Path.GetFullPath(constructed, root)
                    };
                    _ = Path.GetFullPath(constructed, root);
                    File.Exists(label);
                    _ = new Label(ref constructed, out var rewritten);
                    File.Exists(rewritten);
                }

                private static void Read(in string value) { }
                private static void MaybeReplace(ref string value) { }
                private sealed class Label
                {
                    internal Label(string value) { }
                    internal Label(ref string value, out string label) => label = "fixed.txt";
                    internal int Length => 0;
                    internal string? Initial { get; init; }
                }
            }
            """);

        Assert.Equal(["Path.GetFullPath", "HandBuiltPath.Interpolation"], findings.Select(finding => finding.Rule));
        Assert.Equal("$\"{label}\"", findings[1].Sink!.ToString());
    }

    [Fact]
    public void Scan_UsesFilterWritesInTheNextHandlerAndUnwindsOnlyAfterSelection()
    {
        var findings = Scan("""
            using System.IO;

            static class Source
            {
                internal static void BeforeUnwind(string root, string child)
                {
                    var path = $"{root}/{child}";
                    try
                    {
                        try { throw new IOException(); }
                        finally { path = "fixed.txt"; }
                    }
                    catch (IOException) when (File.Exists(path))
                    {
                        Directory.Exists(path);
                    }
                }

                internal static void RejectedFilter(string root, string child)
                {
                    var fallback = "old.txt";
                    try { throw new IOException(); }
                    catch (IOException) when ((fallback = $"{root}/{child}") == "")
                    {
                        File.Exists(fallback);
                    }
                    catch (IOException)
                    {
                        Directory.Exists(fallback);
                    }
                }
            }
            """);

        Assert.Equal(["path", "fallback", "fallback"], findings.Select(finding => finding.Sink!.ToString()));
    }

    [Fact]
    public void Scan_RunsPendingFinalizersFromInnerToOuterAfterAFilterAccepts()
    {
        var findings = Scan("""
            using System.IO;

            static class Source
            {
                internal static void Check(string root)
                {
                    var path = $"{root}/initial";
                    try
                    {
                        try
                        {
                            try { throw new IOException(); }
                            finally { path = $"{root}/inner"; }
                        }
                        finally { path = "fixed.txt"; }
                    }
                    catch (IOException) when (File.Exists(path))
                    {
                        Directory.Exists(path);
                    }
                }
            }
            """);

        var finding = Assert.Single(findings);
        Assert.Equal("$\"{root}/initial\"", finding.Source.ToString());
        Assert.Contains("System.IO.File.Exists", finding.Binding, StringComparison.Ordinal);
    }

    [Fact]
    public void Scan_RunsPendingFinalizersWhenAnExceptionEscapes()
    {
        var findings = Scan("""
            using System.IO;

            static class Source
            {
                internal static void Check(string root)
                {
                    var path = "fixed.txt";
                    try
                    {
                        try { throw new IOException(); }
                        finally { path = $"{root}/inner"; }
                    }
                    finally
                    {
                        File.Exists(path);
                    }
                }
            }
            """);

        var finding = Assert.Single(findings);
        Assert.Equal("$\"{root}/inner\"", finding.Source.ToString());
        Assert.Contains("System.IO.File.Exists", finding.Binding, StringComparison.Ordinal);
    }

    [Fact]
    public void Scan_KeepsPathsFromRejectedFiltersWithinTheirExceptionType()
    {
        var findings = Scan("""
            using System.IO;

            static class Source
            {
                internal static void Check(string root, string child)
                {
                    var path = "fixed.txt";
                    try { MayThrow(); }
                    catch (IOException) when ((path = $"{root}/{child}").Length < 0) { }
                    catch (IOException) { File.Exists(path); }
                    catch { Directory.Exists(path); }
                }

                private static void MayThrow() { }
            }
            """);

        var finding = Assert.Single(findings);
        Assert.Equal("path", finding.Sink!.ToString());
        Assert.Contains("System.IO.File.Exists", finding.Binding, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("catch (FileNotFoundException) { }", false)]
    [InlineData("catch (FileNotFoundException) when (Reject()) { }", true)]
    [InlineData("", true)]
    public void Scan_PreservesEarlierCatchExclusionsAcrossARejectedFilter(string earlierHandler, bool expectsFileFinding)
    {
        var findings = Scan($$"""
            using System;
            using System.IO;

            static class Source
            {
                internal static void Check(Action run, string root, string child)
                {
                    var path = "fixed.txt";
                    try
                    {
                        try { run(); }
                        {{earlierHandler}}
                        catch (IOException) when ((path = $"{root}/{child}").Length < 0) { }
                    }
                    catch (FileNotFoundException) { File.Exists(path); }
                    catch (IOException) { Directory.Exists(path); }
                }

                private static bool Reject() => false;
            }
            """);

        Assert.Single(findings, finding => finding.Binding.Contains("System.IO.Directory.Exists", StringComparison.Ordinal));
        Assert.Equal(expectsFileFinding ? 1 : 0,
            findings.Count(finding => finding.Binding.Contains("System.IO.File.Exists", StringComparison.Ordinal)));
        Assert.Equal(expectsFileFinding ? 2 : 1, findings.Count);
    }

    [Fact]
    public void Scan_BindsDirectCallsAcrossAliasesOverloadsAndRelativeProofs()
    {
        var findings = Scan("""
            using System.IO;
            using DirectoryPath = System.IO.Path;
            using static System.IO.Path;

            static class Source
            {
                internal static string Concatenate(string root) =>
                    DirectoryPath.Combine(new[] { root, "data", "report.json" });

                internal static string Named(string root) =>
                    Join(path2: "two", path1: root, path3: "three");

                internal static string AbsoluteDestination(string destination) =>
                    GetFullPath(destination, "/root");

                internal static string RelativeChild(string root)
                {
                    var part = "docs";
                    return GetFullPath(basePath: root, path: part);
                }

                internal static string SafePrimitives(string input) =>
                    GetFileName(input) + GetTempPath() + GetFullPath(input);
            }
            """);

        Assert.Equal(["Path.Combine", "Path.Join", "Path.GetFullPath"], findings.Select(finding => finding.Rule));
        Assert.Equal(["root", "\"data\"", "\"report.json\""], findings[0].Segments);
        Assert.Equal(["root", "\"two\"", "\"three\""], findings[1].Segments);
        Assert.Equal(["root", "part"], findings[2].Segments);
        Assert.False(findings[2].SupportsRelativeReplacement);
    }

    [Fact]
    public void Scan_TracksOriginAcrossLocalCopyAndBranchJoinAndHonorsOverwrite()
    {
        var findings = Scan("""
            using System.IO;

            static class Source
            {
                internal static void RetainedOrigin(string root, string child, bool overwrite)
                {
                    var constructed = $"{root}/{child}";
                    var copied = constructed;
                    if (overwrite) copied = "fixed.txt";
                    _ = File.Exists(copied);
                }

                internal static void ReplacedOnBothPaths(string root, string child, bool overwrite)
                {
                    var constructed = root + Path.DirectorySeparatorChar + child;
                    if (overwrite) constructed = "fixed.txt";
                    else constructed = "second.txt";
                    Directory.CreateDirectory(constructed);
                }

                internal static void PassesThroughBranch(string root, string child, bool useFirst)
                {
                    var constructed = useFirst ? "fixed.txt" : root + Path.DirectorySeparatorChar + child;
                    File.Move(constructed, "destination.txt");
                }
            }
            """);

        Assert.Equal(["HandBuiltPath.Interpolation", "HandBuiltPath.Concatenation"], findings.Select(finding => finding.Rule));
        Assert.Equal(["copied", "constructed"], findings.Select(finding => finding.Sink!.ToString()));
    }

    [Fact]
    public void Scan_InvalidatesPriorOriginAfterOutAssignmentAndKeepsOtherFlows()
    {
        const string source = """
            using System;
            using System.IO;

            static class Source
            {
                private static void Replace(out string value, bool observed)
                {
                    value = "fixed.txt";
                    _ = observed;
                }

                private static void MaybeReplace(ref string value, bool replace)
                {
                    if (replace)
                        value = "fixed.txt";
                }
                private static void Observe(in string value) => Console.WriteLine(value);
                private static void ThrowBeforeReplace(out string value) => throw new IOException();

                internal static void Run(string root, string child, bool replace)
                {
                    var overwritten = $"{root}/{child}";
                    Replace(out overwritten, File.Exists(overwritten));
                    _ = File.Exists(overwritten);

                    var unrelated = $"{root}/{child}";
                    _ = File.Exists(unrelated);

                    var updated = "fixed.txt";
                    Replace(out updated, false);
                    updated = $"{root}/{child}";
                    _ = File.Exists(updated);

                    var byRef = $"{root}/{child}";
                    MaybeReplace(ref byRef, replace);
                    _ = File.Exists(byRef);

                    var byIn = $"{root}/{child}";
                    Observe(in byIn);
                    _ = File.Exists(byIn);

                    var exceptional = $"{root}/{child}";
                    try
                    {
                        ThrowBeforeReplace(out exceptional);
                    }
                    catch (IOException)
                    {
                        _ = File.Exists(exceptional);
                    }
                }
            }
            """;

        var findings = Scan(source);

        var overwritten = Assert.Single(findings, finding => finding.Sink?.ToString() == "overwritten");
        var inputSink = source.IndexOf("File.Exists(overwritten)", StringComparison.Ordinal)
            + "File.Exists(".Length;
        Assert.Equal(inputSink, overwritten.Sink!.SpanStart);
        Assert.Equal(["byIn", "byRef", "exceptional", "unrelated", "updated"],
            findings.Where(finding => finding.Sink?.ToString() != "overwritten")
                .Select(finding => finding.Sink!.ToString())
                .OrderBy(sink => sink, StringComparer.Ordinal));
        Assert.All(findings, finding => Assert.Equal("HandBuiltPath.Interpolation", finding.Rule));
    }

    [Fact]
    public void Scan_InvalidatesConstructorOutLocalBeforeTheObjectInitializer()
    {
        const string source = """
            using System.IO;

            static class Source
            {
                private sealed class Reset
                {
                    internal Reset(out string value, bool observed)
                    {
                        value = "fixed.txt";
                        Observed = observed;
                    }

                    internal bool Observed { get; init; }
                }

                internal static bool Run(string root, string child)
                {
                    var candidate = $"{root}/{child}";
                    _ = new Reset(out candidate, File.Exists(candidate))
                    {
                        Observed = File.Exists(candidate),
                    };
                    return File.Exists(candidate);
                }
            }
            """;

        var finding = Assert.Single(Scan(source));
        Assert.Equal("HandBuiltPath.Interpolation", finding.Rule);
        var constructorInput = source.IndexOf("File.Exists(candidate)", StringComparison.Ordinal) + "File.Exists(".Length;
        Assert.Equal(constructorInput, finding.Sink!.SpanStart);
    }

    [Theory]
    [InlineData("\"/\" + child")]
    [InlineData("Path.DirectorySeparatorChar + child")]
    [InlineData("$\"/{child}\"")]
    public void Scan_TracksConcatenationAssignedThroughACompoundLocal(string suffix)
    {
        var findings = Scan($$"""
            using System;
            using System.IO;

            static class Source
            {
                internal static void Run(string root, string child)
                {
                    var path = root;
                    path += {{suffix}};
                    var copy = path;
                    Console.WriteLine(copy);
                    _ = File.Exists(copy);
                    path = "fixed.txt";
                    _ = File.Exists(path);
                }
            }
            """);

        var finding = Assert.Single(findings);
        Assert.Equal("HandBuiltPath.Concatenation", finding.Rule);
        Assert.Equal("path += " + suffix, finding.Source.ToString());
        Assert.Equal("copy", finding.Sink!.ToString());
        Assert.Equal(["path", "child"], finding.Segments);
    }

    [Fact]
    public void Scan_TracksLocalValuesAcrossCatchFiltersAndFinallyBlocks()
    {
        var findings = Scan("""
            using System;
            using System.IO;

            static class Source
            {
                internal static void Run(string root, string child)
                {
                    var original = $"{root}/{child}";
                    var relative = "relative.txt";
                    try
                    {
                        throw new IOException();
                    }
                    catch (IOException) when (File.Exists(original))
                    {
                        var copy = original;
                        _ = Directory.Exists(copy);
                    }
                    finally
                    {
                        _ = Path.GetFullPath(relative, root);
                        Directory.Delete($"{root}/{child}", true);
                    }
                }
            }
            """);

        Assert.Equal(["HandBuiltPath.Interpolation", "HandBuiltPath.Interpolation", "Path.GetFullPath",
            "HandBuiltPath.Interpolation"], findings.Select(finding => finding.Rule));
        Assert.Equal(["original", "copy", null, "$\"{root}/{child}\""], findings.Select(finding => finding.Sink?.ToString()));
    }

    [Fact]
    public void Scan_AppliesNormalFinallyAssignmentsAndKeepsExceptionalFlowsSeparate()
    {
        var findings = Scan("""
            using System;
            using System.IO;

            static class Source
            {
                internal static void Overwrite(string root, string child)
                {
                    var path = $"{root}/{child}";
                    try
                    {
                        path = "safe.txt";
                        Console.WriteLine(path);
                    }
                    catch (IOException)
                    {
                        _ = File.Exists(path);
                    }
                    finally
                    {
                        path = "safe-again.txt";
                    }
                    _ = File.Exists(path);
                }

                internal static void NewValue(string root, string child)
                {
                    var path = "safe.txt";
                    try
                    {
                        Console.WriteLine(path);
                    }
                    finally
                    {
                        path = $"{root}/{child}";
                    }
                    _ = Directory.Exists(path);
                }
            }
            """);

        var finding = Assert.Single(findings);
        Assert.Contains("Directory.Exists", finding.Binding, StringComparison.Ordinal);
        Assert.Equal("path", finding.Sink!.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Scan_ResumesFinallyAfterANestedCatch(bool useFilter)
    {
        var filter = useFilter ? " when (Accept())" : "";
        var findings = Scan($$"""
            using System;
            using System.IO;

            static class Source
            {
                internal static void Complete(Action run, string root)
                {
                    var path = "safe.txt";
                    try { run(); }
                    finally
                    {
                        try { throw new InvalidOperationException(); }
                        catch (InvalidOperationException){{filter}} { path = $"{root}/normal"; }
                    }
                    File.Exists(path);
                }

                internal static void Unwind(string root)
                {
                    var path = "safe.txt";
                    try
                    {
                        try { throw new IOException(); }
                        finally
                        {
                            try { throw new InvalidOperationException(); }
                            catch (InvalidOperationException){{filter}} { path = $"{root}/exception"; }
                        }
                    }
                    catch (IOException) { Directory.Exists(path); }
                }

                private static bool Accept() => true;
            }
            """);

        Assert.Equal(["$\"{root}/normal\"", "$\"{root}/exception\""], findings.Select(finding => finding.Source.ToString()));
        Assert.Contains("System.IO.File.Exists", findings[0].Binding, StringComparison.Ordinal);
        Assert.Contains("System.IO.Directory.Exists", findings[1].Binding, StringComparison.Ordinal);
    }

    [Fact]
    public void Scan_ReturnsToTheEnclosingFinallyWhenANestedUnwindIsInterrupted()
    {
        var findings = Scan("""
            using System;
            using System.IO;

            static class Source
            {
                internal static void Complete(string root)
                {
                    var path = "safe.txt";
                    try
                    {
                        try { path = "before.txt"; }
                        finally
                        {
                            try
                            {
                                try { throw new ArgumentException(); }
                                finally { throw new InvalidOperationException(); }
                            }
                            catch (InvalidOperationException) { path = $"{root}/local"; }
                        }
                    }
                    catch (ArgumentException)
                    {
                        Directory.Exists(path);
                        return;
                    }
                    File.Exists(path);
                }
            }
            """);

        var finding = Assert.Single(findings);
        Assert.Contains("System.IO.File.Exists", finding.Binding, StringComparison.Ordinal);
    }

    [Fact]
    public void Scan_TracksAssignmentsInFinallyToAnOuterCatch()
    {
        var findings = Scan("""
            using System;
            using System.IO;

            static class Source
            {
                internal static void Run(string root, string child)
                {
                    var path = "safe.txt";
                    try
                    {
                        try
                        {
                            throw new IOException();
                        }
                        finally
                        {
                            path = $"{root}/{child}";
                        }
                    }
                    catch (IOException)
                    {
                        _ = File.Exists(path);
                    }
                }
            }
            """);

        var finding = Assert.Single(findings);
        Assert.Equal("path", finding.Sink!.ToString());
        Assert.Equal("HandBuiltPath.Interpolation", finding.Rule);
    }

    [Fact]
    public void Scan_KeepsANestedLambdaInItsOwnControlFlowGraph()
    {
        var findings = Scan("""
            using System;
            using System.IO;

            static class Source
            {
                internal static void Run(string root, string child)
                {
                    try
                    {
                        if (root.Length > 0)
                            Console.WriteLine(root);
                        if (child.Length > 0)
                            Console.WriteLine(child);
                        Action check = () => { _ = File.Exists($"{root}/{child}"); };
                        GC.KeepAlive(check);
                    }
                    catch (Exception)
                    {
                        Console.WriteLine("catch in the containing graph");
                    }
                }
            }
            """);

        var finding = Assert.Single(findings);
        Assert.Equal("$\"{root}/{child}\"", finding.Sink!.ToString());
    }

    [Fact]
    public void Scan_DoesNotRouteACaughtExplicitExceptionToAnOuterHandler()
    {
        var findings = Scan("""
            using System;
            using System.IO;

            static class Source
            {
                internal static void Run(string root, string child)
                {
                    var path = $"{root}/{child}";
                    try
                    {
                        try
                        {
                            throw new IOException();
                        }
                        catch (ArgumentException)
                        {
                            _ = File.Exists(path);
                        }
                        catch (IOException)
                        {
                            path = "safe.txt";
                            throw new ArgumentException();
                        }
                    }
                    catch (Exception)
                    {
                        _ = Directory.Exists(path);
                    }
                }
            }
            """);

        Assert.Empty(findings);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Scan_SkipsDerivedHandlersForAnExactThrow(bool includeFilter)
    {
        var firstHandler = includeFilter ? "catch (IOException) when (Reject()) { return false; }" : "";
        var findings = Scan($$"""
            using System.IO;

            static class Source
            {
                internal static bool Read(string root, string child)
                {
                    var path = $"{root}/{child}";
                    try { throw new IOException(); }
                    {{firstHandler}}
                    catch (FileNotFoundException) { return Directory.Exists(path); }
                    catch (IOException) { return File.Exists(path); }
                }

                private static bool Reject() => false;
            }
            """);

        var finding = Assert.Single(findings);
        Assert.Equal("HandBuiltPath.Interpolation", finding.Rule);
        Assert.Equal("path", finding.Sink!.ToString());
        Assert.Contains("System.IO.File.Exists", finding.Binding, StringComparison.Ordinal);
    }

    [Fact]
    public void Scan_CarriesUpdatedPathsWhenACatchRethrowsOrAFinalizerThrows()
    {
        var findings = Scan("""
            using System;
            using System.IO;

            static class Source
            {
                internal static void Rethrow(string root, string child)
                {
                    var path = "safe.txt";
                    try
                    {
                        try
                        {
                            throw new IOException();
                        }
                        catch (IOException)
                        {
                            path = root + Path.DirectorySeparatorChar + child;
                            throw;
                        }
                    }
                    catch
                    {
                        _ = Directory.Exists(path);
                    }
                }

                internal static void ThrowFromFinally(string root, string child, bool useOther)
                {
                    var path = "safe.txt";
                    try
                    {
                        try
                        {
                            Console.WriteLine("running");
                        }
                        finally
                        {
                            path = useOther ? "other.txt" : $"{root}/{child}";
                            throw new ArgumentException("the finalizer failed");
                        }
                    }
                    catch (ArgumentException)
                    {
                        _ = File.Exists(path);
                    }
                }
            }
            """);

        Assert.Equal(["HandBuiltPath.Concatenation", "HandBuiltPath.Interpolation"], findings.Select(finding => finding.Rule));
        Assert.Contains("Directory.Exists", findings[0].Binding, StringComparison.Ordinal);
        Assert.Contains("File.Exists", findings[1].Binding, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Scan_PreservesCaughtExceptionTypesWhenRethrowing(bool excludeFileNotFound, bool useFilter)
    {
        var earlierCatch = excludeFileNotFound ? "catch (FileNotFoundException) { }" : "";
        var filter = useFilter ? " when (Accept())" : "";
        var findings = Scan($$"""
            using System;
            using System.IO;

            static class Source
            {
                internal static void Check(Action run, string root, string child)
                {
                    var path = "safe.txt";
                    try
                    {
                        try { run(); }
                        {{earlierCatch}}
                        catch (IOException){{filter}}
                        {
                            try { throw new InvalidOperationException(); }
                            catch (InvalidOperationException) { }
                            path = $"{root}/{child}";
                            throw;
                        }
                    }
                    catch (FileNotFoundException) { File.Exists(path); }
                    catch (IOException) { Directory.Exists(path); }
                }

                private static bool Accept() => true;
            }
            """);

        Assert.Single(findings, finding => finding.Binding.Contains("System.IO.Directory.Exists", StringComparison.Ordinal));
        Assert.Equal(excludeFileNotFound ? 0 : 1,
            findings.Count(finding => finding.Binding.Contains("System.IO.File.Exists", StringComparison.Ordinal)));
        Assert.Equal(excludeFileNotFound ? 1 : 2, findings.Count);
    }

    [Fact]
    public void Scan_UsesTheOverwrittenValueAfterNonthrowingConversionsAndConditionalAssignments()
    {
        var findings = Scan("""
            using System;
            using System.IO;

            static class Source
            {
                internal static void Run(string root, string child, bool useFirst, int count)
                {
                    var path = $"{root}/{child}";
                    try
                    {
                        path = useFirst ? "first.txt" : "second.txt";
                        long widened = count;
                        Console.WriteLine(widened);
                    }
                    catch (Exception)
                    {
                        _ = File.Exists(path);
                    }
                }
            }
            """);

        Assert.Empty(findings);
    }

    [Fact]
    public void Scan_UsesTheBoundFilesystemParametersInsteadOfNonPathStrings()
    {
        var findings = Scan("""
            using System;
            using System.IO;
            using FileOperations = System.IO.File;

            static class Source
            {
                internal static void Write(string root, string child)
                {
                    var display = $"{root}/{child}";
                    Console.WriteLine(display);
                    _ = new Uri($"https://example.test/{child}");
                    FileOperations.WriteAllText("out.txt", display);
                    FileOperations.Copy(destFileName: $"{root}/{child}", sourceFileName: "input.txt");
                    _ = Directory.GetFiles(".", display);
                    Directory.Move("source", root + Path.AltDirectorySeparatorChar + child);
                }
            }
            """);

        Assert.Equal(2, findings.Count);
        Assert.Contains("destFileName", findings[0].Binding, StringComparison.Ordinal);
        Assert.Contains("destDirName", findings[1].Binding, StringComparison.Ordinal);
    }

    [Fact]
    public void Scan_ResolvesTheLinkPathParameterForFileAndDirectory()
    {
        var findings = Scan("""
            using System.IO;

            static class Source
            {
                internal static void Run(string root, string child)
                {
                    var link = $"{root}/{child}";
                    _ = File.ResolveLinkTarget(link, false);
                    _ = Directory.ResolveLinkTarget(linkPath: link, returnFinalTarget: true);
                }
            }
            """);

        Assert.Equal(2, findings.Count);
        Assert.All(findings, finding => Assert.Contains("linkPath[0]", finding.Binding, StringComparison.Ordinal));
    }

    [Fact]
    public void Scan_VisitsTopLevelLocalFunctionAndLambdaBodies()
    {
        var findings = Scan("""
            using System;
            using System.IO;

            var raw = $"{args[0]}/{args[1]}";
            File.Exists(raw);

            static bool Local(string root, string child)
            {
                var constructed = $"{root}/{child}";
                return File.Exists(constructed);
            }

            Func<string, string, bool> exists = (root, child) =>
            {
                var constructed = root + Path.DirectorySeparatorChar + child;
                return File.Exists(constructed);
            };

            _ = Local(args[0], args[1]);
            _ = exists(args[0], args[1]);
            """, OutputKind.ConsoleApplication);

        Assert.Equal(3, findings.Count);
        Assert.All(findings, finding => Assert.NotNull(finding.Sink));
    }

    [Fact]
    public void Scan_RejectsProjectSymbolsWithFrameworkNamesAndRecognizesRelativePaths()
    {
        var fake = Scan("""
            namespace Fixture;
            internal static class Path
            {
                internal static string Combine(string root, string child) => root + child;
            }

            internal static class File
            {
                internal static bool Exists(string path) => true;
            }

            internal static class Sample
            {
                internal static string Build(string root) => Path.Combine(root, "child");
                internal static bool Check(string root, string child) => File.Exists($"{root}/{child}");
            }
            """);
        var relative = Scan("""
            using System.IO;

            internal static class Sample
            {
                internal static string FixturePath() => Path.Join("docs", "index.md");
            }
            """);

        Assert.Empty(fake);
        Assert.True(Assert.Single(relative).SupportsRelativeReplacement);
    }

    [Fact]
    public void Scan_BindsSpanArgumentsAndRequiresAnActuallyRelativeChild()
    {
        var findings = Scan("""
            using System;
            using System.IO;

            static class Source
            {
                internal static string Joined(string root) =>
                    Path.Join((ReadOnlySpan<string?>)[root, "documents", "report.json"]);

                internal static string Guarded(string root, Func<string> value)
                {
                    var child = value();
                    if (Path.IsPathRooted(child)) return child;
                    return Path.GetFullPath(child, root);
                }

                internal static string MayStillBeRooted(string root, Func<string> value)
                {
                    var child = value();
                    if (!Path.IsPathFullyQualified(child)) return Path.GetFullPath(child, root);
                    return child;
                }

                internal static string PortableRooted(string root) => Path.GetFullPath(@"C:\\file.txt", root);
            }
            """);

        Assert.Equal(["Path.Join", "Path.GetFullPath"], findings.Select(finding => finding.Rule));
        Assert.Equal(["root", "\"documents\"", "\"report.json\""], findings[0].Segments);
        Assert.Equal(["root", "child"], findings[1].Segments);
    }

    [Fact]
    public void Scan_ChecksPathsInInitializersAndExpressionBodiedProperties()
    {
        var findings = Scan("""
            using System.IO;

            static class Source
            {
                private const string Root = "fixtures";
                private const string Child = "report.txt";
                internal static readonly bool Field = File.Exists($"{Root}/{Child}");
                internal static bool Property { get; } = File.Exists("fixtures" + '/' + Child);
                internal static bool Get => File.Exists($"{Root}{Path.DirectorySeparatorChar}{Child}");
            }
            """);

        Assert.Equal(["HandBuiltPath.Interpolation", "HandBuiltPath.Concatenation", "HandBuiltPath.Interpolation"],
            findings.Select(finding => finding.Rule));
        Assert.All(findings, finding => Assert.True(finding.SupportsRelativeReplacement));
    }

    [Fact]
    public void Scan_ChecksAllBoundPathsForMultiPathOperations()
    {
        var findings = Scan("""
            using System.IO;

            static class Source
            {
                internal static void Replace(string root, string child)
                {
                    var backup = (root + ("/" + child));
                    File.Replace("source.txt", "dest.txt", backup);
                    Directory.CreateSymbolicLink("target", root + '\\' + child);
                    File.CreateSymbolicLink($"{root}/{child}", "target.txt");
                }
            }
            """);

        Assert.Equal(3, findings.Count);
        Assert.Contains("destinationBackupFileName", findings[0].Binding, StringComparison.Ordinal);
        Assert.Contains("pathToTarget", findings[1].Binding, StringComparison.Ordinal);
        Assert.Contains("path[0]", findings[2].Binding, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("using static System.IO.Path;", "Combine(1, 2)")]
    [InlineData("using F = System.IO.File;", "F.Missing()")]
    [InlineData("using D = System.IO.Directory;", "D.Exists(1)")]
    [InlineData("using System.IO;", "Directory.Missing()")]
    [InlineData("using System.IO;", "global::System.IO.File.Missing()")]
    public void Scan_FailsWhenAKnownFrameworkCandidateCannotBeBound(string import, string expression)
    {
        var tree = CSharpSyntaxTree.ParseText($$"""
            {{import}}
            static class Source
            {
                internal static object Build() => {{expression}};
            }
            """, path: "src/Unbound.cs");
        var model = CSharpCompilation.Create("UnboundFixture", [tree], References).GetSemanticModel(tree);

        var error = Assert.Throws<InvalidOperationException>(() => PathPolicyRules.Scan(model, CancellationToken.None));

        Assert.Equal("Could not bind a filesystem path candidate at line 4.", error.Message);
    }

    [Theory]
    [InlineData("global using Files = System.IO.File;", "")]
    [InlineData("", "using Files = System.IO.Directory;")]
    public void Scan_PreservesMissingMemberDiagnosticsAcrossAliasScopes(string globalImport, string localImport)
    {
        var imports = CSharpSyntaxTree.ParseText(globalImport, path: "src/Imports.cs");
        var tree = CSharpSyntaxTree.ParseText($$"""
            namespace First
            {
                static class A { public static string M() => string.Empty.Trim(); }
                static class B { public static string M() => A.M(); }
            }
            namespace Second
            {
                {{localImport}}
                static class C { public static object M() => Files.Missing(); }
            }
            """, path: "src/Unbound.cs");
        var model = CSharpCompilation.Create("AliasFixture", [imports, tree], References).GetSemanticModel(tree);

        var error = Assert.Throws<InvalidOperationException>(() => PathPolicyRules.Scan(model, CancellationToken.None));

        Assert.Equal("Could not bind a filesystem path candidate at line 9.", error.Message);
    }

    [Fact]
    public void Scan_FailsWhenTheCompilerContextHasNoFrameworkReferences()
    {
        var tree = CSharpSyntaxTree.ParseText("class BrokenReferences {}", path: "src/BrokenReferences.cs");
        var model = CSharpCompilation.Create("BrokenReferences", [tree]).GetSemanticModel(tree);

        var error = Assert.Throws<InvalidOperationException>(() => PathPolicyRules.Scan(model, CancellationToken.None));

        Assert.Contains("missing framework type 'System.IO.Path'", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Scan_KeepsACollectionSpreadIntactForReplacementGuidance()
    {
        var findings = Scan("""
            using System;
            using System.IO;

            static class Source
            {
                internal static string Compose(string root, string[] children) =>
                    Path.Join((ReadOnlySpan<string?>)[root, ..children]);
            }
            """);

        var finding = Assert.Single(findings);
        Assert.Equal("Path.Join", finding.Rule);
        Assert.Equal(["[root, ..children]"], finding.Segments);
        Assert.False(finding.SupportsRelativeReplacement);
    }

    [Fact]
    public void Scan_TracksTheValueThroughCastsAndInterpolationWithoutAddingAnotherOrigin()
    {
        var findings = Scan("""
            using System.IO;

            static class Source
            {
                internal static bool Check(string root, string child)
                {
                    object value = root + '/' + child;
                    var unboxed = (string)value;
                    var copy = $"{unboxed}";
                    return File.Exists(copy);
                }
            }
            """);

        var finding = Assert.Single(findings);
        Assert.Equal("HandBuiltPath.Concatenation", finding.Rule);
        Assert.Equal("root + '/' + child", finding.Source.ToString());
        Assert.Equal("copy", finding.Sink!.ToString());
    }

    [Fact]
    public void Scan_TracksUninitializedLocalsThroughParenthesesAndConditionalArguments()
    {
        var findings = Scan("""
            using System.IO;

            static class Source
            {
                internal static void Check(string root, string child, bool useChild)
                {
                    string path;
                    path = ((root + "/" + child));
                    File.Exists((path));
                    _ = Path.Combine(useChild ? child : "archive", "summary.txt");
                }
            }
            """);

        Assert.Equal(["HandBuiltPath.Concatenation", "Path.Combine"], findings.Select(finding => finding.Rule));
        Assert.Equal("path", findings[0].Sink!.ToString());
        Assert.Contains("useChild ? child : \"archive\"", Assert.IsAssignableFrom<IReadOnlyList<string>>(findings[1].Segments));
    }

    [Fact]
    public void Scan_RefinesNegatedRootedGuardsAndRecognizesConstantCharacterPathParts()
    {
        var findings = Scan("""
            using System.IO;

            static class Source
            {
                internal static void Check(string root, string candidate, string filename)
                {
                    var child = Path.GetFileName(candidate);
                    if (!Path.IsPathRooted(child))
                        _ = Path.GetFullPath(child, root);

                    const char shard = 'a';
                    File.Exists("reports/" + shard + "/" + filename);
                }
            }
            """);

        Assert.Equal(["Path.GetFullPath", "HandBuiltPath.Concatenation"], findings.Select(finding => finding.Rule));
        Assert.Equal(["reports", "shard", "filename"], findings[1].Segments);
    }

    [Fact]
    public void Scan_DisambiguatesDeclaredFileMethodsAndBindsFilesystemOverloads()
    {
        var findings = Scan("""
            using FrameworkDirectory = System.IO.Directory;
            using FrameworkFile = System.IO.File;

            namespace Product;

            internal static class File
            {
                internal static void Copy(string sourceFileName, string destFileName, bool overwrite) { }
            }

            internal static class Source
            {
                internal static void Copy(string root)
                {
                    var source = $"{root}/source.txt";
                    var destination = $"{root}/destination.txt";

                    File.Copy(source, destination, overwrite: true);
                    FrameworkFile.Copy(sourceFileName: source, destFileName: "backup.txt", overwrite: true);
                    FrameworkFile.Copy(sourceFileName: "input.txt", destFileName: destination, overwrite: true);
                    FrameworkDirectory.Move(sourceDirName: source, destDirName: "archive");
                    FrameworkDirectory.Move(sourceDirName: "staging", destDirName: destination);
                }
            }
            """);

        Assert.Equal(4, findings.Count);
        Assert.Contains(findings, finding => finding.Binding.Contains("sourceFileName[0]", StringComparison.Ordinal));
        Assert.Contains(findings, finding => finding.Binding.Contains("destFileName[1]", StringComparison.Ordinal));
        Assert.Contains(findings, finding => finding.Binding.Contains("sourceDirName[0]", StringComparison.Ordinal));
        Assert.Contains(findings, finding => finding.Binding.Contains("destDirName[1]", StringComparison.Ordinal));
    }

    [Fact]
    public void Scan_ClassifiesRootBoundariesAndParenthesizedLocals()
    {
        var findings = Scan("""
            using System.IO;

            internal static class LookalikePath
            {
                internal static readonly char DirectorySeparatorChar = '/';
            }

            internal static class Source
            {
                internal static string EmptyRoot() => Path.Join("", "report.txt");
                internal static string UnixRoot() => Path.Join("/var", "report.txt");
                internal static string WindowsRoot() => Path.Join(@"C:\var", "report.txt");

                internal static void Check(string child)
                {
                    const char shard = 'a';
                    File.Exists(shard + "/" + child);
                    File.Exists("assets/" + LookalikePath.DirectorySeparatorChar + child);

                    var local = "assets";
                    File.Exists($"reports/{(local)}/index.md");
                    File.Exists($"");
                }
            }
            """);

        Assert.Equal(
            ["Path.Join", "Path.Join", "Path.Join", "HandBuiltPath.Concatenation", "HandBuiltPath.Concatenation", "HandBuiltPath.Interpolation"],
            findings.Select(finding => finding.Rule));
        Assert.Equal([true, false, false], findings.Take(3).Select(finding => finding.SupportsRelativeReplacement));
        Assert.Equal(["shard", "child"], findings[3].Segments);
        Assert.Empty(Assert.IsAssignableFrom<IReadOnlyList<string>>(findings[4].Segments));
        Assert.Equal(["reports", "(local)", "index.md"], findings[5].Segments);
        Assert.True(findings[5].SupportsRelativeReplacement);
    }

    [Fact]
    public void Scan_ReportsRootedHandBuiltPathsAndKeepsProvenRelativeLocalGuidance()
    {
        var findings = Scan("""
            using System.IO;

            internal static class Source
            {
                internal static void Check(string root, string name)
                {
                    var rooted = $"{Path.DirectorySeparatorChar}exports{Path.DirectorySeparatorChar}{name}";
                    _ = File.Exists(rooted);
                    _ = Directory.Exists(Path.DirectorySeparatorChar + "exports/" + name);

                    var relative = "exports/document.txt";
                    if (!Path.IsPathRooted(relative))
                        _ = Path.GetFullPath(relative, root);
                }
            }
            """);

        Assert.Equal(["HandBuiltPath.Interpolation", "HandBuiltPath.Concatenation", "Path.GetFullPath"],
            findings.Select(finding => finding.Rule));
        Assert.All(findings, finding => Assert.False(finding.SupportsRelativeReplacement));
    }

    [Fact]
    public void Scan_RecognizesConstantSeparatorsAndComposedRootPrefixes()
    {
        var findings = Scan("""
            using System.IO;

            internal static class Source
            {
                private const char Separator = '/';
                private const string Empty = "";

                internal static void Check(string root, string child)
                {
                    File.Exists($"{root}{Separator}{child}");
                    File.Exists("C" + ":" + root + "/" + child);
                    File.Exists(Empty + Path.DirectorySeparatorChar + "reports/" + child);
                    File.Exists('C' + ":/notes/" + child);
                    File.Exists("C:/notes/" + child);
                }
            }
            """);

        Assert.Equal("HandBuiltPath.Interpolation", findings[0].Rule);
        Assert.Equal(5, findings.Count);
        Assert.All(findings.Skip(1), finding =>
        {
            Assert.Equal("HandBuiltPath.Concatenation", finding.Rule);
            Assert.Empty(Assert.IsAssignableFrom<IReadOnlyList<string>>(finding.Segments));
        });
        Assert.Equal(["root", "child"], findings[0].Segments);
        Assert.All(findings, finding => Assert.False(finding.SupportsRelativeReplacement));
    }

    [Fact]
    public void Scan_KeepsKnownSegmentsAndOmitsFormattingAndDynamicDrivePrefixes()
    {
        var findings = Scan("""
            using System.IO;

            static class Source
            {
                internal static void Check(string root, string child, int id)
                {
                    const char bucket = '7';
                    const string subdirectory = "reports";
                    File.Exists($"{bucket}/{child}");
                    File.Exists($"{root}/{id:000}");
                    File.Exists($"{root}/{id,4}");
                    File.Exists($"C{child}/archive");
                    File.Exists($"{root}:/archive");
                    File.Exists($"{root}{child}/archive");
                    File.Exists($"assets/{subdirectory,3}/index.md");
                }
            }
            """);

        Assert.Equal(7, findings.Count);
        Assert.Equal(["bucket", "child"], findings[0].Segments);
        Assert.All(findings.Skip(1), finding => Assert.Empty(finding.Segments!));
        Assert.True(findings[^1].SupportsRelativeReplacement);
    }

    [Fact]
    public void Scan_ComposesInterpolationsWithPlusAndCompoundAssignment()
    {
        var findings = Scan("""
            using System.IO;

            internal static class Source
            {
                internal static void Check(string root, string child)
                {
                    File.Exists($"{root}/" + child);

                    var interpolated = root;
                    interpolated += $"/{child}";
                    File.Exists(interpolated);

                    var concatenated = root;
                    concatenated += "/" + child;
                    File.Exists(concatenated);

                    File.Exists($"{root}/{child}.json");
                    File.Exists(root + "/draft" + child);

                    var suffixed = root;
                    suffixed += $"/{child}.json";
                    File.Exists(suffixed);
                }
            }
            """);

        var plus = Assert.Single(findings, finding => finding.Source.ToString() == "$\"{root}/\" + child");
        Assert.Equal(["root", "child"], plus.Segments);

        var interpolationAssignment = Assert.Single(findings, finding =>
            finding.Source.ToString() == "interpolated += $\"/{child}\"");
        Assert.Equal(["interpolated", "child"], interpolationAssignment.Segments);

        var plusAssignment = Assert.Single(findings, finding =>
            finding.Source.ToString() == "concatenated += \"/\" + child");
        Assert.Equal(["concatenated", "child"], plusAssignment.Segments);

        var inexactGuidance = findings.Where(finding =>
            finding.Source.ToString().Contains(".json", StringComparison.Ordinal)
            || finding.Source.ToString() == "root + \"/draft\" + child").ToArray();
        Assert.Equal(3, inexactGuidance.Length);
        Assert.All(inexactGuidance, finding => Assert.Empty(finding.Segments!));
    }

    [Fact]
    public void Scan_KeepsRelativeLocalGuidanceAndOmitsEmptyJoinArgumentsOnlyFromSegments()
    {
        var findings = Scan("""
            using System.IO;

            internal static class Source
            {
                private const string Empty = "";

                internal static void Check()
                {
                    _ = Path.Join(Empty, "", "reports", "index.md");
                    _ = Path.Combine(Empty, "", "reports", "index.md");

                    var relative = "assets";
                    if (!Path.IsPathRooted(relative))
                        File.Exists($"{relative}/index.md");
                }
            }
            """);

        Assert.Equal(["Path.Join", "Path.Combine", "HandBuiltPath.Interpolation"],
            findings.Select(finding => finding.Rule));
        Assert.Equal(["\"reports\"", "\"index.md\""], findings[0].Segments);
        Assert.Equal(["Empty", "\"\"", "\"reports\"", "\"index.md\""], findings[1].Segments);
        Assert.True(findings[0].SupportsRelativeReplacement);
        Assert.True(findings[2].SupportsRelativeReplacement);
        Assert.Equal(["relative", "index.md"], findings[2].Segments);
    }

    [Fact]
    public void Scan_ReportsAnExplicitlyEmptyJoinWithoutReplacementSegments()
    {
        var finding = Assert.Single(Scan("""
            using System.IO;

            static class Source
            {
                internal static string Check() => Path.Join(new string[] { });
            }
            """));

        Assert.Equal("Path.Join", finding.Rule);
        Assert.Empty(finding.Segments!);
        Assert.False(finding.SupportsRelativeReplacement);
    }

    [Fact]
    public void Scan_RequiresANonemptyLeadingLocalBeforeRecommendingARelativePath()
    {
        var findings = Scan("""
            using System.IO;

            static class Source
            {
                internal static void Check(bool choose)
                {
                    var empty = "";
                    File.Exists($"{empty}/first.txt");
                    File.Exists(empty + "/second.txt");

                    var maybeEmpty = choose ? "assets" : "";
                    File.Exists($"{maybeEmpty}/third.txt");
                    File.Exists($"{maybeEmpty}assets/safe.txt");

                    var nonempty = choose ? "assets" : "reports";
                    File.Exists($"{nonempty}/fourth.txt");

                    Replace(ref nonempty);
                    if (!Path.IsPathRooted(nonempty))
                        File.Exists($"{nonempty}/fifth.txt");

                    var rooted = "/assets";
                    Replace(ref rooted);
                    if (!Path.IsPathRooted(rooted))
                        File.Exists($"{rooted}/sixth.txt");
                }

                private static void Replace(ref string value) => value = "";
            }
            """);

        Assert.Equal([false, false, false, true, true, false, false],
            findings.Select(finding => finding.SupportsRelativeReplacement));
        Assert.All(findings.Take(3), finding => Assert.Empty(finding.Segments!));
        Assert.Equal(["nonempty", "fourth.txt"], findings[4].Segments);
    }

    [Fact]
    public void Scan_RequiresANonemptyPrefixForAFormattedStringConstant()
    {
        var findings = Scan("""
            using System.IO;

            static class Source
            {
                internal static void Check()
                {
                    const string Empty = "";
                    const string Nonempty = "assets";
                    File.Exists($"{Empty,0}/first.txt");
                    File.Exists($"{Nonempty,0}/second.txt");
                }
            }
            """);

        Assert.Equal([false, true], findings.Select(finding => finding.SupportsRelativeReplacement));
        Assert.All(findings, finding => Assert.Empty(finding.Segments!));
    }

    [Fact]
    public void Scan_RequiresANonemptyPrefixBeforeAPossibleDriveRoot()
    {
        var findings = Scan("""
            using System.IO;

            static class Source
            {
                internal static void Check(bool choose, string name)
                {
                    var maybeEmpty = choose ? "backup" : "";
                    var nonempty = choose ? "backup" : "assets";
                    File.Exists($"{maybeEmpty}C:/first.txt");
                    File.Exists(maybeEmpty + "C" + ":/second.txt");
                    File.Exists($"{nonempty}C:/third.txt");
                    File.Exists($"{maybeEmpty}C{name}/fourth.txt");
                    File.Exists($"{maybeEmpty}C/fifth.txt");
                }
            }
            """);

        Assert.Equal([false, false, true, false, true], findings.Select(finding => finding.SupportsRelativeReplacement));
        Assert.All(findings, finding => Assert.Empty(finding.Segments!));
    }

    private static IReadOnlyList<PathPolicyFinding> Scan(string source,
        OutputKind outputKind = OutputKind.DynamicallyLinkedLibrary, Action<SyntaxNode>? graphCreated = null)
    {
        var tree = CSharpSyntaxTree.ParseText(source, path: "src/Sample.cs");
        var compilation = CSharpCompilation.Create("PathPolicyRuleFixtures", [tree], References,
            new CSharpCompilationOptions(outputKind));
        Assert.DoesNotContain(compilation.GetDiagnostics(), diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        return PathPolicyRules.Scan(compilation.GetSemanticModel(tree), CancellationToken.None, graphCreated);
    }

    private static MetadataReference[] GetFrameworkReferences()
    {
        var paths = (string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!;
        return paths.Split(Path.PathSeparator).Order(StringComparer.Ordinal)
            .Select(path => MetadataReference.CreateFromFile(path)).ToArray();
    }
}
