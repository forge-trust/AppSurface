using System.Net;

namespace ForgeTrust.RazorWire.IntegrationTests;

[Trait("TestHost", "docs-source-routes")]
[Trait("Category", "Integration")]
public sealed class AppSurfaceDocsSourceRouteRedirectTests : IClassFixture<AppSurfaceDocsSourceRouteRedirectFixture>
{
    private readonly AppSurfaceDocsSourceRouteRedirectFixture _fixture;

    public AppSurfaceDocsSourceRouteRedirectTests(AppSurfaceDocsSourceRouteRedirectFixture fixture)
    {
        _fixture = fixture;
    }

    [Theory]
    [InlineData(
        "/docs/examples/razorwire-mvc/README.md?view=compact",
        "/docs/examples/razorwire-mvc?view=compact")]
    [InlineData(
        "/docs/examples/razorwire-mvc/README.md.html?view=compact",
        "/docs/examples/razorwire-mvc?view=compact")]
    [InlineData(
        "/docs/guides/from-program-cs-to-module.md.html?view=compact",
        "/docs/guides/from-program-cs-to-module?view=compact")]
    [InlineData(
        "/docs/Intelligence/ForgeTrust.AppSurface.Intelligence/README.md?view=compact",
        "/docs/intelligence/forgetrust.appsurface.intelligence?view=compact")]
    public async Task SourceShapedMarkdownRoutes_ShouldRedirectToCanonicalDocsRoute_AfterInitialHarvestCompletes(
        string requestPath,
        string expectedLocation)
    {
        using var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false
        };
        using var client = new HttpClient(handler)
        {
            BaseAddress = new Uri(_fixture.BaseUrl)
        };

        using var response = await client.GetAsync(requestPath);

        Assert.Equal(HttpStatusCode.MovedPermanently, response.StatusCode);
        Assert.Equal(expectedLocation, response.Headers.Location?.ToString());
    }
}

/// <summary>Starts and warms one standalone Docs host for the source-route redirect theory.</summary>
public sealed class AppSurfaceDocsSourceRouteRedirectFixture : IAsyncLifetime
{
    private static readonly TimeSpan HarvestReadyTimeout = TimeSpan.FromSeconds(90);

    private AppSurfaceDocsInProcessHost? _host;

    /// <summary>Gets the loopback base URL after the initial harvest reports healthy.</summary>
    public string BaseUrl => _host?.BaseUrl
        ?? throw new InvalidOperationException("The source-route Docs host has not been initialized.");

    /// <inheritdoc />
    public async Task InitializeAsync()
    {
        var host = await AppSurfaceDocsInProcessHost.StartAsync("http://127.0.0.1:0",
            [
                "--AppSurfaceDocs:Harvest:Paths:IncludeGlobs:0", "examples/razorwire-mvc/README.md",
                "--AppSurfaceDocs:Harvest:Paths:IncludeGlobs:1", "guides/from-program-cs-to-module.md",
                "--AppSurfaceDocs:Harvest:Paths:IncludeGlobs:2", "Intelligence/ForgeTrust.AppSurface.Intelligence/README.md"
            ],
            configureServices: null);
        _host = host;

        try
        {
            using var handler = new HttpClientHandler { AllowAutoRedirect = false };
            using var client = new HttpClient(handler) { BaseAddress = new Uri(host.BaseUrl) };
            await WaitUntilHealthyAsync(client);
        }
        catch
        {
            await host.DisposeAsync();
            _host = null;
            throw;
        }
    }

    /// <inheritdoc />
    public async Task DisposeAsync()
    {
        var host = _host;
        _host = null;
        if (host is not null)
        {
            await host.DisposeAsync();
        }
    }

    private static async Task WaitUntilHealthyAsync(HttpClient client)
    {
        // Observe the real harvest before testing canonical redirects.
        var deadline = DateTimeOffset.UtcNow.Add(HarvestReadyTimeout);
        HttpResponseMessage? lastResponse = null;

        while (DateTimeOffset.UtcNow < deadline)
        {
            lastResponse?.Dispose();
            lastResponse = await client.GetAsync("/docs/_health.json");
            if (lastResponse.IsSuccessStatusCode)
            {
                lastResponse.Dispose();
                return;
            }

            await Task.Delay(100);
        }

        using (lastResponse)
        {
            lastResponse?.EnsureSuccessStatusCode();
        }
    }
}
