using System.Globalization;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Xml.Linq;
using ForgeTrust.AppSurface.Evidence.Coverage;
using ForgeTrust.AppSurface.Testing;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;

namespace ForgeTrust.AppSurface.Cli.Tests;

public sealed class CoverageFanInAsyncMethodMetadataTests
{
    private static readonly IReadOnlyList<MetadataReference> PlatformReferences =
        ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")
            ?? throw new InvalidOperationException("Trusted platform assemblies are unavailable."))
        .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
        .Select(static path => MetadataReference.CreateFromFile(path))
        .ToArray();

    [Fact]
    public void Read_CompiledAsyncFixture_UsesBoundMetadataAndOmitsAmbiguousOverloads()
    {
        const string source = """
            using System.Threading.Tasks;
            namespace Fixture;
            public sealed class Sample
            {
                public async Task<int> IncludedAsync(int value)
                {
                    if (value > 0)
                    {
                        await Task.Yield();
                        return value;
                    }
                    return 0;
                }

                public async Task<int> AmbiguousAsync() => await Task.FromResult(1);
                public async Task<int> AmbiguousAsync(int value) => await Task.FromResult(value);
            }
            """;
        using var temporaryDirectory = TestDirectory.Create();
        var sourceRoot = TestPathUtils.PathUnder(temporaryDirectory.Path, "repo");
        var documentPath = TestPathUtils.PathUnder(sourceRoot, "src", "CoverageFixture.cs");
        var fixture = Compile("CoverageFixture", source, documentPath);

        var method = Assert.Single(CoverageAsyncMethodMetadata.Read(fixture.Assembly, fixture.Pdb, sourceRoot));
        Assert.Equal("CoverageFixture", method.Assembly);
        Assert.Equal("Fixture.Sample", method.SourceType);
        Assert.Equal("IncludedAsync", method.SourceMethod);
        Assert.Contains("Fixture.Sample/", method.StateMachineType, StringComparison.Ordinal);
        Assert.Equal("src/CoverageFixture.cs", method.File);
        Assert.Contains(7, method.Lines);
        Assert.Contains(9, method.Lines);
        Assert.StartsWith("sha256:", method.Fingerprint, StringComparison.Ordinal);
        Assert.Equal(71, method.Fingerprint.Length);

        var mapped = Compile("CoverageFixture", source, "/_/src/CoverageFixture.cs");
        var mappedMethod = Assert.Single(CoverageAsyncMethodMetadata.Read(mapped.Assembly, mapped.Pdb, sourceRoot));
        Assert.Equal(method.File, mappedMethod.File);
        Assert.Equal(method.Fingerprint, mappedMethod.Fingerprint);

        var checksumVariant = Compile("CoverageFixture", source + "// checksum variant\n", documentPath);
        var checksumVariantMethod = Assert.Single(CoverageAsyncMethodMetadata.Read(
            checksumVariant.Assembly, checksumVariant.Pdb, sourceRoot));
        Assert.NotEqual(method.Fingerprint, checksumVariantMethod.Fingerprint);

        var other = Compile("DifferentAssembly", "namespace Other; public sealed class TypeName { public void Run() { } }",
            documentPath);
        Assert.Throws<InvalidDataException>(() => CoverageAsyncMethodMetadata.Read(fixture.Assembly, other.Pdb, sourceRoot));
        Assert.Empty(CoverageAsyncMethodMetadata.Read(other.Assembly, other.Pdb, sourceRoot));
        Assert.Throws<InvalidDataException>(() => CoverageAsyncMethodMetadata.Read([1, 2, 3], fixture.Pdb, sourceRoot));
        Assert.Throws<InvalidDataException>(() => CoverageAsyncMethodMetadata.Read(fixture.Assembly, [1, 2, 3], sourceRoot));
        var tampered = (byte[])fixture.Pdb.Clone();
        tampered[^1] ^= 1;
        var error = Assert.Throws<InvalidDataException>(() => CoverageAsyncMethodMetadata.Read(fixture.Assembly, tampered, sourceRoot));
        Assert.Equal("Portable PDB does not match its assembly.", error.Message);

        Assert.Empty(CoverageAsyncMethodMetadata.Read(fixture.Assembly, fixture.Pdb,
            TestPathUtils.PathUnder(temporaryDirectory.Path, "elsewhere")));
        Assert.Throws<InvalidDataException>(() => CoverageAsyncMethodMetadata.Read(mapped.Assembly, mapped.Pdb, "relative"));

        var relative = Compile("CoverageFixture", source, "src/CoverageFixture.cs");
        Assert.Empty(CoverageAsyncMethodMetadata.Read(relative.Assembly, relative.Pdb, sourceRoot));
    }

    [Fact]
    public void Read_RejectsNetModulesAndDocumentsWithoutSupportedChecksums()
    {
        const string source = """
            using System.Threading.Tasks;
            public sealed class Fixture
            {
                public async Task<int> RunAsync()
                {
                    await Task.Yield();
                    return 1;
                }
            }
            """;
        using var directory = TestDirectory.Create();
        var documentPath = TestPathUtils.PathUnder(directory.Path, "Fixture.cs");
        var netModule = CompileWithOptions("CoverageNetModule", source, documentPath, outputKind: OutputKind.NetModule);
        var error = Assert.Throws<InvalidDataException>(() => CoverageAsyncMethodMetadata.Read(
            netModule.Assembly, netModule.Pdb, directory.Path));
        Assert.Equal("Compiler symbol input is not an assembly.", error.Message);

        var sha1Document = CompileWithOptions("CoverageSha1Document", source, documentPath,
            checksumAlgorithm: SourceHashAlgorithm.Sha1);
        Assert.Empty(CoverageAsyncMethodMetadata.Read(sha1Document.Assembly, sha1Document.Pdb, directory.Path));
    }

    [Fact]
    public void Read_RejectsSequencePointsThatCrossDocumentsOrResolveOnlyToTheRoot()
    {
        const string source = """
            using System.Threading.Tasks;
            public sealed class Fixture
            {
                public async Task<int> RunAsync()
                {
                    await Task.Yield();
            #line 1 "/repo/Alternate.cs"
                    var value = 1;
            #line default
                    return value;
                }
            }
            """;
        var multiDocument = Compile("CoverageMultiDocument", source, "/repo/Fixture.cs");
        Assert.Empty(CoverageAsyncMethodMetadata.Read(multiDocument.Assembly, multiDocument.Pdb, "/repo"));

        const string rootDocumentSource = """
            using System.Threading.Tasks;
            public sealed class Fixture
            {
                public async Task<int> RunAsync()
                {
                    await Task.Yield();
                    return 1;
                }
            }
            """;
        var rootDocument = Compile("CoverageRootDocument", rootDocumentSource, "/");
        Assert.Empty(CoverageAsyncMethodMetadata.Read(rootDocument.Assembly, rootDocument.Pdb, "/"));
    }

    [Fact]
    public void Read_EncodesGenericAsyncOperandsFromCompilerMetadata()
    {
        const string source = """
            using System.Collections.Generic;
            using System.Threading.Tasks;
            namespace Fixture;
            public sealed class Sample
            {
                private readonly int seed = 1;

                public async Task<string> RunAsync(int value)
                {
                    await Task.Yield();
                    var values = new List<int> { value, seed };
                    var typeName = typeof(List<int>).Name;
                    return typeName + Describe<int>(values.Count) + "!";
                }

                private static string Describe<T>(T value) => value.ToString() ?? "empty";
            }
            """;
        using var directory = TestDirectory.Create();
        var documentPath = TestPathUtils.PathUnder(directory.Path, "Fixture.cs");
        var fixture = Compile("CoverageGenericOperands", source, documentPath);

        var method = Assert.Single(CoverageAsyncMethodMetadata.Read(fixture.Assembly, fixture.Pdb, directory.Path));

        Assert.Equal("Fixture.Sample", method.SourceType);
        Assert.Equal("RunAsync", method.SourceMethod);
        Assert.StartsWith("sha256:", method.Fingerprint, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/repo", "/repo/src/Fixture.cs", "src/Fixture.cs")]
    [InlineData(@"C:\repo", @"C:\repo\src\Fixture.cs", "src/Fixture.cs")]
    [InlineData(@"\\server\share\repo", @"\\server\share\repo\src\Fixture.cs", "src/Fixture.cs")]
    public void Repository_source_pathsNormalizePortablePosixDriveAndUncRoots(string root, string path, string expected)
    {
        Assert.Equal(expected, CoverageSourcePath.GetRepositoryRelativePath(path, root));
    }

    [Fact]
    public void Repository_source_pathsRejectRelativeRootsAndParentSegments()
    {
        Assert.Throws<InvalidDataException>(() => CoverageSourcePath.ParseRoot("relative"));
        Assert.Throws<InvalidDataException>(() => CoverageSourcePath.ParseRoot("/repo").NormalizeFilename("src/../outside.cs"));
    }

    [Fact]
    public void Read_PreservesAsyncFingerprintAcrossNumericCultures()
    {
        const string source = """
            using System;
            using System.Threading.Tasks;
            public class Fixture
            {
                public async Task<int> RunAsync()
                {
                    try { await Task.Yield(); return 1; }
                    catch (InvalidOperationException) { return 0; }
                }
            }
            """;
        using var directory = TestDirectory.Create();
        var sourcePath = TestPathUtils.PathUnder(directory.Path, "CoverageFixture.cs");
        var fixture = Compile("CoverageFixture", source, sourcePath);
        var priorCulture = CultureInfo.CurrentCulture;
        var alternateCulture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        alternateCulture.NumberFormat.NegativeSign = "~";

        try
        {
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            var invariant = Assert.Single(CoverageAsyncMethodMetadata.Read(fixture.Assembly, fixture.Pdb, directory.Path));

            CultureInfo.CurrentCulture = alternateCulture;
            var localized = Assert.Single(CoverageAsyncMethodMetadata.Read(fixture.Assembly, fixture.Pdb, directory.Path));

            Assert.Equal(invariant.Fingerprint, localized.Fingerprint);
        }
        finally
        {
            CultureInfo.CurrentCulture = priorCulture;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Read_DistinguishesResolvedIdentityWhenModuleLocalTokensMatch(bool catchType)
    {
        // protects: async pairing metadata. fails_when: module-local operand numbers stand in for resolved symbols.
        // no_claim: coverage of either compiled fixture or equivalence of the referenced assembly's implementation.
        var source = catchType
            ? """
                using System;
                using System.Threading.Tasks;
                #if FIRST_TARGET
                using Target = System.FormatException;
                #else
                using Target = System.InvalidOperationException;
                #endif
                public class Fixture
                {
                    public async Task<int> RunAsync()
                    {
                        try { await Task.Yield(); return 1; }
                        catch (Target) { return 0; }
                    }
                }
                """
            : """
                using System.Threading.Tasks;
                #if FIRST_TARGET
                using Target = System.Math;
                #else
                using Target = System.MathF;
                #endif
                public class Fixture
                {
                    public async Task<float> RunAsync(float input)
                    {
                        await Task.Yield();
                        return Target.Abs(input);
                    }
                }
                """;
        const string sourceRoot = "/fixture";
        const string document = "/_/CoverageFixture.cs";
        var first = Compile("CoverageFixture", source, document, "FIRST_TARGET");
        var second = Compile("CoverageFixture", source, document);
        var firstBody = MoveNext(first);
        var secondBody = MoveNext(second);
        Assert.Equal(firstBody.Il, secondBody.Il);
        Assert.Equal(firstBody.CatchTokens, secondBody.CatchTokens);
        var firstMethod = Assert.Single(CoverageAsyncMethodMetadata.Read(first.Assembly, first.Pdb, sourceRoot));
        var secondMethod = Assert.Single(CoverageAsyncMethodMetadata.Read(second.Assembly, second.Pdb, sourceRoot));
        Assert.Equal(firstMethod.File, secondMethod.File);
        Assert.Equal(firstMethod.Lines, secondMethod.Lines);
        Assert.NotEqual(firstMethod.Fingerprint, secondMethod.Fingerprint);

        var primary = Observation(firstMethod, generated: false, hits: 1);
        var native = Observation(secondMethod, generated: true, hits: 0);
        CoverageFanInCompositionInput[] inputs = [new(primary, sourceRoot, [firstMethod]), new(native, sourceRoot, [secondMethod])];
        var composed = CoverageFanInComposer.Compose(CoverageAsyncPairing.Project(inputs));
        var primaryPaths = CoverageFanInComposer.NormalizePaths(new XDocument(primary), sourceRoot);
        CoverageFanInIndependentVerifier.VerifyComposition(inputs, composed, primaryPaths);

        var projectedWithIncorrectWitness = CoverageAsyncPairing.Project([inputs[0], inputs[1] with { CompilerMethods = [firstMethod] }]);
        var incorrectlyPromoted = CoverageFanInComposer.Compose(projectedWithIncorrectWitness);
        Assert.Throws<InvalidDataException>(() => CoverageFanInIndependentVerifier.VerifyComposition(
            inputs, incorrectlyPromoted, primaryPaths));
    }

    private static XDocument Observation(CoverageAsyncMethod method, bool generated, int hits)
    {
        var line = new XElement("line", new XAttribute("number", method.Lines[0]),
            new XAttribute("hits", hits), new XAttribute("branch", "false"));
        var @class = new XElement("class", new XAttribute("name", generated ? method.StateMachineType : method.SourceType),
            new XAttribute("filename", method.File), new XElement("lines", line),
            new XElement("methods", new XElement("method",
                new XAttribute("name", generated ? "MoveNext" : method.SourceMethod), new XAttribute("signature", "()"),
                new XElement("lines", new XElement(line)))));
        return new XDocument(new XElement("coverage", new XAttribute("lines-valid", 1),
            new XAttribute("lines-covered", hits), new XAttribute("branches-valid", 0), new XAttribute("branches-covered", 0),
            new XElement("packages", new XElement("package", new XAttribute("name", method.Assembly),
                new XElement("classes", @class)))));
    }

    private static (byte[] Il, int[] CatchTokens) MoveNext(CompiledFixture fixture)
    {
        using var pe = new PEReader(new MemoryStream(fixture.Assembly, writable: false));
        var metadata = pe.GetMetadataReader();
        var definition = Assert.Single(metadata.MethodDefinitions.Select(metadata.GetMethodDefinition),
            method => metadata.GetString(method.Name) == "MoveNext");
        var body = pe.GetMethodBody(definition.RelativeVirtualAddress);
        return (body.GetILBytes()!, body.ExceptionRegions.Select(region => MetadataTokens.GetToken(region.CatchType)).ToArray());
    }

    internal static CompiledFixture Compile(string assemblyName, string source, string documentPath, params string[] symbols) =>
        CompileWithOptions(assemblyName, source, documentPath, symbols: symbols);

    private static CompiledFixture CompileWithOptions(string assemblyName, string source, string documentPath,
        OutputKind outputKind = OutputKind.DynamicallyLinkedLibrary,
        SourceHashAlgorithm checksumAlgorithm = SourceHashAlgorithm.Sha256,
        params string[] symbols)
    {
        var sourceText = SourceText.From(source, Encoding.UTF8, checksumAlgorithm);
        var tree = CSharpSyntaxTree.ParseText(sourceText, CSharpParseOptions.Default.WithPreprocessorSymbols(symbols), path: documentPath);
        var compilation = CSharpCompilation.Create(assemblyName, [tree], PlatformReferences,
            new CSharpCompilationOptions(outputKind,
                optimizationLevel: OptimizationLevel.Release, deterministic: true));
        using var assembly = new MemoryStream();
        using var pdb = new MemoryStream();
        var result = compilation.Emit(assembly, pdb,
            options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb));
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
        return new CompiledFixture(assembly.ToArray(), pdb.ToArray());
    }

    internal sealed record CompiledFixture(byte[] Assembly, byte[] Pdb);
}
