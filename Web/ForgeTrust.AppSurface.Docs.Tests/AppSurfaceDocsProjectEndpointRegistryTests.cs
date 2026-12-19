using ForgeTrust.AppSurface.Docs.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace ForgeTrust.AppSurface.Docs.Tests;

public sealed class AppSurfaceDocsProjectEndpointRegistryTests
{
    [Fact]
    public void GetEndpointsOrFallback_ShouldUseDiSourcesWhenRegistryIsEmpty()
    {
        var endpoint = new Endpoint(
            _ => Task.CompletedTask,
            new EndpointMetadataCollection(),
            "fallback");
        var services = new ServiceCollection();
        services.AddSingleton<EndpointDataSource>(new DefaultEndpointDataSource(endpoint));
        using var provider = services.BuildServiceProvider();

        var registry = new AppSurfaceDocsProjectExportEndpointRegistry();

        Assert.Same(endpoint, Assert.Single(registry.GetEndpointsOrFallback(provider)));
    }

    [Fact]
    public async Task Register_ShouldReadExpandedRouteGroupAuthorizationMetadata()
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(AppSurfaceDocsProjectEndpointRegistryTests).Assembly.FullName,
            ContentRootPath = Path.GetTempPath()
        });
        builder.WebHost.UseTestServer();
        builder.Services.AddRouting();
        builder.Services.AddAuthorization();
        await using var app = builder.Build();

        var registry = new AppSurfaceDocsProjectExportEndpointRegistry();
        var group = app.MapGroup("/internal").RequireAuthorization();
        registry.Register(group);
        foreach (var role in Enum.GetValues<AppSurfaceDocsProjectExportEndpointRole>())
        {
            group.MapGet($"/docs/{role}", () => Results.Ok())
                .WithMetadata(new AppSurfaceDocsProjectExportEndpoint(role))
                .WithMetadata(new AppSurfaceDocsEndpointMetadata("private"));
        }

        using var startupTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await app.StartAsync(startupTimeout.Token);

        var endpoint = Assert.Single(
            registry.GetEndpointsOrFallback(app.Services),
            candidate => candidate.Metadata.GetMetadata<AppSurfaceDocsProjectExportEndpoint>()?.Role
                         == AppSurfaceDocsProjectExportEndpointRole.Index);

        Assert.Equal("/internal/docs/Index", Assert.IsType<RouteEndpoint>(endpoint).RoutePattern.RawText);
        Assert.Equal("private", endpoint.Metadata.GetMetadata<AppSurfaceDocsEndpointMetadata>()?.Name);
        Assert.NotEmpty(endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>());

        var eligibility = await AppSurfaceDocsProjectExportAuthorization.IsAnonymousEligibleAsync(
            app.Services,
            "private",
            registry.GetEndpointsOrFallback(app.Services),
            CancellationToken.None);

        Assert.False(eligibility.Eligible);
        Assert.Contains("authorization policy", eligibility.Reason, StringComparison.OrdinalIgnoreCase);

        await app.StopAsync(CancellationToken.None);
    }
}
