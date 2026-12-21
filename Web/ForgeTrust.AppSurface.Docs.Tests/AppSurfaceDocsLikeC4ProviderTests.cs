using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ForgeTrust.AppSurface.Docs.LikeC4;
using ForgeTrust.AppSurface.Docs.Models;
using ForgeTrust.AppSurface.Docs.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace ForgeTrust.AppSurface.Docs.Tests;

public sealed class AppSurfaceDocsLikeC4ProviderTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("appsurface-likec4-provider-");
    private static readonly AppSurfaceDocsMarkdownFenceInstanceContext DefaultInstance = new("default", "/docs", "/docs");

    [Theory]
    [InlineData(1)]
    [InlineData(128)]
    public async Task ResolvesTheProjectAndViewAndServesOnlyPublishedViewerBytes(int assetIdLength)
    {
        var assetId = new string('A', assetIdLength - 1) + "_";
        var path = WriteManifest("public", assetId, "export const source = 'public';");
        using var services = CreateDefaultServices(path);
        var provider = services.GetRequiredService<IAppSurfaceDocsMarkdownFenceProvider>();

        Assert.Equal("likec4", provider.Id);
        Assert.Equal(["likec4"], provider.Directives);
        Assert.Null(await provider.GetAssetAsync(DefaultInstance, assetId, CancellationToken.None));

        var result = Render(provider);
        Assert.Empty(result.Diagnostics);
        Assert.Equal(assetId, result.Viewer?.AssetId);
        var payload = Assert.IsType<JsonObject>(JsonNode.Parse(Assert.IsType<string>(result.Viewer?.Payload)));
        Assert.Equal(3, payload.Count);
        Assert.Equal(1, payload["schemaVersion"]?.GetValue<int>());
        Assert.Equal("model", payload["projectName"]?.GetValue<string>());
        Assert.Equal("walkthrough", payload["viewId"]?.GetValue<string>());
        var asset = await provider.GetAssetAsync(DefaultInstance, assetId, CancellationToken.None);
        Assert.NotNull(asset);
        Assert.Equal("text/javascript", asset.ContentType);
        using var reader = new StreamReader(asset.Content);
        Assert.Equal("export const source = 'public';", await reader.ReadToEndAsync());
        Assert.Null(await provider.GetAssetAsync(DefaultInstance, "unknown", CancellationToken.None));
    }

    [Fact]
    public async Task NamedRegistrationsUseSeparateManifestsWithoutEnablingDefaultDocs()
    {
        var publicManifest = WriteManifest("public", "public-viewer", "export const source = 'public';");
        var internalManifest = WriteManifest("internal", "internal-viewer", "export const source = 'internal';");
        var collection = new ServiceCollection();
        var config = new ConfigurationBuilder().Build();
        var publicDocs = collection.AddAppSurfaceDocs("public", config.GetSection("PublicDocs"));
        var internalDocs = collection.AddAppSurfaceDocs("internal", config.GetSection("InternalDocs"));
        Assert.Same(publicDocs, publicDocs.AddLikeC4(collection, options => options.ManifestPath = publicManifest));
        internalDocs.AddLikeC4(collection, options => options.ManifestPath = internalManifest);
        using var services = collection.BuildServiceProvider();
        var provider = services.GetRequiredService<LikeC4MarkdownFenceProvider>();
        var publicInstance = new AppSurfaceDocsMarkdownFenceInstanceContext("public", "/guide", "/guide");
        var internalInstance = new AppSurfaceDocsMarkdownFenceInstanceContext("internal", "/staff", "/staff");

        Assert.Empty(services.GetServices<IAppSurfaceDocsMarkdownFenceProvider>());
        Assert.Equal("public-viewer", Render(provider, instance: publicInstance).Viewer?.AssetId);
        Assert.Equal("internal-viewer", Render(provider, instance: internalInstance).Viewer?.AssetId);
        Assert.Null(await provider.GetAssetAsync(publicInstance, "internal-viewer", CancellationToken.None));
        Assert.Null(await provider.GetAssetAsync(internalInstance, "public-viewer", CancellationToken.None));
    }

    [Theory]
    [InlineData("", "invalid_reference")]
    [InlineData("model", "invalid_reference")]
    [InlineData("model walkthrough extra", "invalid_reference")]
    [InlineData("elsewhere walkthrough", "unknown_project")]
    [InlineData("model missing", "unknown_view")]
    public void ReportsAnInvalidAuthorReference(string arguments, string expectedCode)
    {
        var path = WriteManifest("public", "public-viewer", "export {};");
        using var services = CreateDefaultServices(path);
        var provider = services.GetRequiredService<IAppSurfaceDocsMarkdownFenceProvider>();
        AssertDiagnostic(Render(provider, arguments), expectedCode);
    }

    [Theory]
    [InlineData("missing", "manifest_unavailable")]
    [InlineData("json", "manifest_unavailable")]
    [InlineData("oversize", "manifest_unavailable")]
    [InlineData("schema", "manifest_schema")]
    [InlineData("version", "package_version")]
    [InlineData("empty files", "manifest_unavailable")]
    [InlineData("empty projects", "manifest_unavailable")]
    [InlineData("null file", "manifest_unavailable")]
    [InlineData("invalid asset identifier", "manifest_unavailable")]
    [InlineData("empty asset identifier", "manifest_unavailable")]
    [InlineData("overlong asset identifier", "manifest_unavailable")]
    [InlineData("non-ASCII asset identifier", "manifest_unavailable")]
    [InlineData("invalid digest", "manifest_unavailable")]
    [InlineData("empty path", "manifest_unavailable")]
    [InlineData("path traversal", "manifest_unavailable")]
    [InlineData("non-script path", "manifest_unavailable")]
    [InlineData("duplicate file", "manifest_unavailable")]
    [InlineData("null project", "manifest_unavailable")]
    [InlineData("unspecified project", "manifest_unavailable")]
    [InlineData("unspecified asset", "manifest_unavailable")]
    [InlineData("unknown asset", "manifest_unavailable")]
    [InlineData("empty views", "manifest_unavailable")]
    [InlineData("null view", "manifest_unavailable")]
    [InlineData("unspecified view", "manifest_unavailable")]
    [InlineData("unspecified view type", "manifest_unavailable")]
    [InlineData("duplicate view", "manifest_unavailable")]
    [InlineData("duplicate project", "manifest_unavailable")]
    [InlineData("missing viewer", "missing_viewer")]
    public void RejectsAnUnusableManifestOrViewer(string scenario, string expectedCode)
    {
        var path = WriteManifest("public", "public-viewer", "export {};");
        CorruptFixture(path, scenario);
        using var services = CreateDefaultServices(path);
        var provider = services.GetRequiredService<IAppSurfaceDocsMarkdownFenceProvider>();

        AssertDiagnostic(Render(provider), expectedCode);
    }

    [Fact]
    public async Task InvalidReloadedManifestPathMakesDirectLookupUnavailableUntilConfigurationRecovers()
    {
        var path = WriteManifest("public", "viewer", "export {};");
        using var services = CreateDefaultServices(path);
        var provider = services.GetRequiredService<IAppSurfaceDocsMarkdownFenceProvider>();
        var cache = services.GetRequiredService<IOptionsMonitorCache<AppSurfaceDocsLikeC4Options>>();
        var viewer = Assert.IsType<AppSurfaceDocsMarkdownFenceViewer>(Render(provider).Viewer);

        Assert.True(cache.TryRemove(DefaultInstance.Name));
        Assert.True(cache.TryAdd(DefaultInstance.Name, new AppSurfaceDocsLikeC4Options { ManifestPath = "bad\0path" }));
        Assert.Null(await provider.GetAssetAsync(DefaultInstance, viewer.AssetId, CancellationToken.None));
        AssertDiagnostic(Render(provider), "manifest_unavailable");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            provider.GetAssetAsync(DefaultInstance, viewer.AssetId, new CancellationToken(true)).AsTask());

        // A published page keeps its original reader while direct calls consult current configuration.
        var published = await viewer.OpenAssetAsync!(CancellationToken.None);
        Assert.NotNull(published);
        await published.Content.DisposeAsync();

        Assert.True(cache.TryRemove(DefaultInstance.Name));
        var recovered = await provider.GetAssetAsync(DefaultInstance, viewer.AssetId, CancellationToken.None);
        Assert.NotNull(recovered);
        await recovered.Content.DisposeAsync();
    }

    [Fact]
    public async Task RetainsIssuedViewerIdentityAcrossManifestChangesAndRejectsChangedBytes()
    {
        var path = WriteManifest("public", "old-viewer", "export const source = 'old';");
        using var services = CreateDefaultServices(path);
        var provider = services.GetRequiredService<IAppSurfaceDocsMarkdownFenceProvider>();
        Assert.Equal("old-viewer", Render(provider).Viewer?.AssetId);

        WriteManifest("public", "new-viewer", "export const source = 'new';");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(5));
        Assert.Equal("new-viewer", Render(provider).Viewer?.AssetId);
        var previous = await provider.GetAssetAsync(DefaultInstance, "old-viewer", CancellationToken.None);
        Assert.NotNull(previous);
        await previous.Content.DisposeAsync();

        var basePath = Path.GetDirectoryName(path)!;
        var newPath = TestPathUtils.PathUnder(basePath, "new-viewer.js");
        await File.WriteAllTextAsync(newPath, "export const different = true;");
        Assert.Null(await provider.GetAssetAsync(DefaultInstance, "new-viewer", CancellationToken.None));
        File.Delete(newPath);
        Assert.Null(await provider.GetAssetAsync(DefaultInstance, "new-viewer", CancellationToken.None));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider
            .GetAssetAsync(DefaultInstance, "old-viewer", new CancellationToken(true)).AsTask());
    }

    [Fact]
    public async Task ReloadsAnEqualLengthManifestWithTheSameTimestampAndRetainsIssuedAssets()
    {
        var path = WriteManifest("public", "old-viewer", "export const source = 'old';");
        var replacement = WriteManifest("replacement", "new-viewer", "export const source = 'new';");
        var directory = Path.GetDirectoryName(path)!;
        File.Copy(
            TestPathUtils.PathUnder(Path.GetDirectoryName(replacement)!, "new-viewer.js"),
            TestPathUtils.PathUnder(directory, "new-viewer.js"));

        using var services = CreateDefaultServices(path);
        var provider = services.GetRequiredService<IAppSurfaceDocsMarkdownFenceProvider>();
        Assert.Equal("old-viewer", Render(provider).Viewer?.AssetId);

        var timestamp = File.GetLastWriteTimeUtc(path);
        var length = new FileInfo(path).Length;
        File.SetLastWriteTimeUtc(replacement, timestamp);
        File.Move(replacement, path, overwrite: true);
        Assert.Equal(length, new FileInfo(path).Length);
        Assert.Equal(timestamp, File.GetLastWriteTimeUtc(path));

        Assert.Equal("new-viewer", Render(provider).Viewer?.AssetId);
        var previous = await provider.GetAssetAsync(DefaultInstance, "old-viewer", CancellationToken.None);
        Assert.NotNull(previous);
        using var reader = new StreamReader(previous.Content);
        Assert.Equal("export const source = 'old';", await reader.ReadToEndAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnpublishedRendersCannotDisplaceALiveOrPinnedViewer(bool pinExport)
    {
        var path = WriteManifest("public", "original", "export const version = 1;");
        using var registration = CreateDefaultServices(path);
        var provider = registration.GetRequiredService<IAppSurfaceDocsMarkdownFenceProvider>();
        await File.WriteAllTextAsync(TestPathUtils.PathUnder(_root.FullName, "Guide.md"),
            "# Guide\n\n:::likec4 model walkthrough\nCaption.\n:::\n");
        using var services = AppSurfaceDocsMarkdownFenceAssetEndpointTests.CreateRuntimeServices(_root.FullName, provider);
        using var scope = services.CreateScope();
        var runtime = scope.ServiceProvider.GetRequiredService<IAppSurfaceDocsRequestRuntimeAccessor>().GetRequiredRuntime();
        var original = Assert.Single((await runtime.Aggregator.GetDocsAsync()).SelectMany(doc => doc.MarkdownFenceAssets ?? []));
        Assert.Equal("original", original.AssetId);
        if (pinExport)
        {
            Assert.Equal(original, Assert.Single((await runtime.Aggregator.PinProjectExportSnapshotAsync()).MarkdownFenceAssets));
        }

        WriteManifest("public", "second", "export const version = 2;");
        Assert.Equal("second", Render(provider).Viewer?.AssetId);
        Assert.Equal("second", Render(provider).Viewer?.AssetId);
        WriteManifest("public", "invalid", "export {};");
        AssertDiagnostic(Render(provider, "model absent"), "unknown_view");
        var previous = await provider.GetAssetAsync(DefaultInstance, "original", CancellationToken.None);
        Assert.NotNull(previous);
        await previous.Content.DisposeAsync();

        WriteManifest("public", "third", "export const version = 3;");
        Assert.Equal("third", Render(provider).Viewer?.AssetId);
        Assert.Null(await provider.GetAssetAsync(DefaultInstance, "original", CancellationToken.None));
        Assert.Null(await runtime.GetMarkdownFenceAssetAsync("likec4", "third", CancellationToken.None));
        if (!pinExport)
        {
            runtime.Aggregator.InvalidateCache();
        }

        var published = await runtime.GetMarkdownFenceAssetAsync("likec4", "original", CancellationToken.None);
        Assert.NotNull(published);
        using (var reader = new StreamReader(published.Content))
        {
            Assert.Equal("export const version = 1;", await reader.ReadToEndAsync());
        }

        if (pinExport)
        {
            WriteManifest("public", "original", "export const version = 4;");
            Assert.Equal("original", Render(provider).Viewer?.AssetId);
        }
        else
        {
            runtime.Aggregator.InvalidateCache();
        }

        Assert.Null(await runtime.GetMarkdownFenceAssetAsync("likec4", "original", CancellationToken.None));
    }

    private static ServiceProvider CreateDefaultServices(string manifestPath)
    {
        var services = new ServiceCollection();
        services.AddAppSurfaceDocsLikeC4(options => options.ManifestPath = manifestPath);
        return services.BuildServiceProvider();
    }

    private string WriteManifest(string directoryName, string assetId, string script)
    {
        var directory = TestPathUtils.PathUnder(_root.FullName, directoryName);
        Directory.CreateDirectory(directory);
        var content = Encoding.UTF8.GetBytes(script);
        var manifestPath = TestPathUtils.PathUnder(directory, "manifest.json");
        File.WriteAllBytes(TestPathUtils.PathUnder(directory, assetId + ".js"), content);
        var json = new JsonObject
        {
            ["schemaVersion"] = 1,
            ["packageVersion"] = LikeC4MarkdownFenceProvider.PackageVersion,
            ["generationDirectory"] = "generation",
            ["files"] = new JsonArray(new JsonObject
            {
                ["path"] = assetId + ".js",
                ["assetId"] = assetId,
                ["sha256"] = Convert.ToHexStringLower(SHA256.HashData(content))
            }),
            ["projects"] = new JsonArray(new JsonObject
            {
                ["name"] = "model",
                ["assetId"] = assetId,
                ["views"] = new JsonArray(new JsonObject
                {
                    ["id"] = "walkthrough",
                    ["type"] = "dynamic",
                    ["variant"] = "sequence"
                })
            })
        };
        File.WriteAllText(manifestPath, json.ToJsonString());
        return manifestPath;
    }

    private static void CorruptFixture(string manifest, string scenario)
    {
        switch (scenario)
        {
            case "missing":
                File.Delete(manifest);
                return;
            case "json":
                File.WriteAllText(manifest, "{");
                return;
            case "oversize":
                File.WriteAllText(manifest, new string(' ', 2_097_153));
                return;
            case "missing viewer":
                File.Delete(TestPathUtils.PathUnder(Path.GetDirectoryName(manifest)!, "public-viewer.js"));
                return;
        }

        var document = JsonNode.Parse(File.ReadAllText(manifest))!.AsObject();
        var files = document["files"]!.AsArray();
        var file = files[0]!;
        var projects = document["projects"]!.AsArray();
        var project = projects[0]!;
        var views = project["views"]!.AsArray();
        var view = views[0]!;
        switch (scenario)
        {
            case "schema": document["schemaVersion"] = 2; break;
            case "version": document["packageVersion"] = "100.0.0"; break;
            case "empty files": files.Clear(); break;
            case "empty projects": projects.Clear(); break;
            case "null file": files[0] = null; break;
            case "invalid asset identifier":
                file["assetId"] = "../viewer";
                project["assetId"] = "../viewer";
                break;
            case "empty asset identifier":
                file["assetId"] = "";
                project["assetId"] = "";
                break;
            case "overlong asset identifier":
                var overlongId = new string('a', 129);
                file["assetId"] = overlongId;
                project["assetId"] = overlongId;
                break;
            case "non-ASCII asset identifier":
                file["assetId"] = "viewér";
                project["assetId"] = "viewér";
                break;
            case "invalid digest": file["sha256"] = new string('x', 64); break;
            case "empty path": file["path"] = ""; break;
            case "path traversal": file["path"] = "../viewer.js"; break;
            case "non-script path": file["path"] = "viewer.css"; break;
            case "duplicate file": files.Add(file.DeepClone()); break;
            case "null project": projects[0] = null; break;
            case "unspecified project": project["name"] = ""; break;
            case "unspecified asset": project["assetId"] = ""; break;
            case "unknown asset": project["assetId"] = "different"; break;
            case "empty views": views.Clear(); break;
            case "null view": views[0] = null; break;
            case "unspecified view": view["id"] = ""; break;
            case "unspecified view type": view["type"] = ""; break;
            case "duplicate view": views.Add(view.DeepClone()); break;
            case "duplicate project": projects.Add(project.DeepClone()); break;
            default: throw new ArgumentOutOfRangeException(nameof(scenario));
        }

        File.WriteAllText(manifest, document.ToJsonString());
    }

    private static AppSurfaceDocsMarkdownFenceRenderResult Render(
        IAppSurfaceDocsMarkdownFenceProvider provider,
        string arguments = "model walkthrough",
        AppSurfaceDocsMarkdownFenceInstanceContext? instance = null) =>
        provider.Render(new("likec4", arguments, "Guide.md", 3, instance ?? DefaultInstance));

    private static void AssertDiagnostic(AppSurfaceDocsMarkdownFenceRenderResult result, string code)
    {
        Assert.Null(result.Viewer);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal(code, diagnostic.Code);
        Assert.Equal(DocHarvestDiagnosticSeverity.Error, diagnostic.Severity);
        Assert.False(string.IsNullOrWhiteSpace(diagnostic.Fix));
    }

    public void Dispose() => _root.Delete(recursive: true);
}
