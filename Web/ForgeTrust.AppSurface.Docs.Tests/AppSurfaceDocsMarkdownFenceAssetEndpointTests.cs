using FakeItEasy;
using ForgeTrust.AppSurface.Docs.Services;
using ForgeTrust.AppSurface.Testing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace ForgeTrust.AppSurface.Docs.Tests;

public sealed class AppSurfaceDocsMarkdownFenceAssetEndpointTests : IDisposable
{
    private const string ProviderId = "testmodule";
    private const string AssetId = "module-1";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("appsurface-docs-fence-asset-");

    [Theory]
    [InlineData("text/javascript; charset=utf-8", true)]
    [InlineData("application/javascript", true)]
    [InlineData("text/ecmascript", true)]
    [InlineData("application/ecmascript", true)]
    [InlineData("Application/JavaScript; charset=utf-8", true)]
    [InlineData("text/html", false)]
    [InlineData("text/javascript; =", false)]
    [InlineData(null, false)]
    [InlineData("invalid media type", false)]
    [InlineData("", false)]
    public async Task RestrictsDefaultInstanceModulesToJavaScript(string? mediaType, bool isJavaScript)
    {
        var provider = A.Fake<IAppSurfaceDocsMarkdownFenceProvider>();
        using var stream = new MemoryStream("export {};"u8.ToArray());
        A.CallTo(() => provider.GetAssetAsync(A<AppSurfaceDocsMarkdownFenceInstanceContext>._, AssetId, A<CancellationToken>._))
            .Returns(new ValueTask<AppSurfaceDocsMarkdownFenceAssetContent?>(new AppSurfaceDocsMarkdownFenceAssetContent(stream, mediaType!)));
        using var services = await CreateServicesAsync(provider);
        var context = CreateRequest(services, ProviderId, AssetId);

        await AppSurfaceDocsMarkdownFenceAssetEndpoint.HandleDefaultAsync(context);

        Assert.Equal(isJavaScript ? StatusCodes.Status200OK : StatusCodes.Status404NotFound, context.Response.StatusCode);
        Assert.Equal("nosniff", context.Response.Headers.XContentTypeOptions.ToString());
        Assert.Equal("private, no-store", context.Response.Headers.CacheControl.ToString());
        if (isJavaScript)
        {
            Assert.Equal(mediaType, context.Response.ContentType);
        }

        Assert.False(stream.CanRead);
    }

    [Theory]
    [InlineData(null, AssetId)]
    [InlineData(ProviderId, null)]
    [InlineData(123, AssetId)]
    [InlineData(ProviderId, 123)]
    [InlineData("bad/provider", AssetId)]
    [InlineData(ProviderId, "bad/asset")]
    [InlineData(ProviderId, "unlisted")]
    public async Task RejectsMissingUnsafeAndUnpublishedRouteValues(object? providerId, object? assetId)
    {
        var provider = A.Fake<IAppSurfaceDocsMarkdownFenceProvider>();
        using var services = await CreateServicesAsync(provider);
        var request = CreateRequest(services, providerId, assetId);

        await AppSurfaceDocsMarkdownFenceAssetEndpoint.HandleDefaultAsync(request);

        Assert.Equal(StatusCodes.Status404NotFound, request.Response.StatusCode);
        A.CallTo(() => provider.GetAssetAsync(A<AppSurfaceDocsMarkdownFenceInstanceContext>._, A<string>._, A<CancellationToken>._))
            .MustNotHaveHappened();
    }

    [Fact]
    public async Task FirstModuleReadAfterRefreshUsesThePreviousLivePublicationUntilTheNextRefresh()
    {
        var provider = A.Fake<IAppSurfaceDocsMarkdownFenceProvider>();
        using var services = await CreateServicesAsync(provider);
        using var scope = services.CreateScope();
        var runtime = scope.ServiceProvider.GetRequiredService<IAppSurfaceDocsRequestRuntimeAccessor>().GetRequiredRuntime();
        var original = Assert.Single((await runtime.Aggregator.GetDocsAsync()).SelectMany(doc => doc.MarkdownFenceAssets ?? []));
        Assert.Equal(AssetId, original.AssetId);

        A.CallTo(() => provider.Render(A<AppSurfaceDocsMarkdownFenceContext>._))
            .Returns(new AppSurfaceDocsMarkdownFenceRenderResult(
                new AppSurfaceDocsMarkdownFenceViewer { Payload = "{}", AssetId = "module-2" }, []));
        runtime.Aggregator.InvalidateCache();
        using var stream = new MemoryStream("export {};"u8.ToArray());
        A.CallTo(() => provider.GetAssetAsync(A<AppSurfaceDocsMarkdownFenceInstanceContext>._, AssetId, A<CancellationToken>._))
            .Returns(new ValueTask<AppSurfaceDocsMarkdownFenceAssetContent?>(
                new AppSurfaceDocsMarkdownFenceAssetContent(stream, "text/javascript")));

        var firstRead = CreateRequest(services, ProviderId, AssetId);
        await AppSurfaceDocsMarkdownFenceAssetEndpoint.HandleDefaultAsync(firstRead);
        Assert.Equal(StatusCodes.Status200OK, firstRead.Response.StatusCode);
        Assert.False(stream.CanRead);
        Assert.Null(await runtime.Aggregator.FindPublishedMarkdownFenceAssetAsync(
            original with { RoutePath = original.RoutePath.ToUpperInvariant() }, CancellationToken.None));

        runtime.Aggregator.InvalidateCache();
        var retired = CreateRequest(services, ProviderId, AssetId);
        await AppSurfaceDocsMarkdownFenceAssetEndpoint.HandleDefaultAsync(retired);
        Assert.Equal(StatusCodes.Status404NotFound, retired.Response.StatusCode);
        A.CallTo(() => provider.GetAssetAsync(A<AppSurfaceDocsMarkdownFenceInstanceContext>._, AssetId, A<CancellationToken>._))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task PinnedExportCannotReadAViewerFromAnEarlierLivePublication()
    {
        var provider = A.Fake<IAppSurfaceDocsMarkdownFenceProvider>();
        using var services = await CreateServicesAsync(provider);
        using var scope = services.CreateScope();
        var runtime = scope.ServiceProvider.GetRequiredService<IAppSurfaceDocsRequestRuntimeAccessor>().GetRequiredRuntime();
        var original = Assert.Single((await runtime.Aggregator.GetDocsAsync()).SelectMany(doc => doc.MarkdownFenceAssets ?? []));
        A.CallTo(() => provider.Render(A<AppSurfaceDocsMarkdownFenceContext>._))
            .Returns(new AppSurfaceDocsMarkdownFenceRenderResult(
                new AppSurfaceDocsMarkdownFenceViewer { Payload = "{}", AssetId = "module-2" }, []));
        runtime.Aggregator.InvalidateCache();
        Assert.NotNull(await runtime.Aggregator.FindPublishedMarkdownFenceAssetAsync(original, CancellationToken.None));

        var pinned = await runtime.Aggregator.PinProjectExportSnapshotAsync();

        Assert.Equal("module-2", Assert.Single(pinned.MarkdownFenceAssets).AssetId);
        Assert.Null(await runtime.Aggregator.FindPublishedMarkdownFenceAssetAsync(original, CancellationToken.None));
    }

    [Fact]
    public async Task PinnedExportAndAssetLookupUseTheSameExactModuleReferences()
    {
        var provider = A.Fake<IAppSurfaceDocsMarkdownFenceProvider>();
        using var services = await CreateServicesAsync(provider);
        using var scope = services.CreateScope();
        var runtime = scope.ServiceProvider.GetRequiredService<IAppSurfaceDocsRequestRuntimeAccessor>().GetRequiredRuntime();
        var expected = new AppSurfaceDocsMarkdownFencePageAssetReference(
            ProviderId, AssetId, runtime.DocsUrlBuilder.BuildMarkdownFenceAssetUrl(ProviderId, AssetId));

        var pinned = await runtime.Aggregator.PinProjectExportSnapshotAsync(CancellationToken.None);

        Assert.Equal(expected, Assert.Single(pinned.MarkdownFenceAssets));
        Assert.NotNull(await runtime.Aggregator.FindPublishedMarkdownFenceAssetAsync(expected, CancellationToken.None));
        Assert.Null(await runtime.Aggregator.FindPublishedMarkdownFenceAssetAsync(
            expected with { ProviderId = ProviderId.ToUpperInvariant() }, CancellationToken.None));
        Assert.Null(await runtime.Aggregator.FindPublishedMarkdownFenceAssetAsync(
            expected with { AssetId = AssetId.ToUpperInvariant() }, CancellationToken.None));
        Assert.Null(await runtime.Aggregator.FindPublishedMarkdownFenceAssetAsync(
            expected with { RoutePath = expected.RoutePath.ToUpperInvariant() }, CancellationToken.None));
    }

    [Theory]
    [InlineData("", AssetId, "providerId")]
    [InlineData("bad/provider", AssetId, "providerId")]
    [InlineData(ProviderId, "", "assetId")]
    [InlineData(ProviderId, "../bad", "assetId")]
    public void InvalidIdsCannotCreateFenceAssetRoutes(string providerId, string assetId, string parameter)
    {
        var urls = new DocsUrlBuilder(new AppSurfaceDocsOptions());
        var failure = Assert.Throws<ArgumentException>(() => urls.BuildMarkdownFenceAssetUrl(providerId, assetId));

        Assert.Equal(parameter, failure.ParamName);
    }

    [Fact]
    public async Task RequiresValidRequestContextAndRuntime()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(() => AppSurfaceDocsMarkdownFenceAssetEndpoint.HandleDefaultAsync(null!));
        await Assert.ThrowsAsync<ArgumentNullException>(() => AppSurfaceDocsMarkdownFenceAssetEndpoint.HandleAsync(null!, null!));
        await Assert.ThrowsAsync<ArgumentNullException>(() => AppSurfaceDocsMarkdownFenceAssetEndpoint.HandleAsync(new DefaultHttpContext(), null!));
    }

    private async Task<ServiceProvider> CreateServicesAsync(IAppSurfaceDocsMarkdownFenceProvider provider)
    {
        await File.WriteAllTextAsync(
            TestPathUtils.PathUnder(_root.FullName, "Guide.md"),
            "# Guide\n\n:::testmodule public\nCaption.\n:::\n");
        A.CallTo(() => provider.Id).Returns(ProviderId);
        A.CallTo(() => provider.Directives).Returns([ProviderId]);
        A.CallTo(() => provider.Render(A<AppSurfaceDocsMarkdownFenceContext>._))
            .Returns(new AppSurfaceDocsMarkdownFenceRenderResult(
                new AppSurfaceDocsMarkdownFenceViewer { Payload = "{}", AssetId = AssetId }, []));

        return CreateRuntimeServices(_root.FullName, provider);
    }

    /// <summary>Creates a real Docs runtime for the provided test repository and fence provider.</summary>
    internal static ServiceProvider CreateRuntimeServices(string root, IAppSurfaceDocsMarkdownFenceProvider provider)
    {
        var options = new AppSurfaceDocsOptions
        {
            Source = new AppSurfaceDocsSourceOptions { RepositoryRoot = root }
        };
        var environment = A.Fake<IWebHostEnvironment>();
        A.CallTo(() => environment.ApplicationName).Returns(nameof(AppSurfaceDocsMarkdownFenceAssetEndpointTests));
        A.CallTo(() => environment.EnvironmentName).Returns(Environments.Production);
        A.CallTo(() => environment.ContentRootPath).Returns(root);
        A.CallTo(() => environment.WebRootPath).Returns(root);
        A.CallTo(() => environment.ContentRootFileProvider).Returns(new NullFileProvider());
        A.CallTo(() => environment.WebRootFileProvider).Returns(new NullFileProvider());

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton(options);
        services.AddSingleton(new DocsUrlBuilder(options));
        services.AddSingleton<IHostEnvironment>(environment);
        services.AddSingleton(environment);
        services.AddSingleton(provider);
        services.AddLogging();
        services.AddAppSurfaceDocs();

        return services.BuildServiceProvider();
    }

    private static DefaultHttpContext CreateRequest(IServiceProvider services, object? providerId, object? assetId)
    {
        var request = new DefaultHttpContext { RequestServices = services };
        request.Response.Body = new MemoryStream();
        request.Request.RouteValues["providerId"] = providerId;
        request.Request.RouteValues["assetId"] = assetId;
        return request;
    }

    public void Dispose() => _root.Delete(recursive: true);
}
