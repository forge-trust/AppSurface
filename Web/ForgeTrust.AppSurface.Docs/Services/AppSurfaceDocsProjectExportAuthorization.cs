using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace ForgeTrust.AppSurface.Docs.Services;

/// <summary>Evaluates whether a selected Docs instance can be exported through anonymous HTTP requests.</summary>
internal static class AppSurfaceDocsProjectExportAuthorization
{
    /// <summary>Checks every matchable endpoint for each required export role in the selected instance.</summary>
    /// <param name="services">The host services used to resolve effective authorization policies.</param>
    /// <param name="instanceName">The Docs instance to evaluate.</param>
    /// <param name="endpoints">The host's registered endpoints, including other instances.</param>
    /// <param name="cancellationToken">Cancellation observed while evaluating endpoint policies.</param>
    /// <returns>Whether anonymous export is eligible and, when ineligible, the reason.</returns>
    /// <remarks>Explicit anonymous metadata takes precedence. Unavailable or unsupported policies fail closed.</remarks>
    internal static async Task<(bool Eligible, string? Reason)> IsAnonymousEligibleAsync(
        IServiceProvider services,
        string instanceName,
        IEnumerable<Endpoint> endpoints,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceName);
        ArgumentNullException.ThrowIfNull(endpoints);
        cancellationToken.ThrowIfCancellationRequested();

        var selected = endpoints
            .OfType<RouteEndpoint>()
            .Where(candidate => IsSelectedInstance(candidate, instanceName))
            .Where(candidate => candidate.Metadata.GetMetadata<ISuppressMatchingMetadata>()?.SuppressMatching != true)
            .ToArray();
        foreach (var role in Enum.GetValues<AppSurfaceDocsProjectExportEndpointRole>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var roleEndpoints = selected
                .Where(candidate => candidate.Metadata.GetMetadata<AppSurfaceDocsProjectExportEndpoint>()?.Role == role)
                .ToArray();
            if (roleEndpoints.Length == 0)
            {
                return (false, $"The selected Docs endpoint role '{role}' could not be identified.");
            }

            foreach (var endpoint in roleEndpoints)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null)
                {
                    continue;
                }

                if (endpoint.Metadata.GetOrderedMetadata<IAuthorizationRequirementData>().Count > 0)
                {
                    return (false, $"The host's effective authorization requirements for Docs endpoint role '{role}' could not be evaluated.");
                }

                try
                {
                    using var requestScope = services.CreateScope();
                    var requestServices = requestScope.ServiceProvider;
                    var policyProvider = requestServices.GetRequiredService<IAuthorizationPolicyProvider>();
                    var authorizeData = endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>();
                    var endpointPolicies = endpoint.Metadata.GetOrderedMetadata<AuthorizationPolicy>();
                    var policy = await AuthorizationPolicy.CombineAsync(policyProvider, authorizeData, endpointPolicies);
                    policy ??= await policyProvider.GetFallbackPolicyAsync();
                    if (policy is not null)
                    {
                        return (false, $"Anonymous access to the selected Docs endpoint role '{role}' is protected by a host authorization policy.");
                    }
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return (false, $"The host's effective authorization policy for Docs endpoint role '{role}' could not be evaluated.");
                }
            }
        }

        return (true, null);
    }

    private static bool IsSelectedInstance(RouteEndpoint endpoint, string instanceName)
    {
        var instance = endpoint.Metadata.GetMetadata<AppSurfaceDocsEndpointMetadata>();
        return instance is null
            ? string.Equals(instanceName, "default", StringComparison.OrdinalIgnoreCase)
            : string.Equals(instance.Name, instanceName, StringComparison.OrdinalIgnoreCase);
    }
}
