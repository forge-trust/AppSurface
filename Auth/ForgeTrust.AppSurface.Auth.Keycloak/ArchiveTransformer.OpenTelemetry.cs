using System.IO.Compression;

namespace ForgeTrust.AppSurface.Auth.Keycloak;

/// <summary>Independent SHA-256 identities for the source, downloaded replacement and locally repaired API.</summary>
/// <remarks>Pass this result directly to supervised binding after inspecting the captured derived material.</remarks>
internal sealed record OpenTelemetryApiRepair(string OriginalSha256, string PristineSha256, string DerivedSha256);

internal static partial class ArchiveTransformer
{
    private const string ConfigUtil = "io/opentelemetry/api/internal/ConfigUtil.class";
    private const string InstrumentationUtil = "io/opentelemetry/api/internal/InstrumentationUtil.class";
    private const string Propagator = "io/opentelemetry/api/trace/propagation/W3CTraceContextPropagator.class";

    /// <summary>Prepares the single reviewed OpenTelemetry API repair before host material approval.</summary>
    /// <remarks>
    /// Both inputs must be unsigned JARs in caller-owned writable staging, pinned by independent lowercase
    /// SHA-256 values. Only the two named internal classes come from 1.62.0. The 1.67.0 JAR owns every
    /// other entry including the propagator and metadata. The returned derived digest identifies a new local material,
    /// never the pristine download. The caller supplies an absent output and the enclosing operation deadline.
    /// </remarks>
    internal static async Task<OpenTelemetryApiRepair> RepairOpenTelemetryApiAsync(
        (string Path, string Sha256) source, (string Path, string Sha256) replacement,
        string output, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Require(!Path.Exists(output), "Destination must be absent");
        Require(source.Sha256 != replacement.Sha256, "The original and pristine API must be distinct");
        using var disk = TemporaryDiskBudget.BeginInvocation();
        var bounds = new ArchiveBounds(MaxInputBytes: 8 << 20, MaxEntryBytes: 1 << 20,
            MaxExpandedBytes: 32 << 20, MaxOutputBytes: 8 << 20, MaxEntries: 4096);
        var stage = CreateTemporaryPath(output);
        var original = await CopyVerifiedAsync(source.Path, source.Sha256, bounds, token).ConfigureAwait(false);
        string? updated = null;
        try
        {
            updated = await CopyVerifiedAsync(replacement.Path, replacement.Sha256, bounds, token).ConfigureAwait(false);
            using var before = OpenApi(original, "1.62.0");
            using var after = OpenApi(updated, "1.67.0");
            Require(after.GetEntry(Propagator) is { Length: > 0 }, "Replacement propagator missing");
            var entries = after.Entries.ToDictionary(entry => entry.FullName, StringComparer.Ordinal);
            foreach (var name in new[] { ConfigUtil, InstrumentationUtil })
            {
                var entry = before.GetEntry(name);
                Require(entry is { Length: > 0 }, "Compatibility class missing");
                entries[name] = entry!;
            }

            Require(entries.Count <= bounds.MaxEntries, "Output inventory exceeds profile");
            // Store the repaired entries so native compressor versions cannot change a reviewed digest.
            await WriteArchiveAsync(stage, entries.Values, bounds, CompressionLevel.NoCompression, token).ConfigureAwait(false);
            using var check = OpenApi(stage, "1.67.0");
            Require(check.Entries.Count == entries.Count, "Repaired inventory differs");
            VerifyInventory(before, check, [ConfigUtil, InstrumentationUtil], bounds, token);
            VerifyInventory(after, check, entries.Keys.Where(name => name is not (ConfigUtil or InstrumentationUtil)), bounds, token);
            var digest = await HashFileAsync(stage, token).ConfigureAwait(false);
            Require(digest != source.Sha256 && digest != replacement.Sha256, "The repair must produce distinct bytes");
            token.ThrowIfCancellationRequested();
            AtomicFilePublication.Publish(stage, output);
            return new(source.Sha256, replacement.Sha256, digest);
        }
        finally
        {
            TryDelete(stage);
            TryDelete(original);
            if (updated is not null)
                TryDelete(updated);
        }

        ZipArchive OpenApi(string path, string version)
        {
            var inventory = Preflight(path, bounds, token);
            foreach (var item in inventory.Items)
            {
                Require(!item.Name.EndsWith('/') || item.Length == 0, "Nonempty archive directory");
                if (item.Name.StartsWith("META-INF/versions/", StringComparison.OrdinalIgnoreCase))
                    Require(!item.Name.EndsWith("/" + ConfigUtil, StringComparison.OrdinalIgnoreCase)
                        && !item.Name.EndsWith("/" + InstrumentationUtil, StringComparison.OrdinalIgnoreCase),
                        "Versioned compatibility class unsupported");
            }

            KeycloakSecurity.VerifyMavenIdentity(path, new("io.opentelemetry", "opentelemetry-api", version, null, "jar"));
            return ZipFile.OpenRead(path);
        }
    }
}
