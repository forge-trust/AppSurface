using FakeItEasy;
using ForgeTrust.AppSurface.Docs.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace ForgeTrust.AppSurface.Docs.Tests;

public sealed class AppSurfaceDocsProjectEndpointAuthorizationTests
{
    [Fact]
    public async Task MissingRoleFailsClosed()
    {
        using var services = new ServiceCollection().BuildServiceProvider();

        var result = await AppSurfaceDocsProjectExportAuthorization.IsAnonymousEligibleAsync(
            services,
            "default",
            [],
            CancellationToken.None);
        Assert.False(result.Eligible);
        Assert.Contains("role 'Index' could not be identified", result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnsupportedRequirementsFailClosed()
    {
        using var services = new ServiceCollection().BuildServiceProvider();

        var result = await AppSurfaceDocsProjectExportAuthorization.IsAnonymousEligibleAsync(
            services,
            "default",
            CreateRoleEndpoints("default", (role, builder) =>
            {
                if (role == AppSurfaceDocsProjectExportEndpointRole.Index)
                {
                    builder.Metadata.Add(A.Fake<IAuthorizationRequirementData>());
                }
            }),
            CancellationToken.None);
        Assert.False(result.Eligible);
        Assert.Contains("authorization requirements", result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MissingPolicyServicesFailClosed()
    {
        using var services = new ServiceCollection().BuildServiceProvider();

        var result = await AppSurfaceDocsProjectExportAuthorization.IsAnonymousEligibleAsync(
            services,
            "default",
            CreateRoleEndpoints("default"),
            CancellationToken.None);
        Assert.False(result.Eligible);
        Assert.Contains("could not be evaluated", result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DefaultEndpointsWithoutHostPolicyAreEligible()
    {
        var openServices = new ServiceCollection();
        openServices.AddAuthorization();
        using var openServiceProvider = openServices.BuildServiceProvider();
        var noHostPolicy = await AppSurfaceDocsProjectExportAuthorization.IsAnonymousEligibleAsync(
            openServiceProvider,
            "default",
            CreateRoleEndpoints("default"),
            CancellationToken.None);
        Assert.True(noHostPolicy.Eligible);
    }

    [Fact]
    public async Task NamedExplicitAnonymousEndpointsRemainEligibleUnderFallbackPolicy()
    {
        using var services = CreateServices(withRestrictiveFallback: true);
        var endpoints = CreateRoleEndpoints("architecture", AppSurfaceDocsProjectEndpointFixture.AllowAnonymous)
            .Concat(CreateRoleEndpoints("private"));

        var result = await AppSurfaceDocsProjectExportAuthorization.IsAnonymousEligibleAsync(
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
        var endpoints = CreateRoleEndpoints("architecture", AppSurfaceDocsProjectEndpointFixture.AllowAnonymous).ToList();
        var routeDependentPolicy = new AuthorizationPolicyBuilder()
            .RequireAssertion(_ => true)
            .Build();
        endpoints.Add(CreateEndpoint(
            Enum.Parse<AppSurfaceDocsProjectExportEndpointRole>(roleName),
            "architecture",
            (_, builder) => builder.Metadata.Add(routeDependentPolicy)));

        var result = await AppSurfaceDocsProjectExportAuthorization.IsAnonymousEligibleAsync(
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
        var endpoints = CreateRoleEndpoints("architecture", AppSurfaceDocsProjectEndpointFixture.AllowAnonymous).ToList();
        endpoints.Add(CreateEndpoint(
            AppSurfaceDocsProjectExportEndpointRole.Details,
            "architecture",
            (_, builder) => builder.Metadata.Add(new AuthorizeAttribute("unregistered-policy"))));

        var result = await AppSurfaceDocsProjectExportAuthorization.IsAnonymousEligibleAsync(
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
        var endpoints = CreateRoleEndpoints("architecture");

        var result = await AppSurfaceDocsProjectExportAuthorization.IsAnonymousEligibleAsync(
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

    private static IReadOnlyList<Endpoint> CreateRoleEndpoints(
        string instanceName,
        Action<AppSurfaceDocsProjectExportEndpointRole, RouteEndpointBuilder>? configure = null) =>
        AppSurfaceDocsProjectEndpointFixture.CreateEndpoints(
            role => $"/{instanceName}/{role}/{Guid.NewGuid():N}",
            (role, builder) =>
            {
                AppSurfaceDocsProjectEndpointFixture.AddInstanceMetadata(instanceName, builder);
                configure?.Invoke(role, builder);
            });

    private static RouteEndpoint CreateEndpoint(
        AppSurfaceDocsProjectExportEndpointRole role,
        string instanceName,
        Action<AppSurfaceDocsProjectExportEndpointRole, RouteEndpointBuilder> configure) =>
        AppSurfaceDocsProjectEndpointFixture.CreateEndpoint(
            role,
            $"/{instanceName}/{role}/{Guid.NewGuid():N}",
            (selectedRole, builder) =>
            {
                AppSurfaceDocsProjectEndpointFixture.AddInstanceMetadata(instanceName, builder);
                configure(selectedRole, builder);
            });
}
