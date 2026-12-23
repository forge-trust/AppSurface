using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.Testing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace ForgeTrust.AppSurface.Web.Tests;

/// <summary>Owns a test web host and a client for its single dynamically assigned loopback address.</summary>
/// <remarks>Use <c>await using</c> so the client is disposed before the host stops.</remarks>
internal sealed class LoopbackWebApp : IAsyncDisposable
{
    private readonly IHost _host;

    private LoopbackWebApp(IHost host, Uri address)
    {
        _host = host;
        Client = new HttpClient { BaseAddress = address };
    }

    /// <summary>Gets the client for this host. Set any scenario-specific timeout before the first request.</summary>
    internal HttpClient Client { get; }

    /// <summary>Gets the running host's service provider for endpoint and registration assertions.</summary>
    internal IServiceProvider Services => _host.Services;

    /// <summary>Starts the supplied application on a free IPv4 loopback port with test reload defaults.</summary>
    /// <param name="startup">The test's fully configured startup.</param>
    /// <param name="context">The test's original arguments, module and environment.</param>
    /// <returns>The running application with exactly one bound address.</returns>
    internal static async Task<LoopbackWebApp> StartAsync(IAppSurfaceStartup startup, StartupContext context)
    {
        var builder = startup.CreateHostBuilder(context);
        builder.ConfigureWebHost(webHost => webHost.UseUrls("http://127.0.0.1:0"));
        var host = builder.WithTestWebConfigurationDefaults().Build();
        try
        {
            await host.StartAsync();
            var addresses = host.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()?.Addresses ?? [];
            return new LoopbackWebApp(host, new Uri(Assert.Single(addresses)));
        }
        catch
        {
            host.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        try
        {
            await _host.StopAsync();
        }
        finally
        {
            _host.Dispose();
        }
    }
}
