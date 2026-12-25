using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;

namespace ForgeTrust.RazorWire.IntegrationTests;

/// <summary>Verifies the two default settings files shared by the Docs integration hosts.</summary>
internal static class AppSurfaceDocsHostAssertions
{
    /// <summary>Checks that each expected JSON provider appears once and uses the selected reload policy.</summary>
    /// <param name="configuration">Built host configuration, including any unrelated custom providers.</param>
    /// <param name="environmentFile">Exact environment-specific appsettings filename expected for this host.</param>
    /// <param name="expected">Reload choice after applying host and invocation defaults.</param>
    internal static void AssertDefaultJsonReload(IConfiguration configuration, string environmentFile, bool expected)
    {
        var root = Assert.IsAssignableFrom<IConfigurationRoot>(configuration);
        var providers = root.Providers.OfType<JsonConfigurationProvider>()
            .Where(provider => provider.Source.Path == "appsettings.json" || provider.Source.Path == environmentFile)
            .ToArray();

        Assert.Equal(2, providers.Length);
        Assert.Contains(providers, provider => provider.Source.Path == "appsettings.json");
        Assert.Contains(providers, provider => provider.Source.Path == environmentFile);
        Assert.All(providers, provider => Assert.Equal(expected, provider.Source.ReloadOnChange));
    }
}
