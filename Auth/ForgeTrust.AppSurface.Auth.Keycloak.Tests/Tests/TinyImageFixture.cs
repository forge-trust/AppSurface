using System.Collections.Immutable;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ForgeTrust.AppSurface.Auth.Keycloak;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Auth.Keycloak.Tests.Tests;

/// <summary>
/// Small real OCI fixture for capture, materialization, and inspection seam tests.
/// Every declared material is host-bound to a file under <see cref="Root"/>.
/// </summary>
internal sealed class TinyImageFixture : IDisposable
{
    private readonly string root;

    private TinyImageFixture(
        string root,
        KeycloakSecurityRecipe recipe,
        KeycloakMaterialTrustPolicy policy,
        KeycloakCaptureInputs bindings,
        KeycloakImageIdentity image,
        ImmutableDictionary<string, string> materialPaths,
        ImmutableArray<Layer> layers)
    {
        (this.root, Recipe, Policy, Bindings, Image, MaterialPaths) = (root, recipe, policy, bindings, image, materialPaths);
        Layers = layers;
    }

    internal string Root => root;
    internal KeycloakSecurityRecipe Recipe { get; }
    internal KeycloakMaterialTrustPolicy Policy { get; }
    internal KeycloakCaptureInputs Bindings { get; }
    internal KeycloakImageIdentity Image { get; }
    internal KeycloakInspectionImage InspectionImage => new(Image.PlatformManifest, Image.ConfigDigest!, Image.Platform, Image.DiffIds);
    internal string ArchivePath => MaterialPaths[Image.ArchiveMaterialId!];
    internal ImmutableDictionary<string, string> MaterialPaths { get; }
    internal IReadOnlyList<Layer> Layers { get; }

    /// <summary>Creates a tiny OCI image, placing any supplied prefix layers before the generated test layer.</summary>
    /// <param name="includeOutside">Whether to include the generated outside-application baseline files.</param>
    /// <param name="runtimeFiles">Optional generated root-owned files for runtime database and payload checks.</param>
    /// <param name="architecture">The OCI platform architecture.</param>
    /// <param name="prefix">Optional ordered layers placed before the generated test layer.</param>
    /// <param name="runtimeDirectories">Write each runtime parent as a real root-owned directory in the base.</param>
    internal static TinyImageFixture Create(bool includeOutside = false,
        IReadOnlyDictionary<string, byte[]>? runtimeFiles = null, string architecture = "amd64",
        IReadOnlyList<Layer>? prefix = null, bool runtimeDirectories = false)
    {
        var root = TestPathUtils.PathUnder(KeycloakSecurity.PrivateTemporaryRoot(), "keycloak-tiny-image-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var layerTar = LayerTar(includeOutside, runtimeFiles, runtimeDirectories);
            var layerDiffId = Sha256(layerTar);
            var layerGzip = Gzip(layerTar);
            var layers = (prefix ?? Array.Empty<Layer>()).Append(new Layer(layerGzip, layerDiffId)).ToImmutableArray();
            var layerDigests = layers.Select(layer => Sha256(layer.Compressed)).ToImmutableArray();
            var layerDiffIds = layers.Select(layer => layer.DiffId).ToImmutableArray();
            var config = JsonBytes(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("architecture", architecture); writer.WriteString("os", "linux");
                writer.WritePropertyName("config"); writer.WriteStartObject();
                writer.WriteString("User", "1000:0");
                writer.WritePropertyName("Entrypoint"); writer.WriteStartArray(); writer.WriteStringValue("/opt/keycloak/bin/kc.sh"); writer.WriteEndArray();
                writer.WritePropertyName("Env"); writer.WriteStartArray(); writer.WriteStringValue("KC_RUN_IN_CONTAINER=true"); writer.WriteEndArray();
                writer.WriteEndObject();
                writer.WritePropertyName("rootfs"); writer.WriteStartObject(); writer.WriteString("type", "layers"); writer.WritePropertyName("diff_ids"); writer.WriteStartArray(); foreach (var diffId in layerDiffIds) writer.WriteStringValue(diffId); writer.WriteEndArray(); writer.WriteEndObject();
                writer.WritePropertyName("history"); writer.WriteStartArray(); writer.WriteEndArray();
                writer.WriteEndObject();
            });
            var configDigest = Sha256(config);
            var manifest = JsonBytes(writer =>
            {
                writer.WriteStartObject(); writer.WriteNumber("schemaVersion", 2); writer.WriteString("mediaType", "application/vnd.oci.image.manifest.v1+json");
                writer.WritePropertyName("config"); Descriptor(writer, "application/vnd.oci.image.config.v1+json", configDigest, config.Length);
                writer.WritePropertyName("layers"); writer.WriteStartArray();
                for (var layerIndex = 0; layerIndex < layers.Length; layerIndex++)
                    Descriptor(writer, "application/vnd.oci.image.layer.v1.tar+gzip", layerDigests[layerIndex], layers[layerIndex].Compressed.Length);
                writer.WriteEndArray();
                writer.WriteEndObject();
            });
            var manifestDigest = Sha256(manifest);
            var index = JsonBytes(writer =>
            {
                writer.WriteStartObject(); writer.WriteNumber("schemaVersion", 2); writer.WriteString("mediaType", "application/vnd.oci.image.index.v1+json");
                writer.WritePropertyName("manifests"); writer.WriteStartArray();
                writer.WriteStartObject(); writer.WriteString("mediaType", "application/vnd.oci.image.manifest.v1+json"); writer.WriteString("digest", manifestDigest); writer.WriteNumber("size", manifest.Length);
                writer.WritePropertyName("platform"); writer.WriteStartObject(); writer.WriteString("architecture", architecture); writer.WriteString("os", "linux"); writer.WriteEndObject(); writer.WriteEndObject();
                writer.WriteEndArray(); writer.WriteEndObject();
            });
            var indexDigest = Sha256(index);
            var layout = Encoding.UTF8.GetBytes("{\"imageLayoutVersion\":\"1.0.0\"}");
            var archive = OuterArchive(layout, index, manifest, config, layers, layerDigests, configDigest, manifestDigest);

            var image = KeycloakImageIdentity.Create(indexDigest, manifestDigest, "linux/" + architecture) with
            {
                IndexMaterialId = "index",
                ArchiveMaterialId = "archive-bytes",
                ConfigDigest = configDigest,
                DiffIds = layerDiffIds
            };
            var frontend = new OciIdentity("frontend", indexDigest) with
            {
                Id = "frontend",
                Platform = "linux/" + architecture,
                ArchiveMaterialId = "frontend-bytes",
                PlatformManifestDigest = manifestDigest,
                ConfigDigest = configDigest,
                IndexMaterialId = "frontend-index",
                DiffIds = layerDiffIds
            };
            var baseRecipe = TestRecipes.Recipe(KeycloakRecipeMode.ThemeOnly, []) with
            {
                SourceImage = image,
                RuntimeFrontendOciIdentities = [frontend]
            };
            var bytesById = baseRecipe.MaterialReferences.ToImmutableDictionary(
                material => material.Id,
                material => material.Id switch
                {
                    "index" or "frontend-index" => index,
                    "archive-bytes" or "frontend-bytes" => archive,
                    _ => Encoding.UTF8.GetBytes(material.Id)
                }, StringComparer.Ordinal);
            var recipe = baseRecipe with
            {
                CapturedHostInputs = bytesById.Keys.ToImmutableArray(),
                MaterialReferences = baseRecipe.MaterialReferences.Select(material => material with
                {
                    ExactHttpsUri = string.Empty,
                    Sha256 = Hex(bytesById[material.Id]),
                    MaxBytes = bytesById[material.Id].LongLength,
                    CapturedHostInput = true
                }).ToImmutableArray()
            };
            var materialPaths = bytesById.ToImmutableDictionary(
                item => item.Key,
                item => TestPathUtils.PathUnder(root, item.Key), StringComparer.Ordinal);
            foreach (var item in bytesById) File.WriteAllBytes(materialPaths[item.Key], item.Value);
            var policy = TestRecipes.Policy(false) with
            {
                MaterialSha256ByIdentity = recipe.MaterialReferences.ToImmutableDictionary(x => x.Id, x => x.Sha256, StringComparer.Ordinal)
            };
            var bindings = KeycloakCaptureInputs.Create(
                KeycloakSecurity.Hash(KeycloakCanonicalJson.Write(recipe)),
                recipe.MaterialReferences.Select(material => new KeycloakLocalInputBinding(material.Id, materialPaths[material.Id], material.Sha256, material.MaxBytes)));
            return new(root, recipe, policy, bindings, image, materialPaths, layers);
        }
        catch { try { Directory.Delete(root, true); } catch { } throw; }
    }

    public void Dispose() { try { Directory.Delete(root, true); } catch (DirectoryNotFoundException) { } }

    /// <summary>A compressed Ustar layer and its uncompressed OCI diff ID.</summary>
    internal sealed record Layer(byte[] Compressed, string DiffId)
    {
        /// <summary>Writes a Ustar layer while computing its uncompressed SHA-256 diff ID as bytes stream through gzip.</summary>
        internal static Layer Create(Action<TarWriter> write)
        {
            ArgumentNullException.ThrowIfNull(write);
            using var compressed = new MemoryStream();
            using var sha256 = SHA256.Create();
            string diffId;
            using (var gzip = new GZipStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
            {
                using var hashingStream = new CryptoStream(gzip, sha256, CryptoStreamMode.Write, leaveOpen: true);
                using (var writer = new TarWriter(hashingStream, TarEntryFormat.Ustar, leaveOpen: true)) write(writer);
                hashingStream.FlushFinalBlock();
                diffId = "sha256:" + Convert.ToHexStringLower(sha256.Hash!);
            }
            return new(compressed.ToArray(), diffId);
        }
    }

    private static byte[] LayerTar(bool includeOutside, IReadOnlyDictionary<string, byte[]>? runtimeFiles, bool runtimeDirectories)
    {
        using var output = new MemoryStream();
        using (var writer = new TarWriter(output, TarEntryFormat.Pax, leaveOpen: true))
        {
            if (runtimeDirectories && runtimeFiles is not null)
                foreach (var directory in runtimeFiles.Keys.SelectMany(OciReader.Ancestors).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
                    writer.WriteEntry(new PaxTarEntry(TarEntryType.Directory, directory)
                    {
                        Mode = (UnixFileMode)493,
                        ModificationTime = DateTimeOffset.UnixEpoch
                    });
            foreach (var file in runtimeFiles ?? new Dictionary<string, byte[]>())
                writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, file.Key)
                {
                    DataStream = new MemoryStream(file.Value),
                    ModificationTime = DateTimeOffset.UnixEpoch,
                    Mode = (UnixFileMode)420,
                    Uid = 0,
                    Gid = 0
                });
            if (includeOutside)
            {
                DirectoryEntry(writer, "etc");
                FileEntry(writer, "etc/reviewed.txt", Encoding.UTF8.GetBytes("baseline outside app\n"));
                writer.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "etc/reviewed-link") { LinkName = "reviewed.txt", Mode = (UnixFileMode)511, ModificationTime = DateTimeOffset.UnixEpoch });
            }
            DirectoryEntry(writer, "opt"); DirectoryEntry(writer, "opt/keycloak"); DirectoryEntry(writer, "opt/keycloak/bin");
            DirectoryEntry(writer, "opt/keycloak/themes"); DirectoryEntry(writer, "opt/keycloak/themes/keycloak.v2"); DirectoryEntry(writer, "opt/keycloak/themes/keycloak.v2/login");
            FileEntry(writer, "opt/keycloak/bin/kc.sh", Encoding.UTF8.GetBytes("#!/bin/sh\n"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            FileEntry(writer, "opt/keycloak/themes/keycloak.v2/login/login.ftl", Encoding.UTF8.GetBytes("tiny-theme\n"), UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        }
        return output.ToArray();
    }

    private static byte[] OuterArchive(byte[] layout, byte[] index, byte[] manifest, byte[] config,
        IReadOnlyList<Layer> layers, IReadOnlyList<string> layerDigests, string configDigest, string manifestDigest)
    {
        using var output = new MemoryStream();
        using (var writer = new TarWriter(output, TarEntryFormat.Pax, leaveOpen: true))
        {
            FileEntry(writer, "oci-layout", layout); FileEntry(writer, "index.json", index);
            FileEntry(writer, "blobs/sha256/" + manifestDigest[7..], manifest); FileEntry(writer, "blobs/sha256/" + configDigest[7..], config);
            var writtenLayerDigests = new HashSet<string>(StringComparer.Ordinal);
            for (var layerIndex = 0; layerIndex < layers.Count; layerIndex++)
                if (writtenLayerDigests.Add(layerDigests[layerIndex]))
                    FileEntry(writer, "blobs/sha256/" + layerDigests[layerIndex][7..], layers[layerIndex].Compressed);
        }
        return output.ToArray();
    }

    private static void Descriptor(Utf8JsonWriter writer, string mediaType, string digest, int size)
    {
        writer.WriteStartObject(); writer.WriteString("mediaType", mediaType); writer.WriteString("digest", digest); writer.WriteNumber("size", size); writer.WriteEndObject();
    }

    private static byte[] JsonBytes(Action<Utf8JsonWriter> write)
    {
        using var output = new MemoryStream(); using (var writer = new Utf8JsonWriter(output)) { write(writer); writer.Flush(); }
        return output.ToArray();
    }

    private static void DirectoryEntry(TarWriter writer, string path)
        => writer.WriteEntry(new PaxTarEntry(TarEntryType.Directory, path) { ModificationTime = DateTimeOffset.UnixEpoch, Mode = (UnixFileMode)493, Uid = 1000, Gid = 0 });

    private static void FileEntry(TarWriter writer, string path, byte[] bytes, UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead)
        => writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, path) { DataStream = new MemoryStream(bytes), ModificationTime = DateTimeOffset.UnixEpoch, Mode = mode, Uid = 1000, Gid = 0 });

    private static byte[] Gzip(byte[] bytes) { using var output = new MemoryStream(); using (var gzip = new GZipStream(output, CompressionLevel.SmallestSize, leaveOpen: true)) gzip.Write(bytes); return output.ToArray(); }
    private static string Sha256(byte[] bytes) => "sha256:" + Hex(bytes);
    private static string Hex(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
}
