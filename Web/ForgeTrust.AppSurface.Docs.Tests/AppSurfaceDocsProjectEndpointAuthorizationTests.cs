using ForgeTrust.AppSurface.Docs.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;

namespace ForgeTrust.AppSurface.Docs.Tests;

public sealed class AppSurfaceDocsProjectEndpointAuthorizationTests
{
    [Fact]
    public async Task NamedExplicitAnonymousEndpointsRemainEligibleUnderFallbackPolicy()
    {
        using var services = CreateServices(withRestrictiveFallback: true);
        var endpoints = CreateRoleEndpoints("architecture", allowAnonymous: true)
            .Concat(CreateRoleEndpoints("private", allowAnonymous: false));

        var result = await AppSurfaceDocsProjectHandoffService.IsAnonymousEligibleAsync(
            services,
            "architecture",
            endpoints,
            CancellationToken.None);

        Assert.True(result.Eligible);
        Assert.Null(result.Reason);
    }

    [Theory]
    [MemberData(nameof(ExportEndpointRoles))]
    public async Task AnyAdditionalMatchableRoleEndpointWithPolicyIsRejected(string roleName)
    {
        using var services = CreateServices(withRestrictiveFallback: false);
        var endpoints = CreateRoleEndpoints("architecture", allowAnonymous: true).ToList();
        var routeDependentPolicy = new AuthorizationPolicyBuilder()
            .RequireAssertion(_ => true)
            .Build();
        endpoints.Add(CreateEndpoint(
            Enum.Parse<AppSurfaceDocsProjectExportEndpointRole>(roleName),
            "architecture",
            allowAnonymous: false,
            policy: routeDependentPolicy));

        var result = await AppSurfaceDocsProjectHandoffService.IsAnonymousEligibleAsync(
            services,
            "architecture",
            endpoints,
            CancellationToken.None);

        Assert.False(result.Eligible);
        Assert.Contains("authorization policy", result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnknownNamedPolicyFailsClosed()
    {
        using var services = CreateServices(withRestrictiveFallback: false);
        var endpoints = CreateRoleEndpoints("architecture", allowAnonymous: true).ToList();
        endpoints.Add(CreateEndpoint(
            AppSurfaceDocsProjectExportEndpointRole.Details,
            "architecture",
            allowAnonymous: false,
            authorizeData: new AuthorizeAttribute("unregistered-policy")));

        var result = await AppSurfaceDocsProjectHandoffService.IsAnonymousEligibleAsync(
            services,
            "architecture",
            endpoints,
            CancellationToken.None);

        Assert.False(result.Eligible);
        Assert.Contains("could not be evaluated", result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EndpointsWithoutAuthorizationMetadataArePublicWithoutFallbackPolicy()
    {
        using var services = CreateServices(withRestrictiveFallback: false);
        var endpoints = CreateRoleEndpoints("architecture", allowAnonymous: false);

        var result = await AppSurfaceDocsProjectHandoffService.IsAnonymousEligibleAsync(
            services,
            "architecture",
            endpoints,
            CancellationToken.None);

        Assert.True(result.Eligible);
        Assert.Null(result.Reason);
    }

    public static TheoryData<string> ExportEndpointRoles =>
        new(Enum.GetValues<AppSurfaceDocsProjectExportEndpointRole>()
            .Select(role => role.ToString()));

    private static ServiceProvider CreateServices(bool withRestrictiveFallback)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        if (withRestrictiveFallback)
        {
            services.AddAuthorization(options =>
                options.FallbackPolicy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());
        }
        else
        {
            services.AddAuthorization();
        }

        return services.BuildServiceProvider();
    }

    private static IReadOnlyList<Endpoint> CreateRoleEndpoints(string instanceName, bool allowAnonymous) =>
        Enum.GetValues<AppSurfaceDocsProjectExportEndpointRole>()
            .Select(role => CreateEndpoint(role, instanceName, allowAnonymous))
            .ToArray();

    private static RouteEndpoint CreateEndpoint(
        AppSurfaceDocsProjectExportEndpointRole role,
        string instanceName,
        bool allowAnonymous,
        AuthorizationPolicy? policy = null,
        IAuthorizeData? authorizeData = null)
    {
        var pattern = RoutePatternFactory.Parse($"/{instanceName}/{role}/{Guid.NewGuid():N}");
        var builder = new RouteEndpointBuilder(static _ => Task.CompletedTask, pattern, order: 0);
        builder.Metadata.Add(new AppSurfaceDocsProjectExportEndpoint(role));
        builder.Metadata.Add(new AppSurfaceDocsEndpointMetadata(instanceName));
        if (allowAnonymous)
        {
            builder.Metadata.Add(new AllowAnonymousAttribute());
        }

        if (policy is not null)
        {
            builder.Metadata.Add(policy);
        }

        if (authorizeData is not null)
        {
            builder.Metadata.Add(authorizeData);
        }

        return (RouteEndpoint)builder.Build();
    }
}
