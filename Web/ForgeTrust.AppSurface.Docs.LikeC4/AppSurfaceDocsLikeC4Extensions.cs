using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ForgeTrust.AppSurface.Docs.LikeC4;

/// <summary>Configures the compiled model and viewer for one AppSurface Docs instance.</summary>
public sealed class AppSurfaceDocsLikeC4Options
{
    /// <summary>
    /// Gets or sets the generated manifest path. Relative paths resolve from the application output directory.
    /// </summary>
    public string ManifestPath { get; set; } = "appsurface-docs/likec4/manifest.json";
}

/// <summary>Registers the optional LikeC4 Markdown fence for selected Docs instances.</summary>
public static class AppSurfaceDocsLikeC4Extensions
{
    /// <summary>Enables LikeC4 for the default Docs instance.</summary>
    /// <param name="services">The consuming application's service collection.</param>
    /// <param name="configure">An optional override for the default instance's generated manifest location.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddAppSurfaceDocsLikeC4(
        this IServiceCollection services,
        Action<AppSurfaceDocsLikeC4Options>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        var options = services.AddOptions<AppSurfaceDocsLikeC4Options>("default");
        if (configure is not null)
        {
            options.Configure(configure);
        }

        return services.AddAppSurfaceDocsMarkdownFenceProvider<LikeC4MarkdownFenceProvider>();
    }

    /// <summary>Enables LikeC4 for the selected named Docs instance.</summary>
    /// <param name="instance">A Docs instance declared by the consuming application.</param>
    /// <param name="services">The consuming application's service collection.</param>
    /// <param name="configure">An optional override for the named instance's generated manifest location.</param>
    /// <returns>The selected instance for chaining.</returns>
    public static AppSurfaceDocsInstance AddLikeC4(
        this AppSurfaceDocsInstance instance,
        IServiceCollection services,
        Action<AppSurfaceDocsLikeC4Options>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(instance);
        ArgumentNullException.ThrowIfNull(services);
        var options = services.AddOptions<AppSurfaceDocsLikeC4Options>(instance.Name);
        if (configure is not null)
        {
            options.Configure(configure);
        }

        services.TryAddSingleton<LikeC4MarkdownFenceProvider>();
        return instance.AddMarkdownFenceProvider<LikeC4MarkdownFenceProvider>();
    }
}
