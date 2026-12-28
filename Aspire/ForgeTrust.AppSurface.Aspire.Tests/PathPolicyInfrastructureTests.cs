using System.Text;
using System.Text.Json;
using CliWrap;
using CliWrap.Buffered;
using ForgeTrust.AppSurface.Evidence.Validation;
using ForgeTrust.AppSurface.Testing;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace ForgeTrust.AppSurface.Aspire.Tests;

public sealed class PathPolicyInfrastructureTests : IDisposable
{
    private static readonly string ValidKey = "path-policy-v1:" + new string('a', 64);
    private readonly string _root = Directory.CreateTempSubdirectory("path-policy-infrastructure-").FullName;
    private readonly RepositoryGitChanges _changes = new();

    private const int SharingViolation = unchecked((int)0x80070020);
    private const int LockViolation = unchecked((int)0x80070021);

    [Fact]
    public void SolutionBuild_RejectsMismatchedRootsAndUnknownModes()
    {
        var checkout = TestPathUtils.PathUnder(_root, "checkout");
        var snapshot = TestPathUtils.PathUnder(_root, "snapshot");
        var shared = new PathPolicySolutionBuild(SolutionBuildMode.SharedCheckout, checkout);
        var baseline = new PathPolicySolutionBuild(SolutionBuildMode.FilteredBaseline, snapshot);

        shared.Validate(snapshot);
        baseline.Validate(snapshot);
        Assert.Throws<ArgumentException>(() => shared.Validate(checkout));
        Assert.Throws<ArgumentException>(() => baseline.Validate(checkout));
        Assert.Throws<ArgumentException>(() => (shared with { Root = "relative" }).Validate(snapshot));
        Assert.Throws<ArgumentException>(() => (shared with { Mode = (SolutionBuildMode)99 }).Validate(snapshot));
    }

    [Fact]
    public void FixturePlan_RetainsOnlySelectedFrameworksAndIncludesUnrequestedSiblingsForBinding()
    {
        var project = TestPathUtils.PathUnder(_root, "Owner.csproj");
        var selected = TestPathUtils.PathUnder(_root, "Program.cs");
        var sibling = TestPathUtils.PathUnder(_root, "Types.cs");
        File.WriteAllText(selected, "class Program {}");
        File.WriteAllText(sibling, "class Types {}");
        var first = new ProjectEvaluationContext("net10.0", [], [])
        {
            StagedSources = [new(selected, "Example"), new(sibling, "Example")],
        };
        var second = new ProjectEvaluationContext("net9.0", [], []) { StagedSources = [new(sibling, "Example")] };
        var projects = new Dictionary<string, ProjectInventory> { [project] = new(project, false, [first, second]) };
        bool IsRequested(string path) => path == selected;
        var mapped = new Dictionary<string, string>();

        var plan = new PathPolicyFixturePlan(_root, mapped, IsRequested, projects, new HashSet<string>());

        var group = Assert.Single(plan.Groups);
        Assert.Equal(new ProjectCaptureKey(project, "net10.0"), Assert.Single(plan.Owners));
        Assert.Equal([selected, sibling], group.Paths);
        Assert.Equal("Example", group.AssemblyName);
        Assert.False(group.Expanded);

        var expanded = new PathPolicyFixturePlan(_root, mapped, IsRequested, projects, new HashSet<string> { project });
        Assert.Equal(2, expanded.Owners.Count);
        Assert.All(expanded.Groups, item => Assert.True(item.Expanded));
    }

    [Fact]
    public void FixturePlan_RejectsMissingNonSourceDuplicateAndInconsistentStagedInputs()
    {
        var project = TestPathUtils.PathUnder(_root, "Owner.csproj");
        var first = TestPathUtils.PathUnder(_root, "First.cs");
        var second = TestPathUtils.PathUnder(_root, "Second.cs");
        File.WriteAllText(project, "<Project />");
        File.WriteAllText(first, "");
        File.WriteAllText(second, "");

        AssertInvalid("not a C# file", new StagedFixtureSource(TestPathUtils.PathUnder(_root, "Missing.cs"), null));
        AssertInvalid("not a C# file", new StagedFixtureSource(project, null));
        AssertInvalid("distinct source paths", new(first, null), new(first, null));
        AssertInvalid("one assembly name", new(first, "A"), new(second, "B"));

        void AssertInvalid(string diagnostic, params StagedFixtureSource[] sources)
        {
            var context = new ProjectEvaluationContext("net10.0", [], []) { StagedSources = sources };
            var projects = new Dictionary<string, ProjectInventory> { [project] = new(project, false, [context]) };
            var error = Assert.Throws<InvalidOperationException>(() => new PathPolicyFixturePlan(_root,
                new Dictionary<string, string>(), _ => false, projects, new HashSet<string> { project }));
            Assert.Contains(diagnostic, error.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ReadAnalyzerResult_RequiresOneMatchingCompletionAndRetainsCleanInputs()
    {
        var request = new PathPolicyAnalyzerRequest(_root, new("src/Lib.csproj", "net10.0", "Release"), "attempt");
        var report = new PathPolicyAnalyzerReport(request, false, new() { ["src/Clean.cs"] = [] });
        var complete = Diagnostic(report);
        var unrelated = new { ruleId = "CS0168" };

        Assert.Null(PathPolicyCompilation.ReadAnalyzerResult(Log(), request));
        Assert.Null(PathPolicyCompilation.ReadAnalyzerResult(Log(unrelated), request));
        var accepted = PathPolicyCompilation.ReadAnalyzerResult(Log(unrelated, complete), request);
        Assert.NotNull(accepted);
        Assert.Empty(accepted.Sources["src/Clean.cs"]);
        Assert.Throws<InvalidDataException>(() => PathPolicyCompilation.ReadAnalyzerResult(Log(complete, complete), request));
        Assert.Throws<InvalidDataException>(() => PathPolicyCompilation.ReadAnalyzerResult(Log(complete), request with { Attempt = "stale" }));
        Assert.Throws<InvalidDataException>(() => PathPolicyCompilation.ReadAnalyzerResult(Log(complete), request with
        {
            Owner = request.Owner with { Configuration = "Debug" }
        }));
        var incomplete = report with { Sources = new() { ["src/Clean.cs"] = null! } };
        Assert.Throws<InvalidDataException>(() => PathPolicyCompilation.ReadAnalyzerResult(Log(Diagnostic(incomplete)), request));
        Assert.Throws<JsonException>(() => PathPolicyCompilation.ReadAnalyzerResult(Log(Diagnostic(new { })), request));
        Assert.Throws<InvalidDataException>(() => PathPolicyCompilation.ReadAnalyzerResult(Log(Diagnostic(null)), request));
        var missingPayload = new { ruleId = "ASPATH001", properties = new { customProperties = new { pathPolicy = (string?)null } } };
        Assert.Throws<JsonException>(() => PathPolicyCompilation.ReadAnalyzerResult(Log(missingPayload), request));

        static JsonElement Log(params object[] results) => JsonSerializer.SerializeToElement(new { runs = new[] { new { results } } });
        static object Diagnostic(object? payload) => new
        {
            ruleId = "ASPATH001",
            properties = new { customProperties = new { pathPolicy = JsonSerializer.Serialize(payload, PathPolicyVerifier.ReportOptions) } }
        };
    }

    [Fact]
    public async Task SharedModelAdmitsDeclaredOutputsAndPackageInputsButRejectsChangedSourceText()
    {
        var checkout = Directory.CreateDirectory(TestPathUtils.PathUnder(_root, "checkout")).FullName;
        var generated = Directory.CreateDirectory(TestPathUtils.PathUnder(checkout, "generated")).FullName;
        var packages = Directory.CreateDirectory(TestPathUtils.PathUnder(checkout, "packages")).FullName;
        var source = TestPathUtils.PathUnder(checkout, "Source.cs");
        var committed = TestPathUtils.PathUnder(_root, "committed.cs");
        var package = TestPathUtils.PathUnder(packages, "Package.cs");
        var output = TestPathUtils.PathUnder(checkout, "FromTarget.cs");
        await File.WriteAllTextAsync(source, "class Source {}");
        await File.WriteAllTextAsync(committed, "class Source {}");
        await File.WriteAllTextAsync(package, "class Package {}");
        await File.WriteAllTextAsync(output, "class FromTarget {}");
        var models = new PathPolicyModelBuilder(checkout, _root, new Dictionary<string, string> { [source] = committed });
        var capture = new CompilerCapture("net10.0", false, ["-target:library", source, package, output], generated, packages)
        {
            GeneratedInputs = [output],
        };
        var owner = new PathPolicyOwner("Owner.csproj", "net10.0", "Release");
        var project = TestPathUtils.PathUnder(checkout, owner.EntryPath);

        var model = await models.BuildAsync(owner, capture, project, CancellationToken.None);
        Assert.Equal(3, model.CompilerSourcePaths.Count);

        await File.WriteAllTextAsync(source, "class Other {}");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            models.BuildAsync(owner, capture, project, CancellationToken.None));
        Assert.Contains("differs from committed text", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StagedConfigWithoutDomainPreservesTheOwnerAndRejectsAnUncapturedSource()
    {
        var directory = TestPathUtils.PathUnder(_root, "tests", "config-package-consumer");
        var missing = TestPathUtils.PathUnder(directory, "Program.cs");
        var compilation = CSharpCompilation.Create("Owner");
        var owner = new LoadedProjectContext(new("src/Owner.csproj", "net10.0", "Release"), false, compilation,
            new Dictionary<string, Microsoft.CodeAnalysis.SyntaxTree>(), new HashSet<string>(),
            CSharpCommandLineParser.Default.Parse([], _root, sdkDirectory: null));
        var models = new PathPolicyModelBuilder(_root, TestPathUtils.PathUnder(_root, "scratch"));

        var bound = await PathPolicyStagedPrograms.PrepareFixtureCompilationAsync(_root, directory, owner, models, CancellationToken.None);

        Assert.Same(compilation, bound);
        var error = Assert.Throws<InvalidOperationException>(() =>
            owner.Source(missing, "tests/config-package-consumer/Program.cs", expanded: false));
        Assert.Contains("omitted selected source", error.Message, StringComparison.Ordinal);
        Assert.Contains(missing, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(SharingViolation)]
    [InlineData(LockViolation)]
    public async Task Scratch_RetriesOnlyDeletionWhenWindowsReleasesAnSdkFile(int hresult)
    {
        var scans = 0;
        var deletions = 0;
        var result = await PathPolicyScratch.RunWithCleanupAsync(() => Task.FromResult(++scans), () =>
        {
            if (++deletions == 1)
                throw new IOException("File still in use", hresult);
        }, windows: true);

        Assert.Equal(1, result);
        Assert.Equal(1, scans);
        Assert.Equal(2, deletions);
    }

    [Theory]
    [InlineData(true, SharingViolation, 4)]
    [InlineData(false, SharingViolation, 1)]
    [InlineData(true, unchecked((int)0x80070005), 1)]
    public async Task Scratch_ReportsCleanupFailureAfterSuccessfulScan(bool windows, int hresult, int expectedAttempts)
    {
        var failure = new IOException("Cannot delete", hresult);
        var attempts = 0;
        var error = await Assert.ThrowsAsync<IOException>(() =>
            PathPolicyScratch.RunWithCleanupAsync(() => Task.FromResult(0), () =>
            {
                attempts++;
                throw failure;
            }, windows));

        Assert.Same(failure, error);
        Assert.Equal(expectedAttempts, attempts);
    }

    [Fact]
    public async Task Scratch_PreservesCompilerFailureWhenWindowsCannotRemoveTheSnapshot()
    {
        using var diagnostics = new StringWriter();
        ValidationConsole.Use(TextWriter.Null, diagnostics);
        var compilerFailure = new InvalidOperationException("SDK compiler-context acquisition failed: error CS0103");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PathPolicyScratch.RunWithCleanupAsync(() => Task.FromException<int>(compilerFailure),
                () => throw new IOException("Locked file\nsecond line", SharingViolation), windows: true));

        Assert.Same(compilerFailure, error);
        Assert.Contains("Locked file second line", diagnostics.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Scratch_PreservesCallerCancellationWhenCleanupIsDenied()
    {
        using var diagnostics = new StringWriter();
        ValidationConsole.Use(TextWriter.Null, diagnostics);
        var cancelled = new CancellationToken(canceled: true);
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            PathPolicyScratch.RunWithCleanupAsync(() => Task.FromCanceled<int>(cancelled),
                () => throw new UnauthorizedAccessException("Denied"), windows: true));

        Assert.Equal(cancelled, error.CancellationToken);
        Assert.Contains("Denied", diagnostics.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Scratch_DoesNotHideUnexpectedCleanupErrors()
    {
        var failure = new InvalidOperationException("Unexpected failure");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PathPolicyScratch.RunWithCleanupAsync(() => Task.FromException<int>(new IOException()),
                () => throw failure, windows: true));

        Assert.Same(failure, error);
    }

    [Fact]
    public void SafeText_BoundsDiagnosticsAndRemovesWorkflowLineBreaks()
    {
        var text = "path\r\n::error::next\0line\u2028separator\u2029end" + new string('x', 2_000);

        var safe = PathPolicyVerifier.SafeText(text);

        Assert.StartsWith("path  ::error::next line separator end", safe, StringComparison.Ordinal);
        Assert.Equal(1_200, safe.Length);
        Assert.DoesNotContain(safe, c => char.IsControl(c) || c is '\u2028' or '\u2029');
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("""{"sdk":{"version":"SDK"},"test":{"runner":"VSTest"}}""")]
    [InlineData("""{"sdk":{"version":"SDK","paths":["sdks"]}}""")]
    [InlineData("""{"sdk":{"version":"99.0.100","rollForward":"disable"}}""")]
    public async Task SdkSelection_KeepsTheFullScanWhenEquivalenceIsNotProven(string other)
    {
        var dotnet = TestDotnetHost.ResolveExisting();
        var version = await Cli.Wrap(dotnet).WithArguments(["--version"])
            .WithWorkingDirectory(TestPathUtils.FindRepoRoot(AppContext.BaseDirectory)).ExecuteBufferedAsync();
        var selected = version.StandardOutput.Trim();
        var text = JsonSerializer.Serialize(new { sdk = new { version = selected, rollForward = "disable" } });
        var configuration = Encoding.UTF8.GetBytes(text);
        var rejected = Encoding.UTF8.GetBytes(other.Replace("SDK", selected, StringComparison.Ordinal));

        Assert.True(await IsUnchangedAsync(configuration, Encoding.UTF8.GetBytes(
            "// Comments are valid here.\n" + text.Replace("disable", "patch", StringComparison.Ordinal))));
        Assert.False(await IsUnchangedAsync(configuration, Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(text)).ToArray()));
        Assert.False(await IsUnchangedAsync(configuration, configuration, TimeSpan.Zero));
        Assert.False(await IsUnchangedAsync(configuration, rejected));
        Assert.False(await IsUnchangedAsync(rejected, configuration));

        Task<bool> IsUnchangedAsync(byte[] before, byte[] after, TimeSpan? timeout = null) =>
            PathPolicySdkSelection.IsUnchangedAsync(before, after, dotnet, CancellationToken.None, timeout);
    }

    [Fact]
    public async Task SdkSelection_TreatsANestedDuplicatePropertyAsUnproven()
    {
        var configuration = Encoding.UTF8.GetBytes(
            """{"sdk":{"version":"10.0.402"},"test":{"runner":"first","runner":"second"}}""");

        Assert.False(await PathPolicySdkSelection.IsUnchangedAsync(
            configuration, configuration, TestDotnetHost.ResolveExisting(), CancellationToken.None));
    }

    [Theory]
    [InlineData("--unexpected", "value", "Unrecognized option(s)")]
    [InlineData("--event-name", "workflow_dispatch", "Choose --base")]
    [InlineData("--event-file", "unneeded.json", "Choose --base")]
    public async Task Operation_RejectsUnsupportedOrConflictingOptions(string option, string value, string diagnostic)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var result = await Cli.Wrap(TestDotnetHost.ResolveExisting())
            .WithArguments([typeof(Program).Assembly.Location, "path-policy", "--repository", _root,
                "--base", "main", option, value])
            .WithWorkingDirectory(_root)
            .WithValidation(CommandResultValidation.None)
            .ExecuteBufferedAsync(deadline.Token);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains(diagnostic, result.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Operation_RequiresARepositoryAndAcceptsADocsOnlyComparison()
    {
        Assert.Equal(2, await Program.RunAsync(
            ["path-policy", "--base", "main"], CancellationToken.None));

        await InitializeRepositoryAsync();
        Write(PathPolicyExceptions.RepositoryPath, "entries: []\n");
        Write("README.md", "# Base\n");
        var baseline = await CommitAllAsync("baseline");
        Write("README.md", "# Docs-only update\n");
        await CommitAllAsync("docs only");

        var exit = await Program.RunAsync(
            ["path-policy", "--repository", _root, "--base", baseline,
                "--dotnet", TestDotnetHost.ResolveExisting()],
            CancellationToken.None);

        Assert.Equal(0, exit);
    }

    [Fact]
    public void Key_DistinguishesIdenticalCallsAcrossDeclarationShapesAndIgnoresLineShifts()
    {
        const string source = """
            using System;
            using System.IO;

            namespace Fixture;

            internal sealed class Sample<T>
            {
                private static string root = ".";
                private const string child = "sample.txt";

                internal string Property => Path.Combine(root, child);
                internal string Accessor { get => Path.Combine(root, child); }
                internal string this[int index] => Path.Combine(root, child);
                internal event Action Changed
                {
                    add { _ = Path.Combine(root, child); }
                    remove { }
                }

                internal string Methods()
                {
                    string Local() => Path.Combine(root, child);
                    Func<string, string> simple = root => Path.Combine(root, child);
                    Func<string, string> parenthesized = (root) => Path.Combine(root, child);
                    Func<string, string> anonymous = delegate(string root) { return Path.Combine(root, child); };
                    return Local();
                }
            }
            """;
        static string[] GetKeys(string text) => CSharpSyntaxTree.ParseText(text).GetRoot().DescendantNodes()
            .OfType<InvocationExpressionSyntax>()
            .Where(call => call.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Combine" })
            .Select(call => PathPolicyExceptions.Key("Path.Combine", "src/Sample.cs", call)).ToArray();

        var keys = GetKeys(source);

        Assert.Equal(8, keys.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(keys, GetKeys("// Added lines\n\n" + source));
    }

    [Fact]
    public void Key_DistinguishesTopLevelAndPrimaryConstructorPathsFromAccessorAndLocalPaths()
    {
        const string source = """
            using System.IO;
            _ = Path.Combine("root", "child");

            internal class Parent(string path) { }

            internal sealed class Sample(string root) : Parent(Path.Combine("root", "child"))
            {
                internal string Automatic { get; } = Path.Combine("root", "child");
                internal string Getter { get => Path.Combine("root", "child"); }
                internal string this[int index]
                {
                    get { return Path.Combine("root", "child"); }
                }

                internal string UseLocal()
                {
                    string Local()
                    {
                        return Path.Combine("root", "child");
                    }
                    return Local();
                }
            }
            """;

        static string[] Keys(string text) => CSharpSyntaxTree.ParseText(text).GetRoot().DescendantNodes()
            .OfType<InvocationExpressionSyntax>()
            .Where(call => call.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Combine" })
            .Select(call => PathPolicyExceptions.Key("Path.Combine", "src/Sample.cs", call))
            .ToArray();

        var keys = Keys(source);
        Assert.Equal(6, keys.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(keys, Keys("// Header added above the script\n\n" + source));
    }

    public static TheoryData<string[], string> InvalidEntryMetadata => new()
    {
        { ["unstructured metadata"], "Invalid path-policy exception line" },
        { ["key: " + ValidKey, "category: DynamicUnderBasePath", "path: src/Paths.cs", "reason: legacy", "expire: 2030-01-01"], "Unknown path-policy exception field" },
        { ["key: " + ValidKey, "key: " + ValidKey, "category: DynamicUnderBasePath", "path: src/Paths.cs", "reason: legacy"], "Duplicate path-policy exception field" },
        { ["category: DynamicUnderBasePath", "path: src/Paths.cs", "reason: legacy"], "must include key" },
        { ["key: " + ValidKey, "path: src/Paths.cs", "reason: legacy"], "must include category" },
        { ["key: " + ValidKey, "category: DynamicUnderBasePath", "reason: legacy"], "must include path" },
        { ["key: " + ValidKey, "category: DynamicUnderBasePath", "path: src/Paths.cs"], "must include reason" },
        { ["key: " + ValidKey, "category: DynamicUnderBasePath", "path: src/Paths.cs", "reason: "], "must include reason" },
        { ["key: " + ValidKey, "category: DynamicUnderBasePath", "path: src/Paths.cs", "reason: # explanation pending"], "must include reason" },
        { ["key: malformed", "category: DynamicUnderBasePath", "path: src/Paths.cs", "reason: legacy"], "must use a path-policy-v1:" },
        { ["key: path-policy-v1:short", "category: DynamicUnderBasePath", "path: src/Paths.cs", "reason: legacy"], "64 lowercase hexadecimal" },
        { ["key: " + ValidKey[..^1] + "G", "category: DynamicUnderBasePath", "path: src/Paths.cs", "reason: legacy"], "must use a path-policy-v1:" },
        { ["key: " + ValidKey, "category: DynamicUnderBasePath", "path: /src/Paths.cs", "reason: legacy"], "normalized repository-relative path" },
        { ["key: " + ValidKey, "category: DynamicUnderBasePath", "path: ../Sample.cs", "reason: legacy"], "normalized repository-relative path" },
        { ["key: " + ValidKey, "category: DynamicUnderBasePath", "path: C:/src/Paths.cs", "reason: legacy"], "normalized repository-relative path" },
        { ["key: " + ValidKey, "category: DynamicUnderBasePath", "path: src\\Paths.cs", "reason: legacy"], "normalized repository-relative path" },
        { ["key: " + ValidKey, "category: DynamicUnderBasePath", "path: src/../Paths.cs", "reason: legacy"], "normalized repository-relative path" },
        { ["key: " + ValidKey, "category: DynamicUnderBasePath", "path: src//Paths.cs", "reason: legacy"], "normalized repository-relative path" },
        { ["key: " + ValidKey, "category: DynamicUnderBasePath", "path: src/./Paths.cs", "reason: legacy"], "normalized repository-relative path" },
        { ["key: " + ValidKey, "category: DynamicUnderBasePath", "path: src/Paths.cs", "reason: legacy", "expires: 2026/12/31"], "malformed expires value" },
        { ["key: " + ValidKey, "category: DynamicUnderBasePath", "path: src/Paths.cs", "reason: legacy", "expires: 2026-13-40"], "yyyy-MM-dd" },
        { ["key: " + ValidKey, "category: DynamicUnderBasePath", "path: src/Paths.cs", "reason: legacy", "expires: 2000-01-01"], "expired on 2000-01-01" },
    };

    [Fact]
    public void Key_DistinguishesIdenticalSiblingGuardsAndIgnoresUnrelatedStatements()
    {
        const string source = """
            using System.IO;

            class Paths
            {
                void Read(bool ready, string root, string child)
                {
                    if (ready) { Path.Join(root, child); }
                    if (ready) { Path.Join(root, child); }
                }
            }
            """;
        var keys = Keys(source);
        var shifted = source.Replace("if (ready)", "if (!ready) { return; }\n        if ((ready))",
            StringComparison.Ordinal);

        Assert.NotEqual(keys[0], keys[1]);
        Assert.Equal(keys, Keys(shifted));

        static string[] Keys(string text) => CSharpSyntaxTree.ParseText(text).GetRoot().DescendantNodes()
            .OfType<InvocationExpressionSyntax>().Select(call => PathPolicyExceptions.Key("Path.Join", "Paths.cs", call))
            .ToArray();
    }

    [Fact]
    public void Parse_PreservesValidExceptionOrderAndSupportsEmptyEntries()
    {
        var content = string.Join("\r\n",
            "# Existing entries remain in source order.",
            "entries:",
            $"  - key: {ValidKey}",
            "    category: DynamicUnderBasePath",
            "    path: src/First.cs",
            "    reason: first exception",
            "    expires: 2099-12-31",
            $"  - key: {ValidKey[..^1]}b",
            "    category: DynamicUnderBasePath",
            "    path: tests/Second.cs",
            "    reason: second exception",
            string.Empty);

        var parsed = PathPolicyExceptions.Parse(content);

        Assert.Collection(
            parsed.Entries,
            first =>
            {
                Assert.Equal(ValidKey, first.Key);
                Assert.Equal("src/First.cs", first.Path);
                Assert.Equal("first exception", first.Reason);
            },
            second =>
            {
                Assert.Equal(ValidKey[..^1] + "b", second.Key);
                Assert.Equal("tests/Second.cs", second.Path);
                Assert.Equal("second exception", second.Reason);
            });
        Assert.Empty(PathPolicyExceptions.Parse("entries: []\n# no active exceptions\n").Entries);
        Assert.Throws<ArgumentNullException>(() => PathPolicyExceptions.Parse(null!));
    }

    [Theory]
    [MemberData(nameof(InvalidEntryMetadata))]
    public void Parse_RejectsMalformedOrUnsafeExceptionMetadata(string[] fields, string expectedMessage)
    {
        var exception = Assert.Throws<InvalidOperationException>(() =>
            PathPolicyExceptions.Parse(Document(Entry(fields))));

        Assert.Contains(expectedMessage, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_RejectsDuplicateExceptionKeysAcrossEntries()
    {
        var content = Document(
            Entry(ValidFields(ValidKey, "src/First.cs")),
            Entry(ValidFields(ValidKey, "src/Second.cs")));

        var exception = Assert.Throws<InvalidOperationException>(() => PathPolicyExceptions.Parse(content));

        Assert.Contains("Duplicate path-policy exception key", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Key_NormalizesRepositoryPathAndBindsTheFilesystemSink()
    {
        const string sourceText = """
            using System.IO;

            namespace PathPolicyFixture;

            internal static class Paths<T>
            {
                internal static string Build(string root) => Path.Combine(root, "child");

                internal static void Create(string root) => Directory.CreateDirectory(root + "/child");
            }
            """;
        var firstRoot = CSharpSyntaxTree.ParseText(sourceText).GetRoot();
        var shiftedRoot = CSharpSyntaxTree.ParseText("// moved without changing the occurrence\n" + sourceText).GetRoot();
        var firstSource = firstRoot.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Single(invocation => invocation.Expression.ToString() == "Path.Combine");
        var shiftedSource = shiftedRoot.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Single(invocation => invocation.Expression.ToString() == "Path.Combine");

        var slashKey = PathPolicyExceptions.Key("DynamicUnderBasePath", "src/Paths.cs", firstSource);
        var backslashKey = PathPolicyExceptions.Key("DynamicUnderBasePath", "src\\Paths.cs", shiftedSource);
        var createInvocation = firstRoot.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Single(invocation => invocation.Expression.ToString() == "Directory.CreateDirectory");
        var createSource = createInvocation.ArgumentList.Arguments.Single().Expression;
        var unboundSinkKey = PathPolicyExceptions.Key("DynamicUnderBasePath", "src/Paths.cs", createSource);
        const string directoryBinding = "System.IO.Directory.CreateDirectory(System.String)";
        const string alternateDirectoryBinding = "Fixture.Directory.CreateDirectory(System.String)";
        var boundSinkKey = PathPolicyExceptions.Key("DynamicUnderBasePath", "src/Paths.cs", createSource,
            createInvocation, directoryBinding);
        var alternateBoundSinkKey = PathPolicyExceptions.Key("DynamicUnderBasePath", "src/Paths.cs", createSource,
            createInvocation, alternateDirectoryBinding);
        var unboundSinkWithNodeKey = PathPolicyExceptions.Key("DynamicUnderBasePath", "src/Paths.cs", createSource,
            createInvocation);
        var unboundSinkWithEmptyBindingKey = PathPolicyExceptions.Key("DynamicUnderBasePath", "src/Paths.cs", createSource,
            createInvocation, string.Empty);

        Assert.Equal(slashKey, backslashKey);
        Assert.Equal("path-policy-v1:f656fd19f1ee851dd62da5f161888de6ecbff7f1d66b79aceb56d5cf32df12a7", slashKey);
        Assert.Equal("path-policy-v1:841296c2bedee4967c9b94d37673fc54f7a5cc343505781cc7a5a15a14bb3302", boundSinkKey);
        Assert.NotEqual(unboundSinkKey, boundSinkKey);
        Assert.NotEqual(boundSinkKey, alternateBoundSinkKey);
        Assert.NotEqual(unboundSinkKey, unboundSinkWithNodeKey);
        Assert.Equal(unboundSinkWithNodeKey, unboundSinkWithEmptyBindingKey);
        Assert.Equal(slashKey, Assert.Single(PathPolicyExceptions.Parse(Document(Entry(ValidFields(slashKey, "src/Paths.cs")))).Entries).Key);
    }

    [Fact]
    public async Task SourceReader_ReusesOnlyTheExactCommitAndPathWithinItsBudget()
    {
        var reads = 0;
        var reader = new PathPolicySourceReader((_, _, _) => Task.FromResult((++reads).ToString()),
            characterLimit: "base".Length + "File.cs".Length + 1);

        Assert.Equal("1", await reader.ReadAsync("base", "File.cs", CancellationToken.None));
        Assert.Equal("2", await reader.ReadAsync("head", "File.cs", CancellationToken.None));
        Assert.Equal("3", await reader.ReadAsync("base", "file.cs", CancellationToken.None));
        Assert.Equal("4", await reader.ReadAsync("head", "File.cs", CancellationToken.None));
        Assert.Equal("1", await reader.ReadAsync("base", "File.cs", CancellationToken.None));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            reader.ReadAsync("base", "File.cs", new CancellationToken(canceled: true)));
        Assert.Equal(4, reads);
    }

    [Fact]
    public async Task SourceReader_DoesNotRetainAFailedOrInterruptedRead()
    {
        using var cancellation = new CancellationTokenSource();
        var reads = 0;
        var reader = new PathPolicySourceReader((_, _, _) =>
        {
            if (++reads == 1) throw new InvalidDataException();
            if (reads == 2) cancellation.Cancel();
            return Task.FromResult("source");
        });

        await Assert.ThrowsAsync<InvalidDataException>(() => reader.ReadAsync("head", "file.cs", CancellationToken.None));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.ReadAsync("head", "file.cs", cancellation.Token));
        Assert.Equal("source", await reader.ReadAsync("head", "file.cs", CancellationToken.None));
        Assert.Equal("source", await reader.ReadAsync("head", "file.cs", CancellationToken.None));
        Assert.Equal(3, reads);
    }

    [Fact]
    public async Task SourceReader_BatchesPinnedVersionsAndCopiesWithoutReadingTheCheckout()
    {
        await InitializeRepositoryAsync();
        Write("old.cs", "class Before {}");
        var baseline = await CommitAllAsync("baseline");
        Write("old.cs", "class After {}");
        Write("copy.cs", "class Before {}");
        var head = await CommitAllAsync("changed and copied");
        Write("old.cs", "class Dirty {}");
        var before = await RepositoryGitChanges.ReadPathPolicyTreeAsync(_root, baseline, CancellationToken.None);
        var after = await RepositoryGitChanges.ReadPathPolicyTreeAsync(_root, head, CancellationToken.None);
        var oldId = before.Files["old.cs"].ObjectId;
        var newId = after.Files["old.cs"].ObjectId;
        await GitAsync("replace", newId, oldId);
        var reader = new PathPolicySourceReader((_, _, _) => Task.FromResult("individual read"));
        await reader.PrefetchAsync(_root, [(before, "old.cs"), (after, "old.cs"), (after, "copy.cs"),
            (before, "copy.cs"), (after, "copy.cs")], CancellationToken.None);

        Assert.Equal("class Before {}", await reader.ReadAsync(baseline, "old.cs", CancellationToken.None));
        Assert.Equal("class After {}", await reader.ReadAsync(head, "old.cs", CancellationToken.None));
        Assert.Equal("class Before {}", await reader.ReadOnceAsync(head, "copy.cs", CancellationToken.None));
        Assert.Equal("individual read", await reader.ReadAsync(head, "copy.cs", CancellationToken.None));
        Assert.Equal("class After {}", await reader.ReadAsync(head, "old.cs", CancellationToken.None));
        Assert.Equal("individual read", await reader.ReadAsync(baseline, "copy.cs", CancellationToken.None));
        Assert.Equal("individual read", await reader.ReadAsync(head, "Copy.cs", CancellationToken.None));

        // Duplicate identities fit exactly once. A byte less must discard even the first object.
        var size = "class Before {}"u8.Length + "class After {}"u8.Length;
        var batch = await RepositoryGitChanges.ReadPathPolicyInputBatchAsync(
            _root, [oldId, newId, oldId], CancellationToken.None, size);
        Assert.Equal(2, batch.Count);
        Assert.Empty(await RepositoryGitChanges.ReadPathPolicyInputBatchAsync(
            _root, [oldId, newId], CancellationToken.None, size - 1));
        await Assert.ThrowsAsync<InvalidDataException>(() => RepositoryGitChanges.ReadPathPolicyInputBatchAsync(
            _root, [oldId, head], CancellationToken.None));

        // Many names can point to the same blob. Limit the request keys independently of the byte budget.
        var copies = new RepositoryTreeSnapshot(head, Enumerable.Range(0, 1025)
            .ToDictionary(i => $"copy{i}.cs", _ => after.Files["copy.cs"], StringComparer.Ordinal));
        var limited = new PathPolicySourceReader((_, _, _) => Task.FromResult("individual read"));
        await limited.PrefetchAsync(_root, copies.Files.Keys.Select(path => (copies, path)), CancellationToken.None);
        Assert.Equal("class Before {}", await limited.ReadAsync(head, "copy1023.cs", CancellationToken.None));
        Assert.Equal("individual read", await limited.ReadAsync(head, "copy1024.cs", CancellationToken.None));
    }

    [Fact]
    public async Task SourceReader_SkipsSingleInputsAndHonorsCancellationBeforeStartingGit()
    {
        var tree = new RepositoryTreeSnapshot("head", new Dictionary<string, RepositoryTreeBlob>
        {
            ["only.cs"] = new("invalid", false),
        });
        var reader = new PathPolicySourceReader((_, _, _) => Task.FromResult("individual read"));
        await reader.PrefetchAsync(_root, [(tree, "only.cs"), (tree, "only.cs")], CancellationToken.None);
        Assert.Equal("individual read", await reader.ReadAsync("head", "only.cs", CancellationToken.None));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            reader.PrefetchAsync(_root, [], new CancellationToken(canceled: true)));
        await Assert.ThrowsAsync<FormatException>(() =>
            RepositoryGitChanges.ReadPathPolicyInputBatchAsync(_root, ["invalid"], CancellationToken.None));
    }

    [Fact]
    public async Task CollectCommittedPathPolicyAsync_PinsTheCommittedRangeAndTree()
    {
        await InitializeRepositoryAsync();
        Write("src/Paths.cs", "internal static class Paths { }\n");
        var baseline = await CommitAllAsync("baseline");
        Write("src/Paths.cs", "internal static class Paths { static string Value => \"committed\"; }\n");
        var head = await CommitAllAsync("committed path-policy change");
        Write("src/Paths.cs", "internal static class Paths { static string Value => \"working tree\"; }\n");

        var range = await _changes.CollectCommittedPathPolicyAsync(_root, baseline, CancellationToken.None);
        var headSnapshot = await RepositoryGitChanges.ReadPathPolicyTreeAsync(_root, head, CancellationToken.None);
        var committedSource = await RepositoryGitChanges.ReadPathPolicyBlobAsync(_root, head, "src/Paths.cs", CancellationToken.None);
        var unchangedRange = await _changes.CollectCommittedPathPolicyAsync(_root, head, CancellationToken.None);

        Assert.Equal(head, range.HeadCommit);
        Assert.Equal(baseline, range.BaseCommit);
        Assert.Contains(range.Paths, path => path.Path == "src/Paths.cs" && path.Kind == "modified");
        Assert.Contains("\"committed\"", committedSource, StringComparison.Ordinal);
        Assert.DoesNotContain("working tree", committedSource, StringComparison.Ordinal);
        Assert.Equal(head, headSnapshot.Commit);
        Assert.Contains("src/Paths.cs", headSnapshot.Files.Keys);
        Assert.Empty(unchangedRange.Paths);
        Assert.Equal(head, unchangedRange.BaseCommit);
    }

    [Fact]
    public async Task PathPolicyUsesTheSameRawGitObjectsForRangesAndSnapshots()
    {
        await InitializeRepositoryAsync();
        Write("src/Paths.cs", "internal static class Paths { }\n");
        var baseline = await CommitAllAsync("baseline");
        Write("src/Paths.cs", "internal static class Paths { static string Value => \"committed\"; }\n");
        var head = await CommitAllAsync("committed change");
        await GitAsync("replace", head, baseline);
        var eventFile = await WriteEventAsync("pull-request.json", new
        {
            pull_request = new
            {
                @base = new { sha = baseline },
                head = new { sha = head },
            },
        });

        var local = await _changes.CollectCommittedPathPolicyAsync(_root, baseline, CancellationToken.None);
        var pullRequest = await _changes.CollectPullRequestPathPolicyAsync(_root, eventFile, CancellationToken.None);
        var source = await RepositoryGitChanges.ReadPathPolicyBlobAsync(_root, head, "src/Paths.cs", CancellationToken.None);

        Assert.Equal(baseline, local.BaseCommit);
        Assert.Equal(head, local.HeadCommit);
        Assert.Equal(local.SourceDigest, pullRequest.SourceDigest);
        Assert.Equal("src/Paths.cs", Assert.Single(local.Paths).Path);
        Assert.Contains("\"committed\"", source, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MaterializePathPolicyTreeAsync_PreservesCommittedBytesDespiteGitArchiveAttributes()
    {
        await InitializeRepositoryAsync();
        await GitAsync("config", "core.autocrlf", "true");
        Write(".gitattributes", "ignored.txt export-ignore\nsubstituted.txt export-subst\nline-endings.txt text eol=crlf\nbom.txt -text\n");
        Write("ignored.txt", "committed despite export-ignore\n");
        Write("substituted.txt", "const string Revision = \"$Format:%H$\";\n");
        Write("line-endings.txt", "first line\nsecond line\n");
        Write("bom.txt", "\uFEFFentries: []\n");
        Write("executable.sh", "#!/bin/sh\necho committed\n");
        await GitAsync("add", "--all");
        await GitAsync("update-index", "--chmod=+x", "--", "executable.sh");
        var head = await CommitAsync("path-policy source tree");
        var snapshot = await RepositoryGitChanges.ReadPathPolicyTreeAsync(_root, head, CancellationToken.None);
        var scratch = TestPathUtils.PathUnder(_root, "materialization-scratch");
        var destination = TestPathUtils.PathUnder(scratch, "head");
        Directory.CreateDirectory(scratch);

        await RepositoryGitChanges.MaterializePathPolicyTreeAsync(
            _root, snapshot, destination, scratch, CancellationToken.None);

        Assert.Contains("ignored.txt", snapshot.Files.Keys);
        Assert.Contains("substituted.txt", snapshot.Files.Keys);
        Assert.False(snapshot.Files["ignored.txt"].IsExecutable);
        Assert.True(snapshot.Files["executable.sh"].IsExecutable);
        foreach (var relativePath in new[] { "ignored.txt", "substituted.txt", "line-endings.txt", "bom.txt", "executable.sh" })
        {
            var committedBytes = await GitBytesAsync("cat-file", "blob", snapshot.Files[relativePath].ObjectId);
            var materializedPath = TestPathUtils.PathUnder(destination, relativePath.Split('/'));

            Assert.Equal(committedBytes, await File.ReadAllBytesAsync(materializedPath));
        }

        var substitutionBytes = await GitBytesAsync("cat-file", "blob", snapshot.Files["substituted.txt"].ObjectId);
        Assert.Contains("$Format:%H$", Encoding.UTF8.GetString(substitutionBytes), StringComparison.Ordinal);
        Assert.Equal(Encoding.UTF8.GetBytes("first line\nsecond line\n"),
            await GitBytesAsync("cat-file", "blob", snapshot.Files["line-endings.txt"].ObjectId));
        if (!OperatingSystem.IsWindows())
        {
            var executableMode = File.GetUnixFileMode(TestPathUtils.PathUnder(destination, "executable.sh"));
            Assert.Equal(UnixFileMode.UserExecute, executableMode & UnixFileMode.UserExecute);
        }

        var decodedBomSource = await RepositoryGitChanges.ReadPathPolicyBlobAsync(
            _root, head, "bom.txt", CancellationToken.None);
        Assert.Equal("entries: []\n", decodedBomSource);
        Assert.Equal(new UTF8Encoding(true).GetPreamble().Concat(Encoding.UTF8.GetBytes(decodedBomSource)).ToArray(),
            await GitBytesAsync("cat-file", "blob", snapshot.Files["bom.txt"].ObjectId));
    }

    [Fact]
    public async Task ReadPathPolicyBlobAsync_DecodesBothByteOrdersOfBomMarkedUnicode()
    {
        await InitializeRepositoryAsync();
        const string source = "// unicode: \u00e9\U0001f4c1\rclass Paths { }\r";
        Encoding[] encodings =
        [
            new UnicodeEncoding(bigEndian: false, byteOrderMark: true),
            new UnicodeEncoding(bigEndian: true, byteOrderMark: true),
            new UTF32Encoding(bigEndian: false, byteOrderMark: true),
            new UTF32Encoding(bigEndian: true, byteOrderMark: true),
        ];
        foreach (var encoding in encodings)
            File.WriteAllText(TestPathUtils.PathUnder(_root, encoding.WebName + ".cs"), source, encoding);
        var head = await CommitAllAsync("Unicode source blobs");

        foreach (var encoding in encodings)
            Assert.Equal(source, await RepositoryGitChanges.ReadPathPolicyBlobAsync(
                _root, head, encoding.WebName + ".cs", CancellationToken.None));
    }

    [Fact]
    public async Task ReadPathPolicyTreeAsync_RejectsNonRegularTreeEntries()
    {
        await InitializeRepositoryAsync();
        Write("tracked.txt", "regular committed file\n");
        var sourceCommit = await CommitAllAsync("regular tree");
        await GitAsync("update-index", "--add", "--cacheinfo", $"160000,{sourceCommit},nested-module");
        var head = await CommitAsync("tree with gitlink");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RepositoryGitChanges.ReadPathPolicyTreeAsync(_root, head, CancellationToken.None));

        Assert.Contains("non-regular tree input 'nested-module'", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MaterializePathPolicyTreeAsync_RejectsUnsafeSnapshotPathsBeforeCreatingDestination()
    {
        await InitializeRepositoryAsync();
        Write("tracked.txt", "regular committed file\n");
        var head = await CommitAllAsync("regular tree");
        var snapshot = await RepositoryGitChanges.ReadPathPolicyTreeAsync(_root, head, CancellationToken.None);
        var unsafeSnapshot = snapshot with
        {
            Files = new Dictionary<string, RepositoryTreeBlob>(StringComparer.Ordinal)
            {
                ["../outside.txt"] = snapshot.Files["tracked.txt"],
            },
        };
        var scratch = TestPathUtils.PathUnder(_root, "unsafe-materialization-scratch");
        var destination = TestPathUtils.PathUnder(scratch, "head");
        Directory.CreateDirectory(scratch);

        var exception = await Assert.ThrowsAsync<FormatException>(() => RepositoryGitChanges.MaterializePathPolicyTreeAsync(
            _root, unsafeSnapshot, destination, scratch, CancellationToken.None));

        Assert.Contains("safe normalized repository-relative path", exception.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(destination));
    }

    [Fact]
    public async Task MaterializePathPolicyTreeAsync_RejectsMismatchedObjectFormatsBeforeStartingGit()
    {
        var commit = new string('a', 40);
        var snapshot = new RepositoryTreeSnapshot(commit, new Dictionary<string, RepositoryTreeBlob>(StringComparer.Ordinal)
        {
            ["tracked.txt"] = new(new string('b', 64), IsExecutable: false),
        });
        var destination = TestPathUtils.PathUnder(_root, "head");

        var error = await Assert.ThrowsAsync<FormatException>(() => RepositoryGitChanges.MaterializePathPolicyTreeAsync(
            _root, snapshot, destination, _root, CancellationToken.None));

        Assert.Contains("different object format", error.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(destination));
    }

    [Fact]
    public async Task MaterializePathPolicyTreeAsync_PreservesCallerOwnedDestinationContents()
    {
        var commit = new string('a', 40);
        var snapshot = new RepositoryTreeSnapshot(commit, new Dictionary<string, RepositoryTreeBlob>(StringComparer.Ordinal));
        var scratch = TestPathUtils.PathUnder(_root, "scratch");
        var file = TestPathUtils.PathUnder(_root, "owned-file.txt");
        var directory = TestPathUtils.PathUnder(_root, "owned-directory");
        var alias = TestPathUtils.PathUnder(_root, "directory-alias");
        var sentinel = TestPathUtils.PathUnder(directory, "sentinel.txt");
        await File.WriteAllTextAsync(file, "file contents");
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(sentinel, "directory contents");

        Task Materialize(string target) => RepositoryGitChanges.MaterializePathPolicyTreeAsync(
            _root, snapshot, target, scratch, CancellationToken.None);

        var missing = await Assert.ThrowsAsync<DirectoryNotFoundException>(() => Materialize(directory));
        Assert.Contains("scratch directory does not exist", missing.Message, StringComparison.Ordinal);
        Directory.CreateDirectory(scratch);
        var occupiedFile = await Assert.ThrowsAsync<IOException>(() => Materialize(file));
        Assert.Contains("destination is a file", occupiedFile.Message, StringComparison.Ordinal);
        var occupiedDirectory = await Assert.ThrowsAsync<IOException>(() => Materialize(directory));
        Assert.Contains("destination must be empty", occupiedDirectory.Message, StringComparison.Ordinal);
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(alias, directory);
            var linkedDirectory = await Assert.ThrowsAsync<IOException>(() => Materialize(alias));
            Assert.Contains("destination cannot be a symbolic link", linkedDirectory.Message, StringComparison.Ordinal);
        }

        Assert.Equal("file contents", await File.ReadAllTextAsync(file));
        Assert.Equal("directory contents", await File.ReadAllTextAsync(sentinel));
        Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
    }

    [Fact]
    public async Task MaterializePathPolicyTreeAsync_RemovesPartialOutputWhenAnInventoryEntryIsNotABlob()
    {
        await InitializeRepositoryAsync();
        Write("tracked.txt", "regular committed file\n");
        var commit = await CommitAllAsync("regular tree");
        var valid = await RepositoryGitChanges.ReadPathPolicyTreeAsync(_root, commit, CancellationToken.None);
        var snapshot = valid with
        {
            Files = new Dictionary<string, RepositoryTreeBlob>(valid.Files, StringComparer.Ordinal)
            {
                ["non-blob.txt"] = new(commit, IsExecutable: false),
            },
        };
        var scratch = TestPathUtils.PathUnder(_root, "invalid-object-scratch");
        var destination = TestPathUtils.PathUnder(scratch, "head");
        Directory.CreateDirectory(scratch);

        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => RepositoryGitChanges.MaterializePathPolicyTreeAsync(
            _root, snapshot, destination, scratch, CancellationToken.None));

        Assert.Contains("invalid object header for 'non-blob.txt'", failure.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
    }

    [Fact]
    public async Task MaterializePathPolicyTreeAsync_StopsGitWhenAMissingObjectAbortsALargeBatch()
    {
        await InitializeRepositoryAsync();
        Write("tracked.txt", "regular committed file\n");
        var commit = await CommitAllAsync("regular tree");
        var valid = await RepositoryGitChanges.ReadPathPolicyTreeAsync(_root, commit, CancellationToken.None);
        var files = new Dictionary<string, RepositoryTreeBlob>(valid.Files, StringComparer.Ordinal);
        var missingObjectId = new string('0', 40);
        for (var index = 0; index < 40_000; index++)
            files[$"missing/object-{index}.txt"] = new(missingObjectId, IsExecutable: false);
        var snapshot = valid with { Files = files };

        var scratch = TestPathUtils.PathUnder(_root, "large-invalid-object-scratch");
        var destination = TestPathUtils.PathUnder(scratch, "head");
        Directory.CreateDirectory(scratch);

        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => RepositoryGitChanges.MaterializePathPolicyTreeAsync(
            _root, snapshot, destination, scratch, CancellationToken.None));

        Assert.Contains("invalid object header for 'missing/object-0.txt'", failure.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
    }

    [Theory]
    [InlineData("")]
    [InlineData("truncated")]
    public async Task ReadCatFileObjectsAsync_RejectsMissingOrTruncatedHeaders(string header)
    {
        var (_, blob) = await CreateCatFileBlobAsync();

        await AssertCatFileFailureAsync<EndOfStreamException>(
            Encoding.ASCII.GetBytes(header), blob, "ended before its header");
    }

    [Fact]
    public async Task ReadCatFileObjectsAsync_RejectsNonAsciiHeaders()
    {
        var (_, blob) = await CreateCatFileBlobAsync();

        await AssertCatFileFailureAsync<InvalidDataException>(
            Encoding.UTF8.GetBytes("é\n"), blob, "not printable ASCII");
    }

    [Fact]
    public async Task ReadCatFileObjectsAsync_RejectsOverlongHeaders()
    {
        var (_, blob) = await CreateCatFileBlobAsync();

        await AssertCatFileFailureAsync<InvalidDataException>(
            Encoding.ASCII.GetBytes(new string('a', 256)), blob, "exceeded its size limit");
    }

    [Fact]
    public async Task ReadCatFileObjectsAsync_RejectsOversizedDeclaredOutputBeforeReadingTheBody()
    {
        var (_, blob) = await CreateCatFileBlobAsync();
        var declaredLength = 512L * 1024 * 1024 + 1;
        var header = Encoding.ASCII.GetBytes(FormattableString.Invariant(
            $"{blob.ObjectId} blob {declaredLength}\n"));
        using var output = new MemoryStream(header, writable: false);
        var staging = Directory.CreateDirectory(TestPathUtils.PathUnder(_root, "cat-file-oversized")).FullName;

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RepositoryGitChanges.ReadCatFileObjectsAsync(output, [blob], staging, CancellationToken.None));

        Assert.Contains("exceeded its size limit", failure.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(staging));
    }

    [Fact]
    public async Task ReadCatFileObjectsAsync_RejectsNegativeBlobLength()
    {
        var (_, blob) = await CreateCatFileBlobAsync();

        await AssertCatFileFailureAsync<InvalidDataException>(
            Encoding.ASCII.GetBytes($"{blob.ObjectId} blob -1\n"), blob, "invalid object header");
    }

    [Fact]
    public async Task ReadCatFileObjectsAsync_RejectsEarlyBodyEof()
    {
        var (content, blob) = await CreateCatFileBlobAsync();

        await AssertCatFileFailureAsync<EndOfStreamException>(
            CatFileResponse(blob, content.Length, content[..^1], includeTerminator: false),
            blob, "data ended early");
    }

    [Fact]
    public async Task ReadCatFileObjectsAsync_RejectsBlobHashMismatch()
    {
        var (content, blob) = await CreateCatFileBlobAsync();
        var mismatchedContent = content.ToArray();
        mismatchedContent[0] ^= 0xff;

        await AssertCatFileFailureAsync<InvalidDataException>(
            CatFileResponse(blob, content.Length, mismatchedContent),
            blob, "do not match the pinned blob identity");
    }

    [Fact]
    public async Task ReadCatFileObjectsAsync_RejectsMissingFinalNewlineAfterAValidBlob()
    {
        var (content, blob) = await CreateCatFileBlobAsync();

        await AssertCatFileFailureAsync<InvalidDataException>(
            CatFileResponse(blob, content.Length, content, includeTerminator: false),
            blob, "response is truncated");
    }

    [Fact]
    public async Task ReadCatFileObjectsAsync_WritesTheVerifiedBlobWithoutReplacingAnExistingFile()
    {
        var (content, blob) = await CreateCatFileBlobAsync();
        blob = blob with { Path = "src/nested/Input.cs" };
        var staging = TestPathUtils.PathUnder(_root, "verified");
        using var response = new MemoryStream(CatFileResponse(blob, content.Length, content), writable: false);

        await RepositoryGitChanges.ReadCatFileObjectsAsync(response, [blob], staging, CancellationToken.None);

        Assert.Equal(response.Length, response.Position);
        var output = TestPathUtils.PathUnder(staging, blob.Path);
        Assert.Equal(content, await File.ReadAllBytesAsync(output));
        await File.WriteAllTextAsync(output, "existing");
        response.Position = 0;
        await Assert.ThrowsAnyAsync<IOException>(() =>
            RepositoryGitChanges.ReadCatFileObjectsAsync(response, [blob], staging, CancellationToken.None));
        Assert.Equal("existing", await File.ReadAllTextAsync(output));
    }

    [Fact]
    public async Task ReadCatFileObjectsAsync_PropagatesCallerCancellation()
    {
        var (content, blob) = await CreateCatFileBlobAsync();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        using var response = new MemoryStream(
            CatFileResponse(blob, content.Length, content), writable: false);
        var staging = Directory.CreateDirectory(TestPathUtils.PathUnder(_root, "cat-file-canceled")).FullName;

        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            RepositoryGitChanges.ReadCatFileObjectsAsync(response, [blob], staging, cancellation.Token));

        Assert.Equal(cancellation.Token, failure.CancellationToken);
    }

    [Fact]
    public async Task MaterializePathPolicyTreeAsync_ReplacesAnEmptyDestinationWithAnEmptyTree()
    {
        await InitializeRepositoryAsync();
        await GitAsync("commit", "--allow-empty", "--quiet", "-m", "empty tree");
        var commit = await GitAsync("rev-parse", "HEAD");
        var snapshot = await RepositoryGitChanges.ReadPathPolicyTreeAsync(_root, commit, CancellationToken.None);
        var scratch = TestPathUtils.PathUnder(_root, "empty-tree");
        var destination = Directory.CreateDirectory(TestPathUtils.PathUnder(scratch, "head")).FullName;

        await RepositoryGitChanges.MaterializePathPolicyTreeAsync(_root, snapshot, destination, scratch,
            CancellationToken.None);

        Assert.Empty(snapshot.Files);
        Assert.Empty(Directory.EnumerateFileSystemEntries(destination));
        Assert.Single(Directory.EnumerateFileSystemEntries(scratch));
    }

    [Fact]
    public async Task MaterializePathPolicyTreeAsync_VerifiesSha256RepositoryBlobs()
    {
        await InitializeRepositoryAsync("sha256");
        var source = Encoding.UTF8.GetBytes("SHA-256 committed source\n");
        WriteBytes("tracked.txt", source);
        var commit = await CommitAllAsync("sha256 tree");
        var snapshot = await RepositoryGitChanges.ReadPathPolicyTreeAsync(_root, commit, CancellationToken.None);
        var scratch = Directory.CreateDirectory(TestPathUtils.PathUnder(_root, "sha256-tree")).FullName;
        var destination = TestPathUtils.PathUnder(scratch, "head");

        await RepositoryGitChanges.MaterializePathPolicyTreeAsync(_root, snapshot, destination, scratch,
            CancellationToken.None);

        Assert.Equal(64, snapshot.Files["tracked.txt"].ObjectId.Length);
        Assert.Equal(source, await File.ReadAllBytesAsync(TestPathUtils.PathUnder(destination, "tracked.txt")));
    }

    [Fact]
    public async Task CollectCommittedPathPolicyAsync_RejectsCrissCrossMergeBases()
    {
        await InitializeRepositoryAsync();
        Write("tracked.txt", "original source\n");
        var original = await CommitAllAsync("original");
        var tree = await GitAsync("rev-parse", "HEAD^{tree}");
        var left = await GitAsync("commit-tree", tree, "-p", original, "-m", "left parent");
        var right = await GitAsync("commit-tree", tree, "-p", original, "-m", "right parent");
        var head = await GitAsync("commit-tree", tree, "-p", left, "-p", right, "-m", "head merge");
        var target = await GitAsync("commit-tree", tree, "-p", right, "-p", left, "-m", "base merge");
        await GitAsync("checkout", "--quiet", "--detach", head);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _changes.CollectCommittedPathPolicyAsync(_root, target, CancellationToken.None));

        Assert.Contains("requires exactly one merge base", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CollectPullRequestPathPolicyAsync_AllowsAnEmptyRangeWhileGeneralCollectorRejectsIt()
    {
        await InitializeRepositoryAsync();
        Write("tracked.txt", "committed source\n");
        var head = await CommitAllAsync("baseline");
        var eventFile = await WriteEventAsync("pull-request.json", new
        {
            pull_request = new
            {
                @base = new { sha = head },
                head = new { sha = head },
            },
        });

        var changes = await _changes.CollectPullRequestPathPolicyAsync(_root, eventFile, CancellationToken.None);
        var generalFailure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _changes.CollectEventAsync(_root, eventFile, "pull_request", head, CancellationToken.None));

        Assert.Equal(head, changes.HeadCommit);
        Assert.Equal(head, changes.BaseCommit);
        Assert.Empty(changes.Paths);
        Assert.Contains("empty changed-path inventory", generalFailure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CollectPullRequestPathPolicyAsync_RejectsMissingAndNonCommitTargets()
    {
        await InitializeRepositoryAsync();
        Write("tracked.txt", "baseline\n");
        var head = await CommitAllAsync("baseline");
        var tree = await GitAsync("rev-parse", "HEAD^{tree}");
        foreach (var target in new[] { tree, new string('0', head.Length) })
        {
            var eventFile = await WriteEventAsync("pull-request.json", new
            {
                pull_request = new { @base = new { sha = target }, head = new { sha = head } },
            });
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                _changes.CollectPullRequestPathPolicyAsync(_root, eventFile, CancellationToken.None));
            Assert.Contains("Git command failed", failure.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task CollectPullRequestPathPolicyAsync_RequiresTheEventHeadToMatchTheCheckout()
    {
        await InitializeRepositoryAsync();
        Write("tracked.txt", "base source\n");
        var eventHead = await CommitAllAsync("event head");
        Write("tracked.txt", "checked-out source\n");
        await CommitAllAsync("checked-out head");
        var eventFile = await WriteEventAsync("pull-request.json", new
        {
            pull_request = new
            {
                @base = new { sha = eventHead },
                head = new { sha = eventHead },
            },
        });

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _changes.CollectPullRequestPathPolicyAsync(_root, eventFile, CancellationToken.None));

        Assert.Equal("Checked-out HEAD does not match the workflow event head.", failure.Message);
    }

    [Fact]
    public async Task PathPolicyVerifier_RejectsPullRequestExceptionWithMismatchedDeclaredPath()
    {
        await InitializeRepositoryAsync();
        const string sourceText = "internal static class Paths { internal static string Build(string root, string child) => System.IO.Path.Combine(root, child); }\n";
        Write("src/Paths.cs", sourceText);
        var source = CSharpSyntaxTree.ParseText(sourceText).GetRoot()
            .DescendantNodes().OfType<InvocationExpressionSyntax>().Single();
        var sourceKey = PathPolicyExceptions.Key("DynamicUnderBasePath", "src/Paths.cs", source);
        var baseCommit = await CommitAllAsync("base source");
        Write(PathPolicyExceptions.RepositoryPath, Document(Entry(ValidFields(sourceKey, "src/Missing.cs"))));
        var head = await CommitAllAsync("allowlist declares a missing source");
        var eventFile = await WriteEventAsync("pull-request.json", new
        {
            pull_request = new
            {
                @base = new { sha = baseCommit },
                head = new { sha = head },
            },
        });

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => PathPolicyVerifier.RunAsync(
            new PathPolicyRequest(_root, EventFile: eventFile, EventName: "pull_request", Dotnet: Environment.ProcessPath!), CancellationToken.None));

        Assert.Contains("missing C# source 'src/Missing.cs'", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PathPolicyVerifier_RejectsAnExceptionKeySharedByIdenticalOccurrences()
    {
        await InitializeRepositoryAsync();
        Write("src/Paths.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
              </PropertyGroup>
            </Project>
            """);
        Write("src/Paths.cs", "internal static class Paths { internal static string Build(string root, string child) => root; }\n");
        Write(PathPolicyExceptions.RepositoryPath, "entries: []\n");
        var baseCommit = await CommitAllAsync("base path-policy project");

        const string sourceText = """
            using System.IO;

            internal static class Paths
            {
                internal static string Build(string root, string child) =>
                    Path.Combine(root, child) + Path.Combine(root, child);
            }
            """;
        var invocations = CSharpSyntaxTree.ParseText(sourceText).GetRoot()
            .DescendantNodes().OfType<InvocationExpressionSyntax>().ToArray();
        Assert.Equal(2, invocations.Length);
        var key = PathPolicyExceptions.Key(PathPolicyExceptions.CompatibilityCategory, "src/Paths.cs", invocations[0]);
        Assert.Equal(key, PathPolicyExceptions.Key(PathPolicyExceptions.CompatibilityCategory, "src/Paths.cs", invocations[1]));
        Write("src/Paths.cs", sourceText);
        Write(PathPolicyExceptions.RepositoryPath, Document(
            Entry(ValidFields(key, "src/Paths.cs"))));
        var head = await CommitAllAsync("duplicate an exception identity");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => PathPolicyVerifier.RunAsync(
            new PathPolicyRequest(_root, Base: baseCommit, Dotnet: TestDotnetHost.ResolveExisting()), CancellationToken.None));

        Assert.NotEqual(baseCommit, head);
        Assert.Contains($"exception '{key}' is ambiguous", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CollectEventAsync_RejectsMissingEventFilesAndRequiredCommitFields()
    {
        await InitializeRepositoryAsync();
        Write("tracked.txt", "committed source\n");
        var head = await CommitAllAsync("baseline");
        var missingEvent = TestPathUtils.PathUnder(_root, "missing-event.json");

        var missingFile = await Assert.ThrowsAsync<InvalidDataException>(() =>
            _changes.CollectEventAsync(_root, missingEvent, "push", head, CancellationToken.None));
        Assert.Contains("Candidate JSON is missing", missingFile.Message, StringComparison.Ordinal);

        var emptyEvent = await WriteEventAsync("empty-event.json", new { });
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            _changes.CollectEventAsync(_root, emptyEvent, "push", head, CancellationToken.None));
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            _changes.CollectEventAsync(_root, emptyEvent, "workflow_dispatch", null, CancellationToken.None));

        var missingPullRequestHead = await WriteEventAsync("missing-head.json", new
        {
            pull_request = new
            {
                @base = new { sha = head },
                head = new { },
            },
        });
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            _changes.CollectEventAsync(_root, missingPullRequestHead, "pull_request", head, CancellationToken.None));
    }

    public void Dispose() => NativeEvidenceTestDirectory.Delete(_root);

    private async Task InitializeRepositoryAsync(string objectFormat = "sha1")
    {
        await GitAsync("init", "--quiet", "--object-format=" + objectFormat);
        await GitAsync("config", "user.name", "Path policy infrastructure tests");
        await GitAsync("config", "user.email", "path-policy-infrastructure@example.invalid");
        await GitAsync("config", "commit.gpgsign", "false");
    }

    private async Task<(byte[] Content, RepositoryGitChanges.PathPolicyBlob Blob)> CreateCatFileBlobAsync()
    {
        await InitializeRepositoryAsync();
        var content = Encoding.UTF8.GetBytes("fixture cat-file object\n");
        WriteBytes("tracked.txt", content);
        var objectId = await GitAsync("hash-object", "-w", "tracked.txt");
        return (content, new("tracked.txt", objectId, IsExecutable: false));
    }

    private async Task AssertCatFileFailureAsync<TException>(byte[] response,
        RepositoryGitChanges.PathPolicyBlob blob, string expectedMessage)
        where TException : Exception
    {
        using var output = new MemoryStream(response, writable: false);
        var staging = Directory.CreateDirectory(TestPathUtils.PathUnder(
            _root, "cat-file-failure-" + Guid.NewGuid().ToString("N"))).FullName;

        var failure = await Assert.ThrowsAsync<TException>(() =>
            RepositoryGitChanges.ReadCatFileObjectsAsync(output, [blob], staging, CancellationToken.None));

        Assert.Contains(expectedMessage, failure.Message, StringComparison.Ordinal);
    }

    private static byte[] CatFileResponse(RepositoryGitChanges.PathPolicyBlob blob, long declaredLength,
        byte[] content, bool includeTerminator = true)
    {
        var header = Encoding.ASCII.GetBytes(FormattableString.Invariant(
            $"{blob.ObjectId} blob {declaredLength}\n"));
        var response = new byte[header.Length + content.Length + (includeTerminator ? 1 : 0)];
        header.CopyTo(response, 0);
        content.CopyTo(response, header.Length);
        if (includeTerminator) response[^1] = (byte)'\n';
        return response;
    }

    private async Task<string> CommitAllAsync(string message)
    {
        await GitAsync("add", "--all");
        return await CommitAsync(message);
    }

    private async Task<string> CommitAsync(string message)
    {
        await GitAsync("commit", "--quiet", "-m", message);
        return await GitAsync("rev-parse", "HEAD");
    }

    private void Write(string relativePath, string content) =>
        WriteBytes(relativePath, Encoding.UTF8.GetBytes(content));

    private void WriteBytes(string relativePath, byte[] content)
    {
        var path = TestPathUtils.PathUnder(_root, relativePath.Split('/'));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
    }

    private async Task<string> WriteEventAsync(string fileName, object payload)
    {
        var path = TestPathUtils.PathUnder(_root, fileName);
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(payload));
        return path;
    }

    private async Task<string> GitAsync(params string[] arguments)
    {
        var result = await RunGitAsync(arguments);
        AssertGitSucceeded(result, arguments);
        return Encoding.UTF8.GetString(result.StandardOutput).Trim();
    }

    private async Task<byte[]> GitBytesAsync(params string[] arguments)
    {
        var result = await RunGitAsync(arguments);
        AssertGitSucceeded(result, arguments);
        return result.StandardOutput;
    }

    private async Task<(int ExitCode, byte[] StandardOutput, byte[] StandardError)> RunGitAsync(params string[] arguments)
    {
        using var standardOutput = new MemoryStream();
        using var standardError = new MemoryStream();
        var result = await Cli.Wrap("git")
            .WithWorkingDirectory(_root)
            .WithArguments(arguments)
            .WithValidation(CommandResultValidation.None)
            .WithStandardOutputPipe(PipeTarget.ToStream(standardOutput))
            .WithStandardErrorPipe(PipeTarget.ToStream(standardError))
            .ExecuteAsync();
        return (result.ExitCode, standardOutput.ToArray(), standardError.ToArray());
    }

    private static void AssertGitSucceeded(
        (int ExitCode, byte[] StandardOutput, byte[] StandardError) result,
        IReadOnlyList<string> arguments)
    {
        Assert.True(result.ExitCode == 0,
            $"git {string.Join(' ', arguments)} failed with {result.ExitCode}. " +
            $"stdout: {Encoding.UTF8.GetString(result.StandardOutput)} " +
            $"stderr: {Encoding.UTF8.GetString(result.StandardError)}");
    }

    private static string Document(params string[] entries) => "entries:\n" + string.Concat(entries);

    private static string Entry(string[] fields) => "  - " + string.Join("\n    ", fields) + "\n";

    private static string[] ValidFields(string key, string path) =>
    [
        "key: " + key,
        "category: DynamicUnderBasePath",
        "path: " + path,
        "reason: a documented compatibility exception",
    ];
}
