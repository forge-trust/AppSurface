using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace ForgeTrust.AppSurface.Testing;

/// <summary>Applies test defaults before the sample's minimal-host entry point creates its builder.</summary>
/// <typeparam name="TProgram">The fixture application's entry point.</typeparam>
/// <remarks>
/// Factory host settings become arguments. The web host captures ASPNETCORE_ settings, so the
/// higher-priority DOTNET_ choice is applied before callers customize the factory.
/// </remarks>
internal sealed class TestWebApplicationFactory<TProgram> : WebApplicationFactory<TProgram> where TProgram : class
{
    /// <summary>The host setting read before the default JSON providers are created.</summary>
    internal const string ReloadKey = "hostBuilder:reloadConfigOnChange";

    /// <inheritdoc />
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        using var dotNet = new ConfigurationManager();
        dotNet.AddEnvironmentVariables("DOTNET_");
        if (dotNet[ReloadKey] is { } value)
        {
            builder.UseSetting(ReloadKey, value);
        }
    }

    /// <inheritdoc />
    protected override IHost CreateHost(IHostBuilder builder)
    {
        // The deferred factory turns the resolved host configuration into arguments.
        return base.CreateHost(builder.WithTestConfigurationDefaults());
    }
}
