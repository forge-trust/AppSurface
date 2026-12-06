using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ForgeTrust.AppSurface.Core;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Composes and verifies the checked-in standalone Evidence Contracts schemas.</summary>
internal static class EvidenceContractSchemaGenerator
{
    private static readonly JsonSerializerOptions IndentedJsonOptions = new() { WriteIndented = true };

    /// <summary>Writes the generated 1.2 schema from the 1.1 schema and its checked-in overlay.</summary>
    /// <param name="repositoryRoot">The AppSurface repository root.</param>
    internal static void Generate(string repositoryRoot)
    {
        var paths = GetPaths(repositoryRoot);
        var generated = Compose(File.ReadAllBytes(paths.BaseSchema), File.ReadAllBytes(paths.Overlay));
        WriteAtomically(paths.GeneratedSchema, generated);
    }

    /// <summary>Returns whether the checked-in 1.2 schema matches the generated UTF-8 bytes.</summary>
    /// <param name="repositoryRoot">The AppSurface repository root.</param>
    internal static bool IsCurrent(string repositoryRoot)
    {
        var paths = GetPaths(repositoryRoot);
        var generated = Compose(File.ReadAllBytes(paths.BaseSchema), File.ReadAllBytes(paths.Overlay));
        return File.Exists(paths.GeneratedSchema)
            && generated.AsSpan().SequenceEqual(File.ReadAllBytes(paths.GeneratedSchema));
    }

    private static byte[] Compose(ReadOnlySpan<byte> baseSchemaBytes, ReadOnlySpan<byte> overlayBytes)
    {
        var schema = JsonNode.Parse(baseSchemaBytes)
            ?? throw new InvalidDataException("The 1.1 Evidence Contracts schema must contain a JSON value.");
        var overlay = JsonNode.Parse(overlayBytes)?.AsArray()
            ?? throw new InvalidDataException("The 1.2 Evidence Contracts overlay must be a JSON array.");

        foreach (var operation in overlay)
        {
            Apply(schema, operation?.AsObject()
                ?? throw new InvalidDataException("The 1.2 Evidence Contracts overlay contains a null operation."));
        }

        return Encoding.UTF8.GetBytes(schema.ToJsonString(IndentedJsonOptions) + "\n");
    }

    private static void Apply(JsonNode root, JsonObject operation)
    {
        var operationName = RequiredString(operation, "op");
        var pointer = RequiredString(operation, "path");
        var segments = ParsePointer(pointer);
        var parent = ResolveParent(root, segments);
        var key = segments[^1];

        if (parent is JsonObject properties)
        {
            ApplyObjectOperation(properties, key, operationName, operation, pointer);
            return;
        }

        if (parent is JsonArray values && operationName == "add" && key == "-")
        {
            values.Add(RequiredValue(operation, pointer));
            return;
        }

        throw new InvalidDataException($"The 1.2 Evidence Contracts overlay operation is invalid at {pointer}.");
    }

    private static void ApplyObjectOperation(JsonObject parent, string key, string operationName,
        JsonObject operation, string pointer)
    {
        switch (operationName)
        {
            case "add" when !parent.ContainsKey(key):
                parent.Add(key, RequiredValue(operation, pointer));
                break;
            case "replace" when parent.ContainsKey(key):
                parent[key] = RequiredValue(operation, pointer);
                break;
            case "remove" when parent.Remove(key):
                break;
            default:
                throw new InvalidDataException($"The 1.2 Evidence Contracts overlay operation is invalid at {pointer}.");
        }
    }

    private static JsonNode RequiredValue(JsonObject operation, string pointer) =>
        operation.TryGetPropertyValue("value", out var value) && value is not null
            ? value.DeepClone()
            : throw new InvalidDataException($"The 1.2 Evidence Contracts overlay value is missing at {pointer}.");

    private static string RequiredString(JsonObject operation, string propertyName) =>
        operation[propertyName]?.GetValue<string>()
        ?? throw new InvalidDataException($"The 1.2 Evidence Contracts overlay is missing {propertyName}.");

    private static string[] ParsePointer(string pointer)
    {
        if (!pointer.StartsWith('/'))
        {
            throw new InvalidDataException("The 1.2 Evidence Contracts overlay contains a non-absolute JSON Pointer.");
        }

        var segments = pointer[1..].Split('/');
        if (segments[^1].Length == 0)
        {
            throw new InvalidDataException("The 1.2 Evidence Contracts overlay contains an empty JSON Pointer segment.");
        }

        return segments.Select(segment => segment.Replace("~1", "/", StringComparison.Ordinal)
            .Replace("~0", "~", StringComparison.Ordinal)).ToArray();
    }

    private static JsonNode ResolveParent(JsonNode root, IReadOnlyList<string> segments)
    {
        var current = root;
        for (var index = 0; index < segments.Count - 1; index++)
        {
            if (current is not JsonObject properties || !properties.TryGetPropertyValue(segments[index], out var child)
                || child is null)
            {
                throw new InvalidDataException($"The 1.2 Evidence Contracts overlay path does not exist at {segments[index]}.");
            }

            current = child;
        }

        return current;
    }

    private static (string BaseSchema, string Overlay, string GeneratedSchema) GetPaths(string repositoryRoot)
    {
        var root = Path.GetFullPath(repositoryRoot);
        var contracts = PathUtils.PathUnder(root, "Evidence", "ForgeTrust.AppSurface.Evidence.Contracts");
        return (
            PathUtils.PathUnder(contracts, "schemas", "evidence-contracts-1.1.schema.json"),
            PathUtils.PathUnder(contracts, "schema-generation", "evidence-contracts-1.2.overlay.json"),
            PathUtils.PathUnder(contracts, "schemas", "evidence-contracts-1.2.schema.json"));
    }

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
