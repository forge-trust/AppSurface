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
            registry.GetEndpoints(),
            candidate => candidate.Metadata.GetMetadata<AppSurfaceDocsProjectExportEndpoint>()?.Role
                         == AppSurfaceDocsProjectExportEndpointRole.Index);

        Assert.Equal("/internal/docs/Index", Assert.IsType<RouteEndpoint>(endpoint).RoutePattern.RawText);
        Assert.Equal("private", endpoint.Metadata.GetMetadata<AppSurfaceDocsEndpointMetadata>()?.Name);
        Assert.NotEmpty(endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>());

        var eligibility = await AppSurfaceDocsProjectHandoffService.IsAnonymousEligibleAsync(
            app.Services,
            "private",
            registry.GetEndpoints(),
            CancellationToken.None);

        Assert.False(eligibility.Eligible);
        Assert.Contains("authorization policy", eligibility.Reason, StringComparison.OrdinalIgnoreCase);

        await app.StopAsync(CancellationToken.None);
    }
}
