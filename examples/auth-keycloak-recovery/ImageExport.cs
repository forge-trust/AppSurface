using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using ForgeTrust.AppSurface.Auth.Keycloak;
using static AlpineRecovery.RetentionStore;

namespace AlpineRecovery;

/// <summary>
/// Match an independently pinned single-image OCI export to the retained inspection. Never extract,
/// load, execute or treat this graph check as a new live inspection.
/// </summary>
internal static class ImageExport
{
    private const string Blobs = "blobs/sha256/";
    private const string ManifestType = "application/vnd.oci.image.manifest.v1+json";

    internal static async Task<string[]> CheckAsync(string archive, KeycloakInspectionImage expected,
        CancellationToken token)
    {
        Require(OciDigest(expected.ManifestDigest) && OciDigest(expected.ConfigDigest)
            && expected.DiffIds.Length is > 0 and <= 64 && expected.DiffIds.All(OciDigest));
        using var file = File.OpenRead(archive);
        var layers = await ReadGraphAsync(file, expected, token);
        file.Position = 0;
        await VerifyDiffIdsAsync(file, layers, expected, token);
        return layers;
    }

    private static async Task<string[]> ReadGraphAsync(FileStream file, KeycloakInspectionImage expected,
        CancellationToken token)
    {
        var metadata = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var blobs = new Dictionary<string, long>(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.Ordinal);
        using (var tar = new TarReader(file, leaveOpen: true))
        {
            while (await tar.GetNextEntryAsync(cancellationToken: token) is { } entry)
            {
                var name = entry.Name;
                Require(names.Add(name) && names.Count <= 72);
                if (entry.EntryType == TarEntryType.Directory)
                {
                    Require(name is "blobs" or "blobs/" or "blobs/sha256" or "blobs/sha256/");
                    continue;
                }
                Require(entry.EntryType == TarEntryType.RegularFile && entry.Length is > 0 and <= ObjectLimit);
                if (name is "oci-layout" or "index.json" or "manifest.json")
                {
                    metadata.Add(name, Json(entry));
                    continue;
                }

                Require(name.StartsWith(Blobs, StringComparison.Ordinal) && Digest(name[Blobs.Length..]));
                var digest = "sha256:" + name[Blobs.Length..];
                blobs.Add(digest, entry.Length);
                if (digest == expected.ManifestDigest || digest == expected.ConfigDigest)
                    metadata.Add(digest, Json(entry, digest));
                else
                    Require(digest == "sha256:" + Convert.ToHexStringLower(
                        await SHA256.HashDataAsync(entry.DataStream!, token)));
            }
        }

        return CheckDescriptors(metadata, blobs, expected);
    }

    private static async Task VerifyDiffIdsAsync(FileStream file, string[] layers, KeycloakInspectionImage expected,
        CancellationToken token)
    {
        using var reader = new TarReader(file, leaveOpen: true);
        var expanded = new Dictionary<string, string>(StringComparer.Ordinal);
        long budget = 4L << 30;
        var buffer = new byte[81920];
        while (await reader.GetNextEntryAsync(cancellationToken: token) is { } entry)
        {
            if (!entry.Name.StartsWith(Blobs, StringComparison.Ordinal))
                continue;
            var digest = "sha256:" + entry.Name[Blobs.Length..];
            if (!layers.Contains(digest))
                continue;
            using var gzip = new GZipStream(entry.DataStream!, CompressionMode.Decompress, leaveOpen: true);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long length = 0;
            int count;
            while ((count = await gzip.ReadAsync(buffer, token)) != 0)
            {
                budget -= count;
                length += count;
                Require(budget >= 0 && length <= 2L << 30);
                hash.AppendData(buffer, 0, count);
            }
            expanded.Add(digest, "sha256:" + Convert.ToHexStringLower(hash.GetHashAndReset()));
        }
        Require(layers.Select(layer => expanded[layer]).SequenceEqual(expected.DiffIds));
    }

    private static string[] CheckDescriptors(Dictionary<string, JsonElement> metadata,
        Dictionary<string, long> blobs, KeycloakInspectionImage expected)
    {
        Require(metadata["oci-layout"].GetProperty("imageLayoutVersion").GetString() == "1.0.0");
        var index = metadata["index.json"];
        Require(index.GetProperty("schemaVersion").GetInt32() == 2);
        var selected = index.GetProperty("manifests").EnumerateArray().Single();
        Require(Descriptor(selected, ManifestType) == expected.ManifestDigest);
        if (selected.TryGetProperty("platform", out var platform))
            Require(Platform(platform) == expected.Platform);

        var manifest = metadata[expected.ManifestDigest];
        Require(manifest.GetProperty("schemaVersion").GetInt32() == 2
            && manifest.GetProperty("mediaType").GetString() == ManifestType
            && Descriptor(manifest.GetProperty("config"), "application/vnd.oci.image.config.v1+json") == expected.ConfigDigest);
        var config = metadata[expected.ConfigDigest];
        var root = config.GetProperty("rootfs");
        Require(Platform(config) == expected.Platform && root.GetProperty("type").GetString() == "layers"
            && root.GetProperty("diff_ids").EnumerateArray().Select(id => id.GetString()).SequenceEqual(expected.DiffIds));
        var layers = manifest.GetProperty("layers").EnumerateArray()
            .Select(layer => Descriptor(layer, "application/vnd.oci.image.layer.v1.tar+gzip")).ToArray();
        Require(layers.Length == expected.DiffIds.Length && blobs.Count == layers.Distinct().Count() + 2);
        if (metadata.TryGetValue("manifest.json", out var legacy))
        {
            var image = legacy.EnumerateArray().Single();
            Require(image.GetProperty("Config").GetString() == Blobs + expected.ConfigDigest[7..]
                && image.GetProperty("Layers").EnumerateArray().Select(x => x.GetString())
                    .SequenceEqual(layers.Select(x => Blobs + x[7..])));
        }
        return layers;

        string Descriptor(JsonElement descriptor, string type)
        {
            var id = descriptor.GetProperty("digest").GetString()!;
            Require(descriptor.GetProperty("mediaType").GetString() == type
                && descriptor.GetProperty("size").GetInt64() == blobs[id]);
            return id;
        }
    }

    private static string Platform(JsonElement element) =>
        element.GetProperty("os").GetString() + "/" + element.GetProperty("architecture").GetString();

    private static bool OciDigest(string value) =>
        value.StartsWith("sha256:", StringComparison.Ordinal) && Digest(value[7..]);

    private static JsonElement Json(TarEntry entry, string? digest = null)
    {
        Require(entry.Length <= 1 << 20);
        var bytes = new byte[entry.Length];
        entry.DataStream!.ReadExactly(bytes);
        Require(digest is null || digest == "sha256:" + Hash(bytes));
        return Parse(bytes);
    }
}
