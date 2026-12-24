using System.Text;
using System.Text.Json;
using CliFx.Infrastructure;
using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.Evidence.Validation;
using ForgeTrust.AppSurface.Testing;
using ValidatorProgram = ForgeTrust.AppSurface.Evidence.Validation.Program;

namespace ForgeTrust.AppSurface.Cli.Tests;

public sealed class EvidenceContractSchemaCommandTests
{
    [Fact]
    public void Version12AndVersion13SchemasMatchTheirCheckedInOverlaysByteForByte()
    {
        var repositoryRoot = PathUtils.FindRepositoryRoot(AppContext.BaseDirectory);
        Assert.True(EvidenceContractSchemaGenerator.IsCurrent(repositoryRoot),
            "Run schema-generate with ForgeTrust.AppSurface.Evidence.Validation to update the checked-in 1.2 and 1.3 schemas.");
    }

    [Fact]
    public async Task SchemaCommandsRegenerateDriftedOutputAndPreserveItWhenTheOverlayIsInvalid()
    {
        using var fixture = TestDirectory.Create();
        var source = GetSchemaMaintenancePaths(PathUtils.FindRepositoryRoot(AppContext.BaseDirectory));
        var paths = CreateSchemaMaintenanceRepository(fixture.Path,
            (await File.ReadAllTextAsync(source.BaseSchema)).ReplaceLineEndings("\r\n"),
            (await File.ReadAllTextAsync(source.Overlay12)).ReplaceLineEndings("\r\n"),
            (await File.ReadAllTextAsync(source.Overlay13)).ReplaceLineEndings("\r\n"));
        var expected12 = await File.ReadAllBytesAsync(source.GeneratedSchema12);
        var expected13 = await File.ReadAllBytesAsync(source.GeneratedSchema13);
        const string drift = "The Evidence Contracts 1.2 or 1.3 schema has drifted. Run schema-generate to update both.";

        Assert.False(File.Exists(paths.GeneratedSchema12));
        Assert.False(File.Exists(paths.GeneratedSchema13));
        await AssertSchemaCommandFailureAsync(fixture.Path, "schema-verify", drift);
        await File.WriteAllTextAsync(paths.GeneratedSchema12, "{}\n");
        await File.WriteAllTextAsync(paths.GeneratedSchema13, "{}\n");

        await AssertSchemaCommandFailureAsync(fixture.Path, "schema-verify", drift);
        Assert.Equal(0, await RunAsync("schema-generate"));
        var generated12 = await File.ReadAllBytesAsync(paths.GeneratedSchema12);
        var generated13 = await File.ReadAllBytesAsync(paths.GeneratedSchema13);
        Assert.DoesNotContain((byte)'\r', generated12);
        Assert.DoesNotContain((byte)'\r', generated13);
        Assert.Equal(expected12, generated12);
        Assert.Equal(expected13, generated13);
        Assert.Equal(0, await RunAsync("schema-verify"));

        foreach (var generatedSchema in new[] { paths.GeneratedSchema12, paths.GeneratedSchema13 })
        {
            await File.WriteAllTextAsync(generatedSchema, "{}\n");
            await AssertSchemaCommandFailureAsync(fixture.Path, "schema-verify", drift);
            Assert.Equal(0, await RunAsync("schema-generate"));
            Assert.Equal(expected12, await File.ReadAllBytesAsync(paths.GeneratedSchema12));
            Assert.Equal(expected13, await File.ReadAllBytesAsync(paths.GeneratedSchema13));
        }

        await File.WriteAllTextAsync(paths.Overlay12, """[{"op":"remove","path":"/missing"}]""");
        await AssertSchemaCommandFailureAsync(fixture.Path, "schema-generate",
            "Evidence Contracts schema-generate failed. The 1.2 overlay operation 1: remove requires an existing target property.");
        Assert.Equal(expected12, await File.ReadAllBytesAsync(paths.GeneratedSchema12));
        Assert.Equal(expected13, await File.ReadAllBytesAsync(paths.GeneratedSchema13));

        Task<int> RunAsync(string command) => ValidatorProgram.RunAsync([command, "--repository", fixture.Path]);
    }

    [Fact]
    public async Task InvalidSecondOverlayDoesNotChangeEitherGeneratedSchema()
    {
        using var fixture = TestDirectory.Create();
        var paths = CreateSchemaMaintenanceRepository(fixture.Path,
            """{"title":"base"}""",
            """[{"op":"add","path":"/version12","value":true}]""",
            """[{"op":"add","path":"/version13","value":true},{"op":"remove","path":"/missing"}]""");
        await AssertSchemaCommandsRejectInputAsync(fixture.Path, paths,
            "The 1.3 overlay operation 2: remove requires an existing target property.");
    }

    [Fact]
    public async Task SchemaCommandsComposeVersion13AfterVersion12()
    {
        using var fixture = TestDirectory.Create();
        var paths = CreateSchemaMaintenanceRepository(fixture.Path,
            """{"title":"base"}""",
            """[{"op":"add","path":"/version12","value":true}]""",
            """[{"op":"add","path":"/version13","value":true}]""");

        Assert.Equal(0, await ValidatorProgram.RunAsync(["schema-generate", "--repository", fixture.Path]));
        using var schema12 = JsonDocument.Parse(await File.ReadAllBytesAsync(paths.GeneratedSchema12));
        using var schema13 = JsonDocument.Parse(await File.ReadAllBytesAsync(paths.GeneratedSchema13));
        Assert.True(schema12.RootElement.GetProperty("version12").GetBoolean());
        Assert.False(schema12.RootElement.TryGetProperty("version13", out _));
        Assert.True(schema13.RootElement.GetProperty("version12").GetBoolean());
        Assert.True(schema13.RootElement.GetProperty("version13").GetBoolean());
        Assert.Equal(0, await ValidatorProgram.RunAsync(["schema-verify", "--repository", fixture.Path]));
    }

    [Theory]
    [InlineData("[", "The 1.2 overlay is not valid JSON.")]
    [InlineData("{}", "The 1.2 overlay must be a JSON array.")]
    [InlineData("[null]", "The 1.2 overlay operation 1: each operation must be a JSON object.")]
    [InlineData("""[{"op":"replace","path":"overlay-content-probe","value":{}}]""", "The 1.2 overlay operation 1: path must be an absolute JSON Pointer")]
    [InlineData("""[{"op":"replace","path":"/","value":{}}]""", "The 1.2 overlay operation 1: path must end with a nonempty property name.")]
    [InlineData("""[{"op":"add","path":"/overlay-content-probe~","value":{}}]""", "The 1.2 overlay operation 1: path contains an invalid JSON Pointer escape.")]
    [InlineData("""[{"op":"add","path":"/title","value":"title"},{"op":"add","path":"/overlay-content-probe~2/child","value":{}}]""", "The 1.2 overlay operation 2: path contains an invalid JSON Pointer escape.")]
    [InlineData("""[{"op":"add","path":"/overlay-content-probe~2","value":{}}]""", "The 1.2 overlay operation 1: path contains an invalid JSON Pointer escape.")]
    [InlineData("""[{"op":"replace","path":"/missing/child","value":{}}]""", "The 1.2 overlay operation 1: path references a missing parent property.")]
    [InlineData("""[{"op":"remove","path":"/$defs/Plan/required/0"}]""", "The 1.2 overlay operation 1: path must select an object property or append")]
    [InlineData("""[{"op":"add","path":"/$defs/Plan/required/0","value":"RequestedProfileId"}]""", "The 1.2 overlay operation 1: path must select an object property or append")]
    [InlineData("""[{"path":"/$defs/Plan","value":{}}]""", "The 1.2 overlay operation 1: op is required.")]
    [InlineData("""[{"op":3,"path":"/$defs/Plan"}]""", "The 1.2 overlay operation 1: op must be a string.")]
    [InlineData("""[{"op":"overlay-content-probe","path":"/$defs/Plan"}]""", "The 1.2 overlay operation 1: op must be add, replace, or remove.")]
    [InlineData("""[{"op":"replace","path":"/$defs/Plan"}]""", "The 1.2 overlay operation 1: value is required")]
    [InlineData("""[{"op":"add","path":"/$defs/Plan","value":{}}]""", "The 1.2 overlay operation 1: add cannot target an existing property.")]
    [InlineData("""[{"op":"replace","path":"/overlay-content-probe","value":{}}]""", "The 1.2 overlay operation 1: replace requires an existing target property.")]
    [InlineData("""[{"op":"remove","path":"/$defs/Plan"},{"op":"remove","path":"/overlay-content-probe"}]""", "The 1.2 overlay operation 2: remove requires an existing target property.")]
    [InlineData("""[{"op":"add","path":"/title","value":"title"},{"op":"remove","path":"/$defs/Plan","\u0070ath":"/overlay-content-probe"}]""", "The 1.2 overlay operation 2: operation contains duplicate JSON property names.")]
    [InlineData("""[{"op":"add","path":"/example","value":{"overlay-content-probe":1,"overlay-content-probe":2}}]""", "The 1.2 overlay operation 1: operation contains duplicate JSON property names.")]
    [InlineData("""[{"op":"add","path":"/title","value":"title"},{"op":"add","path":"/overlay-content-probe\uD800","value":true}]""", "The 1.2 overlay operation 2: operation contains invalid Unicode")]
    [InlineData("""[{"op":"add","path":"/example","value":{"overlay-content-probe\uD800":true}}]""", "The 1.2 overlay operation 1: operation contains invalid Unicode")]
    [InlineData("""[{"op":"add","path":"/example","value":{"examples":["overlay-content-probe\uDC00"]}}]""", "The 1.2 overlay operation 1: operation contains invalid Unicode")]
    public async Task InvalidSchemaOverlaysReportTheReasonAndPreserveExistingOutput(string overlay, string expectedDiagnostic)
    {
        using var fixture = TestDirectory.Create();
        var paths = CreateSchemaMaintenanceRepository(fixture.Path,
            """{"$defs":{"Plan":{"required":["ContractVersion"]}}}""", overlay);
        await AssertSchemaCommandsRejectInputAsync(fixture.Path, paths, expectedDiagnostic);
    }

    [Theory]
    [InlineData("[", "The 1.3 overlay is not valid JSON.")]
    [InlineData("{}", "The 1.3 overlay must be a JSON array.")]
    [InlineData("[null]", "The 1.3 overlay operation 1: each operation must be a JSON object.")]
    [InlineData("""[{"op":"remove","path":"/missing"}]""", "The 1.3 overlay operation 1: remove requires an existing target property.")]
    public async Task InvalidVersion13OverlaysIdentifyTheirVersionAndPreserveBothOutputs(string overlay, string expectedDiagnostic)
    {
        using var fixture = TestDirectory.Create();
        var paths = CreateSchemaMaintenanceRepository(fixture.Path, "{}", "[]", overlay);
        await AssertSchemaCommandsRejectInputAsync(fixture.Path, paths, expectedDiagnostic);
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
        await AssertSchemaCommandsRejectInputAsync(fixture.Path, paths, expectedDiagnostic);
    }

    [Theory]
    [InlineData(SchemaInput.BaseSchema, false)]
    [InlineData(SchemaInput.Overlay12, false)]
    [InlineData(SchemaInput.Overlay12, true)]
    [InlineData(SchemaInput.Overlay13, false)]
    [InlineData(SchemaInput.Overlay13, true)]
    public async Task SchemaCommandsIdentifyUnavailableInputs(SchemaInput inputRole, bool isDirectory)
    {
        using var fixture = TestDirectory.Create();
        var paths = CreateSchemaMaintenanceRepository(fixture.Path, "{}", "[]");
        var input = inputRole switch
        {
            SchemaInput.Overlay12 => paths.Overlay12,
            SchemaInput.Overlay13 => paths.Overlay13,
            _ => paths.BaseSchema,
        };
        File.Delete(input);
        if (isDirectory)
        {
            Directory.CreateDirectory(input);
        }

        var fileName = Path.GetFileName(input);
        var expectedDiagnostic = isDirectory
            ? $"Could not read schema input '{fileName}'."
            : $"Required schema input '{fileName}' was not found.";
        await AssertSchemaCommandsRejectInputAsync(fixture.Path, paths, expectedDiagnostic);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SchemaCommandsReportDirectoryAtGeneratedSchemaPath(bool isVersion13)
    {
        using var fixture = TestDirectory.Create();
        var paths = CreateSchemaMaintenanceRepository(fixture.Path, "{}", "[]");
        var generatedSchema = isVersion13 ? paths.GeneratedSchema13 : paths.GeneratedSchema12;
        Directory.CreateDirectory(generatedSchema);
        var existingFile = TestPathUtils.PathUnder(generatedSchema, "existing.txt");
        await File.WriteAllTextAsync(existingFile, "keep existing contents");
        var fileName = Path.GetFileName(generatedSchema);

        await AssertSchemaCommandFailureAsync(fixture.Path, "schema-verify",
            $"Evidence Contracts schema-verify failed. Could not read generated schema '{fileName}'.");
        await AssertSchemaCommandFailureAsync(fixture.Path, "schema-generate",
            $"Evidence Contracts schema-generate failed. Could not write generated schema '{fileName}'.");

        Assert.Equal("keep existing contents", await File.ReadAllTextAsync(existingFile));
        Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(generatedSchema)!, "*.tmp"));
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

        Assert.Equal(0, await ValidatorProgram.RunAsync(["schema-generate", "--repository", fixture.Path]));
        using var schema = JsonDocument.Parse(await File.ReadAllBytesAsync(paths.GeneratedSchema12));
        var item = schema.RootElement.GetProperty("properties").GetProperty("item");
        Assert.Equal(JsonValueKind.Null, item.GetProperty("default").ValueKind);
        Assert.Equal(JsonValueKind.Null, item.GetProperty("const").ValueKind);
        Assert.Equal(JsonValueKind.Null, Assert.Single(item.GetProperty("examples").EnumerateArray()).ValueKind);
        Assert.Equal("\U0001F600", schema.RootElement.GetProperty("title").GetString());
        Assert.Equal(0, await ValidatorProgram.RunAsync(["schema-verify", "--repository", fixture.Path]));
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

        Assert.Equal(0, await ValidatorProgram.RunAsync(["schema-generate", "--repository", fixture.Path]));
        using var schema = JsonDocument.Parse(await File.ReadAllBytesAsync(paths.GeneratedSchema12));
        Assert.True(schema.RootElement.GetProperty("~parent").GetProperty("a/b").GetProperty("~1").GetProperty("/").GetBoolean());
        Assert.Equal(0, await ValidatorProgram.RunAsync(["schema-verify", "--repository", fixture.Path]));
    }

    [Theory]
    [InlineData("schema-generate", "--output")]
    [InlineData("schema-verify", "--output")]
    [InlineData("schema-generate", "--feed")]
    [InlineData("schema-verify", "--no-restore")]
    public async Task SchemaCommandsRejectUnrelatedOptions(string command, string option)
    {
        using var fixture = TestDirectory.Create();
        var paths = CreateSchemaMaintenanceRepository(fixture.Path,
            """{"$defs":{"Plan":{"required":["ContractVersion"]}}}""", "[]");
        var alternateOutput = TestPathUtils.PathUnder(fixture.Path, "alternate-schema.json");

        using var console = new FakeInMemoryConsole();
        Assert.Equal(2, await ValidatorProgram.RunAsync([command, "--repository", fixture.Path, option, alternateOutput],
            console: console));
        Assert.Contains(option, console.ReadErrorString(), StringComparison.Ordinal);

        Assert.False(File.Exists(paths.GeneratedSchema12));
        Assert.False(File.Exists(paths.GeneratedSchema13));
        Assert.False(File.Exists(alternateOutput));
    }

    [Theory]
    [InlineData("schema-generate")]
    [InlineData("schema-verify")]
    public async Task SchemaCommandsReportInvalidRepositoryPaths(string command)
    {
        using var console = new FakeInMemoryConsole();
        Assert.Equal(2, await ValidatorProgram.RunAsync([command, "--repository", "content-probe\0"], console: console));
        Assert.Equal("Invalid option: --repository must be a valid path.", console.ReadErrorString().Trim());
    }

    private static async Task AssertSchemaCommandsRejectInputAsync(
        string repository,
        SchemaMaintenancePaths paths,
        string expectedDiagnostic)
    {
        var existing12 = Encoding.UTF8.GetBytes("existing 1.2 schema bytes\n");
        var existing13 = Encoding.UTF8.GetBytes("existing 1.3 schema bytes\n");
        await File.WriteAllBytesAsync(paths.GeneratedSchema12, existing12);
        await File.WriteAllBytesAsync(paths.GeneratedSchema13, existing13);

        foreach (var operation in new[] { "schema-generate", "schema-verify" })
        {
            await AssertSchemaCommandFailureAsync(repository, operation, $"Evidence Contracts {operation} failed. {expectedDiagnostic}");
            Assert.Equal(existing12, await File.ReadAllBytesAsync(paths.GeneratedSchema12));
            Assert.Equal(existing13, await File.ReadAllBytesAsync(paths.GeneratedSchema13));
        }
    }

    private static async Task AssertSchemaCommandFailureAsync(string repository, string command, string expectedDiagnostic)
    {
        using var console = new FakeInMemoryConsole();
        var result = await ValidatorProgram.RunAsync([command, "--repository", repository], console: console);

        Assert.Equal(1, result);
        Assert.Empty(console.ReadOutputString());
        Assert.StartsWith(expectedDiagnostic, console.ReadErrorString(), StringComparison.Ordinal);
        Assert.DoesNotContain("content-probe", console.ReadErrorString(), StringComparison.Ordinal);
    }

    private static SchemaMaintenancePaths CreateSchemaMaintenanceRepository(
        string repositoryRoot,
        string baseSchema,
        string overlay12,
        string overlay13 = "[]")
    {
        var paths = GetSchemaMaintenancePaths(repositoryRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(paths.BaseSchema)!);
        Directory.CreateDirectory(Path.GetDirectoryName(paths.Overlay12)!);
        File.WriteAllText(paths.BaseSchema, baseSchema);
        File.WriteAllText(paths.Overlay12, overlay12);
        File.WriteAllText(paths.Overlay13, overlay13);
        return paths;
    }

    private static SchemaMaintenancePaths GetSchemaMaintenancePaths(string repositoryRoot)
    {
        var contracts = TestPathUtils.PathUnder(repositoryRoot, "Evidence", "ForgeTrust.AppSurface.Evidence.Contracts");
        return new(
            TestPathUtils.PathUnder(contracts, "schemas", "evidence-contracts-1.1.schema.json"),
            TestPathUtils.PathUnder(contracts, "schema-generation", "evidence-contracts-1.2.overlay.json"),
            TestPathUtils.PathUnder(contracts, "schema-generation", "evidence-contracts-1.3.overlay.json"),
            TestPathUtils.PathUnder(contracts, "schemas", "evidence-contracts-1.2.schema.json"),
            TestPathUtils.PathUnder(contracts, "schemas", "evidence-contracts-1.3.schema.json"));
    }

    private sealed record SchemaMaintenancePaths(
        string BaseSchema,
        string Overlay12,
        string Overlay13,
        string GeneratedSchema12,
        string GeneratedSchema13);

    public enum SchemaInput
    {
        BaseSchema,
        Overlay12,
        Overlay13,
    }
}
