using ForgeTrust.AppSurface.Evidence.Validation;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace ForgeTrust.AppSurface.Aspire.Tests;

public sealed class PathPolicySemanticRuleTests
{
    private static readonly MetadataReference[] References = GetFrameworkReferences();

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

    [Fact]
    public void Scan_FailsWhenAKnownFrameworkCandidateCannotBeBound()
    {
        var tree = CSharpSyntaxTree.ParseText("""
            using static System.IO.Path;
            static class Source
            {
                internal static string Build() => Combine(1, 2);
            }
            """, path: "src/Unbound.cs");
        var model = CSharpCompilation.Create("UnboundFixture", [tree], References).GetSemanticModel(tree);

        var error = Assert.Throws<InvalidOperationException>(() => PathPolicyRules.Scan(model, CancellationToken.None));

        Assert.Equal("Could not bind a filesystem path candidate at line 4.", error.Message);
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
        Assert.Equal(["assets", "LookalikePath.DirectorySeparatorChar", "child"], findings[4].Segments);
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

    private static IReadOnlyList<PathPolicyFinding> Scan(string source,
        OutputKind outputKind = OutputKind.DynamicallyLinkedLibrary)
    {
        var tree = CSharpSyntaxTree.ParseText(source, path: "src/Sample.cs");
        var compilation = CSharpCompilation.Create("PathPolicyRuleFixtures", [tree], References,
            new CSharpCompilationOptions(outputKind));
        Assert.DoesNotContain(compilation.GetDiagnostics(), diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        return PathPolicyRules.Scan(compilation.GetSemanticModel(tree), CancellationToken.None);
    }

    private static MetadataReference[] GetFrameworkReferences()
    {
        var paths = (string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!;
        return paths.Split(Path.PathSeparator).Order(StringComparer.Ordinal)
            .Select(path => MetadataReference.CreateFromFile(path)).ToArray();
    }
}
