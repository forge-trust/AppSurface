using System.Text.Json;
using ForgeTrust.AppSurface.Coverage;
using ForgeTrust.AppSurface.Evidence.Coverage;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Cli.Tests;

public sealed class CoverageFanInCompilerSymbolsTests
{
    [Theory]
    [InlineData("capture", true, true)]
    [InlineData("collect", true, true)]
    [InlineData("capture", false, false)]
    [InlineData("verify", true, false)]
    public void Compiler_symbols_are_admitted_only_at_the_observation_boundary(string operation, bool useAsyncProfile,
        bool accepted)
    {
        using var temp = TestDirectory.Create();
        var assembly = TestPathUtils.PathUnder(temp.Path, "Example.dll");
        var request = new CoverageFanInEngineRequest(Policy(useAsyncProfile), temp.Path)
        {
            CompilerSymbolAssemblies = [assembly]
        };

        if (accepted)
            CoverageFanInCompilerSymbols.ValidateRequest(operation, request);
        else
            Assert.Throws<ArgumentException>(() => CoverageFanInCompilerSymbols.ValidateRequest(operation, request));
    }

    [Fact]
    public void Primary_and_import_must_use_their_declared_compiler_evidence()
    {
        using var temp = TestDirectory.Create();
        var request = new CoverageFanInEngineRequest(Policy(useAsyncProfile: true), temp.Path);
        Assert.Throws<ArgumentException>(() => CoverageFanInCompilerSymbols.ValidateRequest("capture", request));
        Assert.Throws<ArgumentException>(() => CoverageFanInCompilerSymbols.ValidateRequest("collect", request));
        CoverageFanInCompilerSymbols.ValidateRequest("collect", request with { ProducerId = "supplement" });
        Assert.Throws<ArgumentException>(() => CoverageFanInCompilerSymbols.ValidateRequest("capture",
            request with { CompilerSymbolAssemblies = [] }));
        Assert.Throws<ArgumentException>(() => CoverageFanInCompilerSymbols.ValidateRequest("capture",
            request with { CompilerSymbolAssemblies = ["relative.dll"] }));
        var assembly = TestPathUtils.PathUnder(temp.Path, "Example.dll");
        Assert.Throws<ArgumentException>(() => CoverageFanInCompilerSymbols.ValidateRequest("capture",
            request with { CompilerSymbolAssemblies = [assembly, assembly] }));
        // Keep the dot segment in the request so the engine has to normalize it.
        var normalizedDuplicate = Path.Join(Path.GetDirectoryName(assembly), ".", Path.GetFileName(assembly));
        var duplicateError = Assert.Throws<ArgumentException>(() => CoverageFanInCompilerSymbols.ValidateRequest("capture",
            request with { CompilerSymbolAssemblies = [assembly, normalizedDuplicate] }));
        Assert.Equal("Compiler symbol assembly paths must be unique.", duplicateError.Message);
        Assert.Throws<InvalidDataException>(() => CoverageFanInCompilerSymbols.RetainedFileNames(
            JsonSerializer.SerializeToElement(Array.Empty<string>())));

        var import = request with { ImportDirectory = TestPathUtils.PathUnder(temp.Path, "import") };
        CoverageFanInCompilerSymbols.ValidateRequest("capture", import);
        Assert.Throws<ArgumentException>(() => CoverageFanInCompilerSymbols.ValidateRequest("capture",
            import with { CompilerSymbolAssemblies = [assembly] }));
    }

    [Theory]
    [InlineData(8, true)]
    [InlineData(9, false)]
    public void Compiler_symbol_inventory_enforces_the_limit_and_allows_uppercase_extensions(int count, bool accepted)
    {
        using var temp = TestDirectory.Create();
        var assemblies = Enumerable.Range(0, count)
            .Select(index => TestPathUtils.PathUnder(temp.Path, $"Fixture{index}.DLL")).ToArray();
        var request = new CoverageFanInEngineRequest(Policy(useAsyncProfile: true), temp.Path)
        {
            CompilerSymbolAssemblies = assemblies
        };

        if (accepted)
            CoverageFanInCompilerSymbols.ValidateRequest("capture", request);
        else
            Assert.Throws<ArgumentException>(() => CoverageFanInCompilerSymbols.ValidateRequest("capture", request));
    }

    [Theory]
    [InlineData("""{"compiler-0000.dll":"sha"}""")]
    [InlineData("""{"compiler-0001.dll":"sha","compiler-0001.pdb":"sha"}""")]
    [InlineData("""{"compiler-0000.dll":"sha","compiler-0000.dll":"sha"}""")]
    public void Retained_symbol_inventory_requires_exact_contiguous_pairs(string json)
    {
        using var document = JsonDocument.Parse(json);
        Assert.Throws<InvalidDataException>(() => CoverageFanInCompilerSymbols.RetainedFileNames(document.RootElement));
    }

    [Fact]
    public void Only_the_async_profile_uses_retained_symbols_and_requires_them_for_primary()
    {
        using var retained = JsonDocument.Parse("""{"coverage.cobertura.xml":"sha","compiler-0000.dll":"sha","compiler-0000.pdb":"sha"}""");
        var names = CoverageFanInCompilerSymbols.RetainedFileNames(retained.RootElement);
        Assert.Equal(new[] { "compiler-0000.dll", "compiler-0000.pdb" }, names);
        CoverageFanInCompilerSymbols.ValidateRetainedInventory(Policy(useAsyncProfile: true), "primary", names);
        CoverageFanInCompilerSymbols.ValidateRetainedInventory(Policy(useAsyncProfile: true), "supplement", []);
        Assert.Throws<InvalidDataException>(() =>
            CoverageFanInCompilerSymbols.ValidateRetainedInventory(Policy(useAsyncProfile: true), "primary", []));
        Assert.Throws<InvalidDataException>(() =>
            CoverageFanInCompilerSymbols.ValidateRetainedInventory(Policy(useAsyncProfile: false), "primary", names));
    }

    [Fact]
    public void Async_profile_selector_is_enabled_only_for_v3_policies()
    {
        var profile = CoverageFanInReportProfiles.CoverletCoberturaAsync;
        var legacyVersion = new CoverageFanInExpected(JsonSerializer.SerializeToElement(new
        {
            contractVersion = 2,
            reportProfileId = profile
        }), "fixture");
        var missingVersion = new CoverageFanInExpected(JsonSerializer.SerializeToElement(new
        {
            reportProfileId = profile
        }), "fixture");
        var missingProfile = new CoverageFanInExpected(JsonSerializer.SerializeToElement(new
        {
            contractVersion = 3
        }), "fixture");

        Assert.False(CoverageFanInCompilerSymbols.IsEnabled(legacyVersion));
        Assert.False(CoverageFanInCompilerSymbols.IsEnabled(missingVersion));
        Assert.False(CoverageFanInCompilerSymbols.IsEnabled(missingProfile));
        Assert.True(CoverageFanInCompilerSymbols.IsEnabled(Policy(useAsyncProfile: true)));
    }

    [Fact]
    public void Retained_symbol_inventory_rejects_more_than_eight_complete_pairs()
    {
        var files = Enumerable.Range(0, 9)
            .SelectMany(index => new[] { $"compiler-{index:D4}.dll", $"compiler-{index:D4}.pdb" })
            .ToDictionary(static name => name, static _ => "sha", StringComparer.Ordinal);
        var inventory = JsonSerializer.SerializeToElement(files);

        var error = Assert.Throws<InvalidDataException>(() => CoverageFanInCompilerSymbols.RetainedFileNames(inventory));

        Assert.Equal("Compiler symbol file inventory is incomplete or exceeds its bound.", error.Message);
    }

    private static CoverageFanInExpected Policy(bool useAsyncProfile) => new(JsonSerializer.SerializeToElement(new
    {
        contractVersion = 3,
        reportProfileId = useAsyncProfile ? CoverageFanInReportProfiles.CoverletCoberturaAsync : CoverageFanInReportProfiles.CoverletCobertura
    }), "fixture");
}
