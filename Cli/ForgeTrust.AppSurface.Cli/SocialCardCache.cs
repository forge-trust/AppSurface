using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ForgeTrust.AppSurface.Core;
using ForgeTrust.RazorWire.Cli;
using Microsoft.Extensions.Logging;

namespace ForgeTrust.AppSurface.Cli;

/// <summary>
/// Keeps one atomic snapshot per source, size, browser and renderer build. Its input manifest contains
/// the response hashes of the HTML and every resource actually served to the isolated page.
/// </summary>
internal sealed class SocialCardCache(string root, CardResources resources, ILogger logger)
{
    private sealed record Snapshot(string Key, Dictionary<string, string> Inputs, byte[] Png, string Digest);

    // Bind the dependency list to the PNG so a damaged but parseable manifest cannot silently
    // omit inputs. This is an integrity check for a local build cache, not a trust boundary.
    private static string Digest(string key, Dictionary<string, string> inputs, byte[] png)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(new { key, inputs }));
        hash.AppendData(png);
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    /// <summary>Verifies a candidate against the current app, or captures and replaces the snapshot.</summary>
    internal async Task<byte[]> GetOrCaptureAsync(
        ExportCardJob job,
        string browserVersion,
        Func<Dictionary<string, string>, Task<(byte[] Png, bool Cacheable)>> capture,
        CancellationToken token)
    {
        var identity = JsonSerializer.Serialize(new
        {
            job.Source,
            job.Width,
            job.Height,
            browserVersion,
            // Replaying app-relative input keys against a different origin can hide
            // absolute references that the new capture would have refused.
            AppBase = resources.Resolve("/").AbsoluteUri,
            Renderer = typeof(SocialCardCache).Module.ModuleVersionId
        });
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        var path = PathUtils.PathUnder(root, key + ".json");
        try
        {
            ExportOutputPathGuards.ValidateWritableArtifactPath(root, path, "social card cache", job.Image, "read");
        }
        catch (ExportValidationException)
        {
            logger.LogWarning("Skipping unsafe social card cache path for {Image}.", job.Image);
            return (await capture(new Dictionary<string, string>(StringComparer.Ordinal))).Png;
        }

        if (File.Exists(path))
        {
            try
            {
                var snapshot = JsonSerializer.Deserialize<Snapshot>(await File.ReadAllBytesAsync(path, token));
                if (snapshot is { Inputs: not null, Png: not null } && snapshot.Key == key
                    && snapshot.Inputs.ContainsKey(resources.Route(resources.Resolve(job.Source)))
                    && Digest(key, snapshot.Inputs, snapshot.Png) == snapshot.Digest
                    && ExportCardPng.IsValid(snapshot.Png, job.Width, job.Height)
                    && await MatchesAsync(snapshot.Inputs, token))
                {
                    logger.LogInformation("Reusing verified social card {Image}.", job.Image);
                    return snapshot.Png;
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or HttpRequestException or InvalidOperationException or UriFormatException)
            {
                logger.LogDebug(ex, "Unable to verify cached card {Image}. Rendering again.", job.Image);
            }
        }

        var inputs = new Dictionary<string, string>(StringComparer.Ordinal);
        var (png, cacheable) = await capture(inputs);
        if (cacheable && ExportCardPng.IsValid(png, job.Width, job.Height))
        {
            var snapshot = new Snapshot(key, inputs, png, Digest(key, inputs, png));
            try
            {
                await SaveAsync(path, job.Image, snapshot, token);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ExportValidationException)
            {
                logger.LogWarning("Unable to save social card cache for {Image}: {Reason}", job.Image, ex.Message);
            }
        }

        return png;
    }

    /// <summary>Publishes a complete cache entry atomically. A write conflict leaves the captured PNG usable.</summary>
    private async Task SaveAsync(string path, string image, Snapshot snapshot, CancellationToken token)
    {
        var temp = PathUtils.PathUnder(root, $"{Guid.NewGuid():N}.tmp");
        ExportOutputPathGuards.EnsureWritableArtifactParent(root, temp, "social card cache", image);
        try
        {
            await using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await JsonSerializer.SerializeAsync(file, snapshot, cancellationToken: token);
            }

            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    /// <summary>Rechecks inputs at their app-relative URLs, including imports, fonts and background images.</summary>
    private async Task<bool> MatchesAsync(Dictionary<string, string> inputs, CancellationToken token)
    {
        foreach (var (route, expected) in inputs)
        {
            if (!route.StartsWith('/') || (await resources.ReadAsync(resources.Resolve(route), token)).Fingerprint != expected)
            {
                return false;
            }
        }

        return true;
    }
}
