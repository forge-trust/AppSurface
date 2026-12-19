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

    /// <summary>Reports invalid declarations and capture failures consistently on the owning route.</summary>
    internal static ExportValidationException CardFailure(string route, string reason)
        => new([new ExportDiagnostic("RWEXPORT-CARD-003", $"Social card on '{route}': {reason}", route)]);
}
