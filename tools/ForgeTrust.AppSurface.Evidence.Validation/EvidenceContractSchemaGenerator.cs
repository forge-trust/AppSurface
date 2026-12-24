using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ForgeTrust.AppSurface.Core;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Composes and verifies the checked-in standalone Evidence Contracts schemas.</summary>
internal static class EvidenceContractSchemaGenerator
{
    private static readonly JsonSerializerOptions IndentedJsonOptions = new() { WriteIndented = true, NewLine = "\n" };
    private static readonly JsonDocumentOptions UniquePropertyOptions = new() { AllowDuplicateProperties = false };

    /// <summary>Writes the generated 1.2 and 1.3 schemas from the 1.1 schema and their checked-in overlays.</summary>
    /// <param name="repositoryRoot">The AppSurface repository root.</param>
    internal static void Generate(string repositoryRoot)
    {
        var paths = GetPaths(repositoryRoot);
        foreach (var generated in Compose(paths.BaseSchema, paths.Versions))
        {
            WriteGeneratedSchema(generated.Path, generated.Contents);
        }
    }

    /// <summary>Returns whether the checked-in 1.2 and 1.3 schemas match their generated UTF-8 bytes.</summary>
    /// <param name="repositoryRoot">The AppSurface repository root.</param>
    internal static bool IsCurrent(string repositoryRoot)
    {
        var paths = GetPaths(repositoryRoot);
        var isCurrent = true;
        foreach (var generated in Compose(paths.BaseSchema, paths.Versions))
        {
            if (!IsCurrent(generated.Path, generated.Contents))
            {
                isCurrent = false;
            }
        }

        return isCurrent;
    }

    private static void WriteGeneratedSchema(string path, byte[] generated)
    {
        try
        {
            WriteAtomically(path, generated);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new EvidenceContractSchemaException($"Could not write generated schema '{Path.GetFileName(path)}'.");
        }
    }

    private static bool IsCurrent(string path, byte[] generated)
    {
        try
        {
            return generated.AsSpan().SequenceEqual(File.ReadAllBytes(path));
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new EvidenceContractSchemaException($"Could not read generated schema '{Path.GetFileName(path)}'.");
        }
    }

    private static GeneratedSchema[] Compose(string baseSchemaPath, IReadOnlyList<SchemaVersion> versions)
    {
        var schema = ReadBaseSchema(ReadSchemaInput(baseSchemaPath));
        var generated = new GeneratedSchema[versions.Count];
        for (var index = 0; index < versions.Count; index++)
        {
            var version = versions[index];
            ApplyOverlay(schema, version.OverlayPath, version.Version);
            generated[index] = new(version.GeneratedPath, Serialize(schema));
        }

        return generated;
    }

    private static void ApplyOverlay(JsonNode schema, string overlayPath, string version)
    {
        var overlay = ReadJson(ReadSchemaInput(overlayPath), $"{version} overlay");
        if (overlay.ValueKind != JsonValueKind.Array)
        {
            throw new EvidenceContractSchemaException($"The {version} overlay must be a JSON array.");
        }

        var operationNumber = 0;
        foreach (var operation in overlay.EnumerateArray())
        {
            operationNumber++;
            try
            {
                Apply(schema, ReadOperation(operation));
            }
            catch (EvidenceContractSchemaException exception)
            {
                throw new EvidenceContractSchemaException($"The {version} overlay operation {operationNumber}: {exception.Message}");
            }
        }
    }

    private static byte[] Serialize(JsonNode schema) => Encoding.UTF8.GetBytes(schema.ToJsonString(IndentedJsonOptions) + "\n");

    private static JsonNode ReadBaseSchema(ReadOnlySpan<byte> bytes)
    {
        ValidateUnicode(ReadJson(bytes, "1.1 schema"), "The 1.1 schema");
        try
        {
            return JsonNode.Parse(bytes, documentOptions: UniquePropertyOptions)
                ?? throw new EvidenceContractSchemaException("The 1.1 schema must contain a JSON value.");
        }
        catch (JsonException)
        {
            throw new EvidenceContractSchemaException("The 1.1 schema contains duplicate JSON property names.");
        }
    }

    private static JsonObject ReadOperation(JsonElement operation)
    {
        if (operation.ValueKind != JsonValueKind.Object)
        {
            throw new EvidenceContractSchemaException("each operation must be a JSON object.");
        }

        ValidateUnicode(operation, "operation");
        try
        {
            return JsonNode.Parse(operation.GetRawText(), documentOptions: UniquePropertyOptions)!.AsObject();
        }
        catch (JsonException)
        {
            throw new EvidenceContractSchemaException("operation contains duplicate JSON property names.");
        }
    }

    private static JsonElement ReadJson(ReadOnlySpan<byte> bytes, string input)
    {
        try
        {
            return JsonElement.Parse(bytes);
        }
        catch (JsonException)
        {
            throw new EvidenceContractSchemaException($"The {input} is not valid JSON.");
        }
    }

    private static byte[] ReadSchemaInput(string path)
    {
        try
        {
            return File.ReadAllBytes(path);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new EvidenceContractSchemaException($"Required schema input '{Path.GetFileName(path)}' was not found.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new EvidenceContractSchemaException($"Could not read schema input '{Path.GetFileName(path)}'.");
        }
    }

    private static void ValidateUnicode(JsonElement element, string input)
    {
        try
        {
            DecodeStrings(element);
        }
        catch (InvalidOperationException)
        {
            throw new EvidenceContractSchemaException($"{input} contains invalid Unicode in a property name or string value.");
        }

        // System.Text.Json decodes names and string values on access. Do that before applying any operation.
        static void DecodeStrings(JsonElement value)
        {
            switch (value.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var property in value.EnumerateObject())
                    {
                        _ = property.Name;
                        DecodeStrings(property.Value);
                    }
                    break;
                case JsonValueKind.Array:
                    foreach (var item in value.EnumerateArray())
                    {
                        DecodeStrings(item);
                    }
                    break;
                case JsonValueKind.String:
                    _ = value.GetString();
                    break;
            }
        }
    }

    private static void Apply(JsonNode root, JsonObject operation)
    {
        var operationName = RequiredString(operation, "op");
        if (operationName is not ("add" or "replace" or "remove"))
        {
            throw new EvidenceContractSchemaException("op must be add, replace, or remove.");
        }

        var pointer = RequiredString(operation, "path");
        var segments = ParsePointer(pointer);
        var parent = ResolveParent(root, segments);
        var key = segments[^1];

        if (parent is JsonObject properties)
        {
            ApplyObjectOperation(properties, key, operationName, operation);
            return;
        }

        if (parent is JsonArray values && operationName == "add" && key == "-")
        {
            values.Add(RequiredValue(operation));
            return;
        }

        throw new EvidenceContractSchemaException("path must select an object property or append to an array with '-'.");
    }

    private static void ApplyObjectOperation(JsonObject parent, string key, string operationName, JsonObject operation)
    {
        switch (operationName)
        {
            case "add" when parent.ContainsKey(key):
                throw new EvidenceContractSchemaException("add cannot target an existing property.");
            case "add":
                parent.Add(key, RequiredValue(operation));
                break;
            case "replace" when !parent.ContainsKey(key):
                throw new EvidenceContractSchemaException("replace requires an existing target property.");
            case "replace":
                parent[key] = RequiredValue(operation);
                break;
            case "remove" when parent.Remove(key):
                break;
            default:
                throw new EvidenceContractSchemaException("remove requires an existing target property.");
        }
    }

    private static JsonNode? RequiredValue(JsonObject operation) =>
        operation.TryGetPropertyValue("value", out var value)
            ? value?.DeepClone()
            : throw new EvidenceContractSchemaException("value is required.");

    private static string RequiredString(JsonObject operation, string propertyName)
    {
        if (!operation.TryGetPropertyValue(propertyName, out var node))
        {
            throw new EvidenceContractSchemaException($"{propertyName} is required.");
        }

        if (node is not JsonValue value || !value.TryGetValue<string>(out var text) || text is null)
        {
            throw new EvidenceContractSchemaException($"{propertyName} must be a string.");
        }

        return text;
    }

    private static string[] ParsePointer(string pointer)
    {
        if (!pointer.StartsWith('/'))
        {
            throw new EvidenceContractSchemaException("path must be an absolute JSON Pointer beginning with '/'.");
        }

        var segments = pointer[1..].Split('/');
        if (segments[^1].Length == 0)
        {
            throw new EvidenceContractSchemaException("path must end with a nonempty property name.");
        }

        return Array.ConvertAll(segments, DecodePointerSegment);
    }

    private static string DecodePointerSegment(string segment)
    {
        for (var escape = segment.IndexOf('~'); escape >= 0; escape = segment.IndexOf('~', escape + 2))
        {
            if (escape + 1 == segment.Length || segment[escape + 1] is not ('0' or '1'))
            {
                throw new EvidenceContractSchemaException("path contains an invalid JSON Pointer escape. Use '~0' for '~' and '~1' for '/'.");
            }
        }

        return segment.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
    }

    private static JsonNode ResolveParent(JsonNode root, IReadOnlyList<string> segments)
    {
        var current = root;
        for (var index = 0; index < segments.Count - 1; index++)
        {
            if (current is not JsonObject properties || !properties.TryGetPropertyValue(segments[index], out var child)
                || child is null)
            {
                throw new EvidenceContractSchemaException("path references a missing parent property.");
            }

            current = child;
        }

        return current;
    }

    private static (string BaseSchema, SchemaVersion[] Versions) GetPaths(string repositoryRoot)
    {
        var root = Path.GetFullPath(repositoryRoot);
        var contracts = PathUtils.PathUnder(root, "Evidence", "ForgeTrust.AppSurface.Evidence.Contracts");
        return (
            PathUtils.PathUnder(contracts, "schemas", "evidence-contracts-1.1.schema.json"),
            [
                new("1.2",
                    PathUtils.PathUnder(contracts, "schema-generation", "evidence-contracts-1.2.overlay.json"),
                    PathUtils.PathUnder(contracts, "schemas", "evidence-contracts-1.2.schema.json")),
                new("1.3",
                    PathUtils.PathUnder(contracts, "schema-generation", "evidence-contracts-1.3.overlay.json"),
                    PathUtils.PathUnder(contracts, "schemas", "evidence-contracts-1.3.schema.json")),
            ]);
    }

    private readonly record struct SchemaVersion(string Version, string OverlayPath, string GeneratedPath);

    private readonly record struct GeneratedSchema(string Path, byte[] Contents);

    private static void WriteAtomically(string destination, byte[] contents)
    {
        var directory = Path.GetDirectoryName(destination)
            ?? throw new InvalidOperationException("The generated Evidence Contracts schema must have a parent directory.");
        var temporary = PathUtils.PathUnder(directory,
            Path.GetFileName(destination) + "." + Guid.NewGuid().ToString("N") + ".tmp");

        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(contents);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporary, destination, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }
}

/// <summary>A schema maintenance failure whose message can identify a file or an overlay operation.</summary>
internal sealed class EvidenceContractSchemaException : Exception
{
    /// <summary>Creates a diagnostic suitable for command output without including schema input values.</summary>
    internal EvidenceContractSchemaException(string message) : base(message) { }
}
