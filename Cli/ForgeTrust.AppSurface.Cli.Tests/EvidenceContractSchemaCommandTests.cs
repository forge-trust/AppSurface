using System.Text;
using System.Text.Json;
using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.Evidence.Validation;
using ForgeTrust.AppSurface.Testing;
using ValidatorProgram = ForgeTrust.AppSurface.Evidence.Validation.Program;

namespace ForgeTrust.AppSurface.Cli.Tests;

public sealed class EvidenceContractSchemaCommandTests
{
    [Fact]
    public void Version12SchemaMatchesTheCheckedInOverlayByteForByte()
    {
        var repositoryRoot = PathUtils.FindRepositoryRoot(AppContext.BaseDirectory);
        Assert.True(EvidenceContractSchemaGenerator.IsCurrent(repositoryRoot),
            "Run schema-generate with ForgeTrust.AppSurface.Evidence.Validation to update the checked-in 1.2 schema.");
    }

    [Fact]
    public async Task SchemaCommandsRegenerateDriftedOutputAndPreserveItWhenTheOverlayIsInvalid()
    {
        using var fixture = TestDirectory.Create();
        var source = GetSchemaMaintenancePaths(PathUtils.FindRepositoryRoot(AppContext.BaseDirectory));
        var paths = CreateSchemaMaintenanceRepository(fixture.Path,
            (await File.ReadAllTextAsync(source.BaseSchema)).ReplaceLineEndings("\r\n"),
            (await File.ReadAllTextAsync(source.Overlay)).ReplaceLineEndings("\r\n"));
        var expected = await File.ReadAllBytesAsync(source.GeneratedSchema);
        const string drift = "The Evidence Contracts 1.2 schema has drifted. Run schema-generate to update it.";

        Assert.False(File.Exists(paths.GeneratedSchema));
        await AssertSchemaCommandFailureAsync(fixture.Path, "schema-verify", drift);
        await File.WriteAllTextAsync(paths.GeneratedSchema, "{}\n");

        await AssertSchemaCommandFailureAsync(fixture.Path, "schema-verify", drift);
        Assert.Equal(0, await RunAsync("schema-generate"));
        var generated = await File.ReadAllBytesAsync(paths.GeneratedSchema);
        Assert.DoesNotContain((byte)'\r', generated);
        Assert.Equal(expected, generated);
        Assert.Equal(0, await RunAsync("schema-verify"));

        await File.WriteAllTextAsync(paths.Overlay, """[{"op":"remove","path":"/missing"}]""");
        Assert.Equal(1, await RunAsync("schema-generate"));
        Assert.Equal(expected, await File.ReadAllBytesAsync(paths.GeneratedSchema));

        Task<int> RunAsync(string operation) => ValidatorProgram.RunAsync(["--operation", operation, "--repository", fixture.Path]);
    }

    [Theory]
    [InlineData("[", "The 1.2 overlay is not valid JSON.")]
    [InlineData("{}", "The 1.2 overlay must be a JSON array.")]
    [InlineData("[null]", "Overlay operation 1: each operation must be a JSON object.")]
    [InlineData("""[{"op":"replace","path":"overlay-content-probe","value":{}}]""", "Overlay operation 1: path must be an absolute JSON Pointer")]
    [InlineData("""[{"op":"replace","path":"/","value":{}}]""", "Overlay operation 1: path must end with a nonempty property name.")]
    [InlineData("""[{"op":"add","path":"/overlay-content-probe~","value":{}}]""", "Overlay operation 1: path contains an invalid JSON Pointer escape.")]
    [InlineData("""[{"op":"add","path":"/title","value":"title"},{"op":"add","path":"/overlay-content-probe~2/child","value":{}}]""", "Overlay operation 2: path contains an invalid JSON Pointer escape.")]
    [InlineData("""[{"op":"add","path":"/overlay-content-probe~2","value":{}}]""", "Overlay operation 1: path contains an invalid JSON Pointer escape.")]
    [InlineData("""[{"op":"replace","path":"/missing/child","value":{}}]""", "Overlay operation 1: path references a missing parent property.")]
    [InlineData("""[{"op":"remove","path":"/$defs/Plan/required/0"}]""", "Overlay operation 1: path must select an object property or append")]
    [InlineData("""[{"op":"add","path":"/$defs/Plan/required/0","value":"RequestedProfileId"}]""", "Overlay operation 1: path must select an object property or append")]
    [InlineData("""[{"path":"/$defs/Plan","value":{}}]""", "Overlay operation 1: op is required.")]
    [InlineData("""[{"op":3,"path":"/$defs/Plan"}]""", "Overlay operation 1: op must be a string.")]
    [InlineData("""[{"op":"overlay-content-probe","path":"/$defs/Plan"}]""", "Overlay operation 1: op must be add, replace, or remove.")]
    [InlineData("""[{"op":"replace","path":"/$defs/Plan"}]""", "Overlay operation 1: value is required")]
    [InlineData("""[{"op":"add","path":"/$defs/Plan","value":{}}]""", "Overlay operation 1: add cannot target an existing property.")]
    [InlineData("""[{"op":"replace","path":"/overlay-content-probe","value":{}}]""", "Overlay operation 1: replace requires an existing target property.")]
    [InlineData("""[{"op":"remove","path":"/$defs/Plan"},{"op":"remove","path":"/overlay-content-probe"}]""", "Overlay operation 2: remove requires an existing target property.")]
    [InlineData("""[{"op":"add","path":"/title","value":"title"},{"op":"remove","path":"/$defs/Plan","\u0070ath":"/overlay-content-probe"}]""", "Overlay operation 2: operation contains duplicate JSON property names.")]
    [InlineData("""[{"op":"add","path":"/example","value":{"overlay-content-probe":1,"overlay-content-probe":2}}]""", "Overlay operation 1: operation contains duplicate JSON property names.")]
    [InlineData("""[{"op":"add","path":"/title","value":"title"},{"op":"add","path":"/overlay-content-probe\uD800","value":true}]""", "Overlay operation 2: operation contains invalid Unicode")]
    [InlineData("""[{"op":"add","path":"/example","value":{"overlay-content-probe\uD800":true}}]""", "Overlay operation 1: operation contains invalid Unicode")]
    [InlineData("""[{"op":"add","path":"/example","value":{"examples":["overlay-content-probe\uDC00"]}}]""", "Overlay operation 1: operation contains invalid Unicode")]
    public async Task InvalidSchemaOverlaysReportTheReasonAndPreserveExistingOutput(string overlay, string expectedDiagnostic)
    {
        using var fixture = TestDirectory.Create();
        var paths = CreateSchemaMaintenanceRepository(fixture.Path,
            """{"$defs":{"Plan":{"required":["ContractVersion"]}}}""", overlay);
        await AssertSchemaCommandsRejectInputAsync(fixture.Path, paths.GeneratedSchema, expectedDiagnostic);
    }

    [Theory]
    [InlineData("{", "[]", "The 1.1 schema is not valid JSON.")]
    [InlineData("null", "[]", "The 1.1 schema must contain a JSON value.")]
    [InlineData("""{"title":"first","title":"base-content-probe"}""", "[]", "The 1.1 schema contains duplicate JSON property names.")]
    [InlineData("""{"title":"first","title":"base-content-probe"}""", """[{"op":"replace","path":"/title","value":"replacement"}]""", "The 1.1 schema contains duplicate JSON property names.")]
    [InlineData("""{"$defs":{"title":{"test":1,"\u0074est":"base-content-probe"}}}""", "[]", "The 1.1 schema contains duplicate JSON property names.")]
    [InlineData("""{"description":"base-content-probe\uD800"}""", "[]", "The 1.1 schema contains invalid Unicode")]
    public async Task SchemaCommandsReportAnInvalidBaseDocument(string baseSchema, string overlay, string expectedDiagnostic)
    {
        using var fixture = TestDirectory.Create();
        var paths = CreateSchemaMaintenanceRepository(fixture.Path, baseSchema, overlay);
        await AssertSchemaCommandsRejectInputAsync(fixture.Path, paths.GeneratedSchema, expectedDiagnostic);
    }

    [Theory]
    [InlineData(SchemaInput.BaseSchema, false)]
    [InlineData(SchemaInput.Overlay, false)]
    [InlineData(SchemaInput.Overlay, true)]
    public async Task SchemaCommandsIdentifyUnavailableInputs(SchemaInput inputRole, bool isDirectory)
    {
        using var fixture = TestDirectory.Create();
        var paths = CreateSchemaMaintenanceRepository(fixture.Path, "{}", "[]");
        var input = inputRole == SchemaInput.Overlay ? paths.Overlay : paths.BaseSchema;
        File.Delete(input);
        if (isDirectory)
        {
            Directory.CreateDirectory(input);
        }

        var fileName = Path.GetFileName(input);
        var expectedDiagnostic = isDirectory
            ? $"Could not read schema input '{fileName}'."
            : $"Required schema input '{fileName}' was not found.";
        await AssertSchemaCommandsRejectInputAsync(fixture.Path, paths.GeneratedSchema, expectedDiagnostic);
    }

    [Fact]
    public async Task SchemaCommandsReportDirectoryAtGeneratedSchemaPath()
    {
        using var fixture = TestDirectory.Create();
        var paths = CreateSchemaMaintenanceRepository(fixture.Path, "{}", "[]");
        Directory.CreateDirectory(paths.GeneratedSchema);
        var existingFile = TestPathUtils.PathUnder(paths.GeneratedSchema, "existing.txt");
        await File.WriteAllTextAsync(existingFile, "keep existing contents");
        var fileName = Path.GetFileName(paths.GeneratedSchema);

        await AssertSchemaCommandFailureAsync(fixture.Path, "schema-verify",
            $"Evidence Contracts schema-verify failed. Could not read generated schema '{fileName}'.");
        await AssertSchemaCommandFailureAsync(fixture.Path, "schema-generate",
            $"Evidence Contracts schema-generate failed. Could not write generated schema '{fileName}'.");

        Assert.Equal("keep existing contents", await File.ReadAllTextAsync(existingFile));
        Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(paths.GeneratedSchema)!, "*.tmp"));
    }

    [Fact]
    public async Task SchemaCommandsPreserveExplicitNullValues()
    {
        using var fixture = TestDirectory.Create();
        var paths = CreateSchemaMaintenanceRepository(fixture.Path,
            """{"properties":{"item":{"const":false,"examples":[]}}}""",
            """
            [{"op":"add","path":"/properties/item/default","value":null},
             {"op":"replace","path":"/properties/item/const","value":null},
             {"op":"add","path":"/properties/item/examples/-","value":null},
             {"op":"add","path":"/title","value":"\uD83D\uDE00"}]
            """);

        Assert.Equal(0, await ValidatorProgram.RunAsync(["--operation", "schema-generate", "--repository", fixture.Path]));
        using var schema = JsonDocument.Parse(await File.ReadAllBytesAsync(paths.GeneratedSchema));
        var item = schema.RootElement.GetProperty("properties").GetProperty("item");
        Assert.Equal(JsonValueKind.Null, item.GetProperty("default").ValueKind);
        Assert.Equal(JsonValueKind.Null, item.GetProperty("const").ValueKind);
        Assert.Equal(JsonValueKind.Null, Assert.Single(item.GetProperty("examples").EnumerateArray()).ValueKind);
        Assert.Equal("\U0001F600", schema.RootElement.GetProperty("title").GetString());
        Assert.Equal(0, await ValidatorProgram.RunAsync(["--operation", "schema-verify", "--repository", fixture.Path]));
    }

    [Fact]
    public async Task SchemaCommandsDecodeEscapedPointerSegmentsOnce()
    {
        using var fixture = TestDirectory.Create();
        var paths = CreateSchemaMaintenanceRepository(fixture.Path, """{"~parent":{"a/b":{}}}""",
            """
            [{"op":"add","path":"/~0parent/a~1b/~01","value":{}},
             {"op":"add","path":"/~0parent/a~1b/~01/~1","value":true}]
            """);

        Assert.Equal(0, await ValidatorProgram.RunAsync(["--operation", "schema-generate", "--repository", fixture.Path]));
        using var schema = JsonDocument.Parse(await File.ReadAllBytesAsync(paths.GeneratedSchema));
        Assert.True(schema.RootElement.GetProperty("~parent").GetProperty("a/b").GetProperty("~1").GetProperty("/").GetBoolean());
        Assert.Equal(0, await ValidatorProgram.RunAsync(["--operation", "schema-verify", "--repository", fixture.Path]));
    }

    [Theory]
    [InlineData("schema-generate", "--output")]
    [InlineData("schema-verify", "--output")]
    [InlineData("schema-generate", "--feed")]
    [InlineData("schema-verify", "--no-restore")]
    public async Task SchemaCommandsRejectGlobalOptions(string operation, string option)
    {
        using var fixture = TestDirectory.Create();
        var paths = CreateSchemaMaintenanceRepository(fixture.Path,
            """{"$defs":{"Plan":{"required":["ContractVersion"]}}}""", "[]");
        var alternateOutput = TestPathUtils.PathUnder(fixture.Path, "alternate-schema.json");

        await AssertSchemaCommandFailureAsync(fixture.Path, operation,
            $"Evidence Contracts {operation} failed. Use only --operation and --repository for schema maintenance.",
            option, alternateOutput);

        Assert.False(File.Exists(paths.GeneratedSchema));
        Assert.False(File.Exists(alternateOutput));
    }

    [Theory]
    [InlineData("schema-generate")]
    [InlineData("schema-verify")]
    public Task SchemaCommandsReportInvalidRepositoryPaths(string operation) =>
        AssertSchemaCommandFailureAsync("content-probe\0", operation,
            $"Evidence Contracts {operation} failed. Supply a valid --repository path.");

    private static async Task AssertSchemaCommandsRejectInputAsync(string repository, string generated, string expectedDiagnostic)
    {
        var existingOutput = Encoding.UTF8.GetBytes("existing schema bytes\n");
        await File.WriteAllBytesAsync(generated, existingOutput);

        foreach (var operation in new[] { "schema-generate", "schema-verify" })
        {
            await AssertSchemaCommandFailureAsync(repository, operation, $"Evidence Contracts {operation} failed. {expectedDiagnostic}");
            Assert.Equal(existingOutput, await File.ReadAllBytesAsync(generated));
        }
    }

    private static async Task AssertSchemaCommandFailureAsync(string repository, string operation, string expectedDiagnostic,
        params string[] extraOptions)
    {
        using var standardOutput = new StringWriter();
        using var standardError = new StringWriter();
        var result = await ValidatorProgram.RunAsync(
            ["--operation", operation, "--repository", repository, .. extraOptions],
            standardOutput: standardOutput, standardError: standardError);

        Assert.Equal(1, result);
        Assert.Empty(standardOutput.ToString());
        Assert.StartsWith(expectedDiagnostic, standardError.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("content-probe", standardError.ToString(), StringComparison.Ordinal);
    }

    private static (string BaseSchema, string Overlay, string GeneratedSchema) CreateSchemaMaintenanceRepository(
        string repositoryRoot, string baseSchema, string overlay)
    {
        var paths = GetSchemaMaintenancePaths(repositoryRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(paths.BaseSchema)!);
        Directory.CreateDirectory(Path.GetDirectoryName(paths.Overlay)!);
        File.WriteAllText(paths.BaseSchema, baseSchema);
        File.WriteAllText(paths.Overlay, overlay);
        return paths;
    }

    private static (string BaseSchema, string Overlay, string GeneratedSchema) GetSchemaMaintenancePaths(string repositoryRoot)
    {
        var contracts = TestPathUtils.PathUnder(repositoryRoot, "Evidence", "ForgeTrust.AppSurface.Evidence.Contracts");
        return (
            TestPathUtils.PathUnder(contracts, "schemas", "evidence-contracts-1.1.schema.json"),
            TestPathUtils.PathUnder(contracts, "schema-generation", "evidence-contracts-1.2.overlay.json"),
            TestPathUtils.PathUnder(contracts, "schemas", "evidence-contracts-1.2.schema.json"));
    }

    public enum SchemaInput
    {
        BaseSchema,
        Overlay,
    }
}
