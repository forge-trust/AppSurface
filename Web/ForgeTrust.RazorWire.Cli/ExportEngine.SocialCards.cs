using ForgeTrust.AppSurface.Core;

namespace ForgeTrust.RazorWire.Cli;

/// <summary>An app-relative HTML source and unique PNG destination at CSS pixel dimensions.</summary>
internal sealed record ExportCardJob(string Source, string Image, int Width, int Height);

/// <summary>Supplies PNG bytes for a declared card. Only the AppSurface export command installs this hook.</summary>
internal interface IExportCardRenderer
{
    /// <summary>Captures one card or supplies a verified cached rendering.</summary>
    Task<byte[]> RenderAsync(ExportCardJob job, CancellationToken cancellationToken);
}

public partial class ExportEngine
{
    /// <summary>
    /// Applies the complete card inventory to ambiguous mounted paths before validation.
    /// The normal text materializer writes the staged HTML once in either export mode.
    /// </summary>
    private void ResolveMountedImages(ExportContext context, CancellationToken cancellationToken)
    {
        foreach (var (route, pageUri) in context.MountedImagePages)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!context.RouteOutcomes.TryGetValue(route, out var outcome) || outcome.TextBody is not { } html)
            {
                throw CardFailure(route, "Could not stage the page for image resolution.");
            }

            var document = _htmlParser.ParseDocument(html);
            var images = new List<ExportReference>();
            if (_referenceProcessor.RewriteSocialImages(document, route, pageUri, context, images))
            {
                context.RouteOutcomes[route] = ExportRouteOutcome.Success(route, outcome.ContentType,
                    outcome.ArtifactPath!, outcome.ArtifactUrl!, SerializeDocument(document, html, preserveHead: true));
            }

            AddReferencesAndQueue(images, context);
        }
    }

    /// <summary>Reserves output before capture and replaces earlier failed seed lookups only after a successful write.</summary>
    private async Task RenderCardsAsync(ExportContext context, CancellationToken cancellationToken)
    {
        if (context.CardJobs.Count == 0)
        {
            return;
        }

        var inventory = BuildOwnedPublishPathInventory(context);
        foreach (var job in context.CardJobs.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var imagePath = Uri.UnescapeDataString(job.Image);
                var path = PathUtils.PathUnder(context.OutputPath, imagePath[1..]);
                ExportOutputPathGuards.ValidateWritableArtifactPath(context.OutputPath, path, "social card", job.Image, "reserve");
                if (inventory.TryGetOwner(path, out _) || File.Exists(path) || Directory.Exists(path)
                    || context.ArtifactUrls.ContainsKey(job.Image)
                    || context.DeploymentExtras.Any(e => e.PublishPath.Equals(imagePath, StringComparison.OrdinalIgnoreCase))
                    || context.RedirectArtifacts.Any(a => a.AliasRoute.Equals(job.Image, StringComparison.OrdinalIgnoreCase)))
                {
                    throw CardFailure(job.Image, "Another artifact already owns this image path.");
                }

                var bytes = await context.CardRenderer!.RenderAsync(job, cancellationToken);
                if (!ExportCardPng.IsValid(bytes, job.Width, job.Height))
                {
                    throw CardFailure(job.Image, $"Expected a valid {job.Width} × {job.Height} PNG.");
                }

                ExportOutputPathGuards.EnsureWritableArtifactParent(context.OutputPath, path, "social card", job.Image);
                await using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    await stream.WriteAsync(bytes, cancellationToken);
                }

                inventory.Add(path, "social card");
                context.ArtifactUrls[job.Image] = job.Image;
                context.RouteOutcomes[job.Image] = ExportRouteOutcome.Success(job.Image, "image/png", path, job.Image);
            }
            catch (Exception ex) when (IsNonFatal(ex) && ex is not (OperationCanceledException or ExportValidationException))
            {
                throw CardFailure(job.Image, ex.Message);
            }
        }
    }

    /// <summary>
    /// Waits for every declaration before fetching metadata-only images. Seeds and ordinary
    /// references always crawl independently, so a real artifact wins ownership in either order.
    /// Missing images still use the standard broken-reference diagnostics.
    /// </summary>
    private async Task CrawlStaticImagesAsync(HttpClient client, ExportContext context, CancellationToken cancellationToken)
    {
        foreach (var (route, owner) in context.MetaImageOwners)
        {
            if (context.CardJobs.ContainsKey(route))
            {
                continue;
            }

            var existing = !context.Visited.Add(route);
            if (!existing)
            {
                await CrawlRouteAsync(client, route, context, cancellationToken);
            }

            if (!context.RouteOutcomes.TryGetValue(route, out var outcome) || !outcome.Succeeded)
            {
                continue;
            }

            RequireImageResponse(owner, route, outcome.ContentType);
            if (outcome.ArtifactPath is not { } source || outcome.ArtifactUrl != route
                || !File.Exists(source))
            {
                throw CardFailure(owner, $"Expected an image artifact for '{route}'.");
            }

            // A seed may have been written before its first metadata reference was discovered.
            if (existing)
            {
                ExportOutputPathGuards.ValidateExistingArtifactPath(context.OutputPath, source, "social image", "validate");
                if (new FileInfo(source).Length > MaxStaticImageBytes
                    || !StaticSocialImage.Matches(outcome.ContentType!, await File.ReadAllBytesAsync(source, cancellationToken)))
                {
                    throw CardFailure(owner, $"Invalid or oversized image artifact for '{route}'.");
                }
            }

            // A static host decodes the URL once before opening the file. Keep the escaped URL
            // in the reference inventory, including when this image was also an explicit seed.
            var decoded = Uri.UnescapeDataString(route);
            if (decoded == route)
            {
                continue;
            }

            try
            {
                var path = PathUtils.PathUnder(context.OutputPath, decoded[1..]);
                ExportOutputPathGuards.ValidateExistingArtifactPath(context.OutputPath, source, "social image", "move");
                ExportOutputPathGuards.EnsureWritableArtifactParent(context.OutputPath, path, "social image", route);
                File.Move(source, path, overwrite: false);
                context.RouteOutcomes[route] = ExportRouteOutcome.Success(route, outcome.ContentType, path, route);
            }
            catch (Exception ex) when (IsNonFatal(ex) && ex is not ExportValidationException)
            {
                throw CardFailure(owner, $"Could not publish '{route}': {ex.Message}");
            }
        }
    }

    private const int MaxStaticImageBytes = 32 * 1024 * 1024;

    /// <summary>Rejects mislabeled content before the normal artifact writer opens a file.</summary>
    private static async Task ValidateImageResponseAsync(HttpContent content, string owner, string route, CancellationToken token)
    {
        var type = content.Headers.ContentType?.MediaType;
        RequireImageResponse(owner, route, type);
        try
        {
            await content.LoadIntoBufferAsync(MaxStaticImageBytes, token);
        }
        catch (HttpRequestException)
        {
            throw CardFailure(owner, $"Could not read '{route}' within the 32 MiB image limit.");
        }

        if (!StaticSocialImage.Matches(type!, await content.ReadAsByteArrayAsync(token)))
        {
            throw CardFailure(owner, $"Invalid or unsupported image data for '{route}' ({type}).");
        }
    }

    /// <summary>Rejects successful fallback responses that would otherwise satisfy ordinary route validation.</summary>
    private static void RequireImageResponse(string owner, string route, string? contentType)
    {
        if (contentType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) != true)
        {
            throw CardFailure(owner, $"Expected an image response for '{route}', received '{contentType ?? "unknown"}'.");
        }
    }

    /// <summary>Reports invalid declarations and capture failures consistently on the owning route.</summary>
    internal static ExportValidationException CardFailure(string route, string reason)
        => new([new ExportDiagnostic("RWEXPORT-CARD-003", $"Social card on '{route}': {reason}", route)]);
}
