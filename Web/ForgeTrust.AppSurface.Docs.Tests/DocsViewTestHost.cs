using System.Diagnostics;
using ForgeTrust.AppSurface.Caching;
using ForgeTrust.AppSurface.Docs.Controllers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace ForgeTrust.AppSurface.Docs.Tests;

/// <summary>Builds a private MVC provider for a Docs view and renders requests in separate scopes.</summary>
/// <remarks>The layout reads real Razor assets and a small sidebar fixture. Dispose each provider
/// after its test so diagnostic listeners and physical file providers never cross test boundaries.</remarks>
internal static class DocsViewTestHost
{
    /// <summary>Registers the Docs controllers, layout services and a test-specific diagnostic listener.</summary>
    /// <param name="listenerName">Name of the suite that owns this provider.</param>
    /// <param name="useRepositoryContentRoot">Use the checkout for the archive layout or the Docs project for details.
    /// Both layouts use the Docs project as the web root.</param>
    /// <returns>A new provider owned by the caller.</returns>
    internal static ServiceProvider CreateServices(string listenerName, bool useRepositoryContentRoot)
    {
        var repoRoot = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
        var webRoot = TestPathUtils.PathUnder(repoRoot, "Web", "ForgeTrust.AppSurface.Docs");
        // The layout still harvests the sidebar on demand even with background startup disabled.
        var sidebarRoot = TestPathUtils.PathUnder(AppContext.BaseDirectory, "TestData", "AppSurfaceDocs920Closure");
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
                {
                    ["AppSurfaceDocs:Source:RepositoryRoot"] = sidebarRoot,
                    ["AppSurfaceDocs:Harvest:StartupMode"] = nameof(AppSurfaceDocsHarvestStartupMode.Disabled)
                })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<DiagnosticListener>(_ => new DiagnosticListener(listenerName));
        services.AddSingleton<DiagnosticSource>(provider => provider.GetRequiredService<DiagnosticListener>());
        services.AddSingleton<IWebHostEnvironment>(_ =>
            new TestWebHostEnvironment(useRepositoryContentRoot ? repoRoot : webRoot, webRoot));
        services.AddSingleton<IConfiguration>(_ => configuration);
        services.AddMemoryCache();
        services.AddSingleton<IMemo, Memo>();
        services.AddAppSurfaceDocs();
        services.AddSingleton(
            AppSurfaceDocsAssetPathResolver.CreateForRootModule(typeof(AppSurfaceDocsWebModule).Assembly));
        services.AddControllersWithViews().AddApplicationPart(typeof(DocsController).Assembly);
        return services.BuildServiceProvider();
    }

    /// <summary>Executes the Razor view through MVC with a new HTTP context and request scope.</summary>
    /// <param name="services">The provider for this test.</param>
    /// <param name="viewPath">Application-relative path of the view to execute.</param>
    /// <param name="model">The view model supplied by the case.</param>
    /// <returns>The complete response body as HTML.</returns>
    internal static async Task<string> RenderAsync(ServiceProvider services, string viewPath, object model)
    {
        using var scope = services.CreateScope();
        var scopedServices = scope.ServiceProvider;
        var httpContext = new DefaultHttpContext
        {
            RequestServices = scopedServices
        };
        httpContext.Response.Body = new MemoryStream();

        var result = new ViewResult
        {
            ViewName = viewPath,
            ViewData = new ViewDataDictionary(new EmptyModelMetadataProvider(), new ModelStateDictionary())
            {
                Model = model
            }
        };
        var actionContext = new ActionContext(httpContext, new RouteData(), new ActionDescriptor());
        var executor = scopedServices.GetRequiredService<IActionResultExecutor<ViewResult>>();
        await executor.ExecuteAsync(actionContext, result);

        httpContext.Response.Body.Position = 0;
        using var reader = new StreamReader(httpContext.Response.Body);
        return await reader.ReadToEndAsync();
    }

    private sealed class TestWebHostEnvironment(string contentRootPath, string webRootPath) : IWebHostEnvironment, IDisposable
    {
        public string ApplicationName { get; set; } = typeof(DocsController).Assembly.GetName().Name ?? "DocsTests";

        public IFileProvider ContentRootFileProvider { get; set; } = new PhysicalFileProvider(contentRootPath);

        public string ContentRootPath { get; set; } = contentRootPath;

        public string EnvironmentName { get; set; } = Environments.Development;

        public IFileProvider WebRootFileProvider { get; set; } = new PhysicalFileProvider(webRootPath);

        public string WebRootPath { get; set; } = webRootPath;

        public void Dispose()
        {
            (ContentRootFileProvider as IDisposable)?.Dispose();
            (WebRootFileProvider as IDisposable)?.Dispose();
        }
    }
}
