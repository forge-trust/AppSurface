using System.Security.Cryptography;
using System.Text;
using ForgeTrust.AppSurface.Docs;
using ForgeTrust.AppSurface.Testing;
using ForgeTrust.RazorWire.Cli;

namespace ForgeTrust.AppSurface.Cli.Tests;

public sealed class DocsProjectExportAssetVerifierTests : IDisposable
{
    private const string Route = "/product/docs/_fence-assets/likec4/viewer.js";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("appsurface-viewer-export-proof-");

    [Fact]
    public async Task VerifiesTheEmbeddedViewerAtItsExportedPathPrefix()
    {
        const string viewer = "export const project = 'pilot';";
        await WriteViewerAsync(viewer);

        await AppSurfaceDocsProjectExportAssetVerifier.VerifyAsync(
            Export(), [Asset(viewer)], CancellationToken.None);
    }

    [Theory]
    [InlineData(null, "could not read")]
    [InlineData("other", "differs")]
    [InlineData("export const project = 'nextx';", "differs")]
    public async Task FailsWhenTheExportDoesNotContainThePinnedViewer(string? saved, string message)
    {
        if (saved is not null)
        {
            await WriteViewerAsync(saved);
        }

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            AppSurfaceDocsProjectExportAssetVerifier.VerifyAsync(
                Export(), [Asset("export const project = 'pilot';")], CancellationToken.None));

        Assert.Contains(Route, error.Message, StringComparison.Ordinal);
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StopsWhenExportIsCanceled()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            AppSurfaceDocsProjectExportAssetVerifier.VerifyAsync(
                Export(), [Asset("export {};")], new CancellationToken(true)));
    }

    [Fact]
    public async Task RejectsAViewerReferencedOutsideTheFrozenInventory()
    {
        const string unexpected = "/other/docs/_fence-assets/likec4/other.js";
        var context = Export();
        context.References.Add(new ExportReference(
            "/product/docs", ExportReferenceKind.ScriptSrc, ExportReferenceRole.StaticAsset,
            unexpected, unexpected, unexpected, "", ""));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            AppSurfaceDocsProjectExportAssetVerifier.VerifyAsync(context, [], CancellationToken.None));

        Assert.Contains(unexpected, error.Message, StringComparison.Ordinal);
        Assert.Contains("outside the selected Docs snapshot", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RejectsAStaleViewerFileEvenWhenNoPageReferencesIt()
    {
        await WriteViewerAsync("export {};");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            AppSurfaceDocsProjectExportAssetVerifier.VerifyAsync(Export(), [], CancellationToken.None));

        Assert.Contains(Route, error.Message, StringComparison.Ordinal);
        Assert.Contains("clean output directory", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/product/docs/theme.css")]
    [InlineData("/product/assets/_fence-assets/theme.css")]
    public async Task AcceptsRegularCrawledAssetsForADocsInstanceWithoutViewers(string route)
    {
        var context = Export();
        context.References.Add(new ExportReference(
            "/product/docs", ExportReferenceKind.LinkHref, ExportReferenceRole.StaticAsset,
            route, route, route, "", ""));
        var path = TestPathUtils.PathUnder(_root.FullName, route.TrimStart('/').Split('/'));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "body { color: black; }");

        await AppSurfaceDocsProjectExportAssetVerifier.VerifyAsync(context, [], CancellationToken.None);
    }

    private ExportContext Export() => new(_root.FullName, null, "http://127.0.0.1:5317");

    private static AppSurfaceDocsProjectHandoffAsset Asset(string viewer)
    {
        var bytes = Encoding.UTF8.GetBytes(viewer);
        return new AppSurfaceDocsProjectHandoffAsset(
            "likec4", "viewer", Route, bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)), "text/javascript");
    }

    private Task WriteViewerAsync(string text)
    {
        var path = TestPathUtils.PathUnder(_root.FullName, "product", "docs", "_fence-assets", "likec4", "viewer.js");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return File.WriteAllTextAsync(path, text);
    }

    public void Dispose() => _root.Delete(recursive: true);
}
