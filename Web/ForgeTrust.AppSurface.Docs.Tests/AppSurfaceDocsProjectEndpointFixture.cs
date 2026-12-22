using ForgeTrust.AppSurface.Docs.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;

namespace ForgeTrust.AppSurface.Docs.Tests;

/// <summary>Creates Docs export endpoints with scenario-specific route patterns and metadata.</summary>
internal static class AppSurfaceDocsProjectEndpointFixture
{
    /// <summary>Creates one endpoint per export role using the supplied route and metadata configuration.</summary>
    internal static IReadOnlyList<Endpoint> CreateEndpoints(
        Func<AppSurfaceDocsProjectExportEndpointRole, string> routePattern,
        Action<AppSurfaceDocsProjectExportEndpointRole, RouteEndpointBuilder>? configure = null)
    {
        return Enum.GetValues<AppSurfaceDocsProjectExportEndpointRole>()
            .Select(role => (Endpoint)CreateEndpoint(role, routePattern(role), configure))
            .ToArray();
    }

    /// <summary>Creates a role endpoint and applies the scenario's additional metadata.</summary>
    internal static RouteEndpoint CreateEndpoint(
        AppSurfaceDocsProjectExportEndpointRole role,
        string routePattern,
        Action<AppSurfaceDocsProjectExportEndpointRole, RouteEndpointBuilder>? configure = null)
    {
        var builder = new RouteEndpointBuilder(
            static _ => Task.CompletedTask,
            RoutePatternFactory.Parse(routePattern),
            order: 0);
        builder.Metadata.Add(new AppSurfaceDocsProjectExportEndpoint(role));
        configure?.Invoke(role, builder);
        return (RouteEndpoint)builder.Build();
    }

    /// <summary>Marks an endpoint as explicitly anonymous for authorization scenarios.</summary>
    internal static void AllowAnonymous(AppSurfaceDocsProjectExportEndpointRole role, RouteEndpointBuilder builder)
    {
        builder.Metadata.Add(new AllowAnonymousAttribute());
    }

    /// <summary>Associates an endpoint with the named Docs instance.</summary>
    internal static void AddInstanceMetadata(string instanceName, RouteEndpointBuilder builder)
    {
        builder.Metadata.Add(new AppSurfaceDocsEndpointMetadata(instanceName));
    }
}
