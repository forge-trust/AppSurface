using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace ForgeTrust.AppSurface.Docs.Services;

internal sealed class AppSurfaceDocsProjectExportEndpointRegistry
{
    private readonly object _gate = new();
    private readonly List<EndpointDataSource> _sources = [];
    private bool _unresolvedRouteGroup;

    internal void Register(IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        var rootDataSource = endpoints.ServiceProvider?.GetService(typeof(EndpointDataSource)) as EndpointDataSource;
        lock (_gate)
        {
            if (rootDataSource is not null)
            {
                AddSource(rootDataSource);
                return;
            }

            if (endpoints is RouteGroupBuilder)
            {
                _unresolvedRouteGroup = true;
                return;
            }

            foreach (var source in endpoints.DataSources)
            {
                AddSource(source);
            }
        }
    }

    internal IReadOnlyList<Endpoint> GetEndpointsOrFallback(IServiceProvider services)
    {
        var registeredEndpoints = GetEndpoints();
        return registeredEndpoints.Count > 0
            ? registeredEndpoints
            : services.GetServices<EndpointDataSource>().SelectMany(source => source.Endpoints).ToArray();
    }

    internal IReadOnlyList<Endpoint> GetEndpoints()
    {
        EndpointDataSource[] sources;
        lock (_gate)
        {
            if (_unresolvedRouteGroup)
            {
                return [];
            }

            sources = _sources.ToArray();
        }

        return sources
            .SelectMany(source => source.Endpoints)
            .ToArray();
    }

    private void AddSource(EndpointDataSource source)
    {
        if (!_sources.Any(existing => ReferenceEquals(existing, source)))
        {
            _sources.Add(source);
        }
    }
}
