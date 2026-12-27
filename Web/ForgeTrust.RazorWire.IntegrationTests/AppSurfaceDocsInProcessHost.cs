using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.Docs.ConsumerFixture;
using ForgeTrust.AppSurface.Docs.Standalone;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace ForgeTrust.RazorWire.IntegrationTests;

/// <summary>
/// Starts an AppSurface Docs application host in-process for integration tests.
/// </summary>
/// <remarks>
/// The helper runs either the standalone application or the real consumer fixture with
/// <see cref="Environments.Development"/> defaults and a source-backed AppSurface Docs configuration rooted at the
/// repository checkout. Callers should pass an explicit loopback URL; using port <c>0</c> lets Kestrel choose an
/// available port that is exposed through <see cref="BaseUrl"/>.
/// </remarks>
internal sealed class AppSurfaceDocsInProcessHost : IAsyncDisposable
{
    private readonly IHost _host;

    private AppSurfaceDocsInProcessHost(IHost host, string baseUrl)
    {
        _host = host;
        BaseUrl = baseUrl;
        IsStarted = true;
    }

    /// <summary>
    /// Gets the bound base URL in <c>scheme://host:port</c> form after Kestrel starts.
    /// </summary>
    public string BaseUrl { get; }

    /// <summary>
    /// Gets a value indicating whether the in-process host still owns a started server.
    /// </summary>
    public bool IsStarted { get; private set; }

    /// <summary>
    /// Gets a short lifecycle diagnostic describing whether the host is running or stopped.
    /// </summary>
    public string Diagnostics { get; private set; } = "AppSurface Docs application host is running in-process.";

    /// <summary>
    /// Builds and starts the AppSurface Docs standalone host with the requested endpoint.
    /// </summary>
    /// <param name="requestedBaseUrl">
    /// The URL passed to Kestrel, typically <c>http://127.0.0.1:0</c> so tests keep a real HTTP listener
    /// while allowing the OS to allocate the port.
    /// </param>
    /// <returns>A started host wrapper whose <see cref="BaseUrl"/> contains the resolved listener address.</returns>
    public static async Task<AppSurfaceDocsInProcessHost> StartAsync(string requestedBaseUrl)
    {
        return await StartAsync(requestedBaseUrl, configureServices: null);
    }

    /// <summary>
    /// Builds and starts the AppSurface Docs standalone host with a test-only service-registration seam.
    /// </summary>
    /// <param name="requestedBaseUrl">
    /// The URL passed to Kestrel, typically <c>http://127.0.0.1:0</c> so tests keep a real HTTP listener while
    /// allowing the OS to allocate the port.
    /// </param>
    /// <param name="configureServices">
    /// Optional service registration callback applied after the standalone host registers its production modules.
    /// Use only from integration tests that need an independently configured host; it does not alter the shared
    /// default fixture.
    /// </param>
    /// <returns>A started host wrapper whose <see cref="BaseUrl"/> contains the resolved listener address.</returns>
    internal static async Task<AppSurfaceDocsInProcessHost> StartAsync(
        string requestedBaseUrl,
        Action<IServiceCollection>? configureServices)
    {
        return await StartAsync(requestedBaseUrl, additionalArgs: null, configureServices: configureServices);
    }

    /// <summary>
    /// Builds and starts the AppSurface Docs standalone host with test-only command-line argument forwarding.
    /// </summary>
    /// <param name="requestedBaseUrl">The URL passed to Kestrel.</param>
    /// <param name="additionalArgs">Additional command-line arguments appended after the default test host arguments.</param>
    /// <param name="configureServices">Optional service registration callback.</param>
    /// <returns>A started host wrapper whose <see cref="BaseUrl"/> contains the resolved listener address.</returns>
    internal static async Task<AppSurfaceDocsInProcessHost> StartAsync(
        string requestedBaseUrl,
        IReadOnlyList<string>? additionalArgs,
        Action<IServiceCollection>? configureServices)
    {
        var repoRoot = PathUtils.FindRepositoryRoot(AppContext.BaseDirectory);
        var builder = AppSurfaceDocsStandaloneHost.CreateBuilder(
            CreateHostArgs(requestedBaseUrl, repoRoot, additionalArgs),
            DevelopmentEnvironmentProvider.Instance);

        return await StartAsync(ConfigureHostBuilder(builder, repoRoot, requestedBaseUrl, configureServices).Build());
    }

    /// <summary>
    /// Builds and starts the AppSurface Docs consumer fixture with the requested endpoint.
    /// </summary>
    /// <param name="requestedBaseUrl">
    /// The URL passed to Kestrel, typically <c>http://127.0.0.1:0</c> so tests use a real listener on an available port.
    /// </param>
    /// <param name="additionalArgs">Optional configuration overrides, such as the layout test's source selection.</param>
    /// <returns>A started host wrapper whose <see cref="BaseUrl"/> contains the resolved listener address.</returns>
    public static async Task<AppSurfaceDocsInProcessHost> StartConsumerAsync(
        string requestedBaseUrl,
        IReadOnlyList<string>? additionalArgs = null)
    {
        var repoRoot = PathUtils.FindRepositoryRoot(AppContext.BaseDirectory);
        var builder = AppSurfaceDocsConsumerFixtureHost.CreateBuilder(
            CreateHostArgs(requestedBaseUrl, repoRoot, additionalArgs),
            DevelopmentEnvironmentProvider.Instance);

        return await StartAsync(ConfigureHostBuilder(builder, repoRoot, requestedBaseUrl).Build());
    }

    /// <summary>
    /// Builds and starts the consumer fixture in its named public/internal Docs composition mode.
    /// </summary>
    /// <param name="requestedBaseUrl">
    /// The URL passed to Kestrel, typically <c>http://127.0.0.1:0</c> so tests use a real listener on an available port.
    /// </param>
    /// <returns>
    /// A started host that exposes public Docs at <c>/docs</c> and header-authorized internal Docs at
    /// <c>/internal/docs</c> from disjoint fixture source roots.
    /// </returns>
    public static async Task<AppSurfaceDocsInProcessHost> StartMultiInstanceConsumerAsync(string requestedBaseUrl)
    {
        var repoRoot = PathUtils.FindRepositoryRoot(AppContext.BaseDirectory);
        var builder = AppSurfaceDocsConsumerFixtureHost.CreateBuilder(
            CreateMultiInstanceConsumerHostArgs(requestedBaseUrl, repoRoot),
            DevelopmentEnvironmentProvider.Instance);

        return await StartAsync(ConfigureHostBuilder(builder, repoRoot, requestedBaseUrl).Build());
    }

    /// <summary>
    /// Configures a deferred Docs test host with the shared test reload defaults and listener settings.
    /// </summary>
    /// <param name="builder">The standalone or consumer fixture builder, before it is built.</param>
    /// <param name="repoRoot">The content root for the host.</param>
    /// <param name="requestedBaseUrl">The URL passed to Kestrel.</param>
    /// <param name="configureServices">Optional service registration callback for this host.</param>
    /// <returns>The configured builder, with explicit host settings preserved.</returns>
    /// <remarks>Apply the defaults before building so the framework chooses its JSON reload providers once.</remarks>
    internal static IHostBuilder ConfigureHostBuilder(
        IHostBuilder builder,
        string repoRoot,
        string requestedBaseUrl,
        Action<IServiceCollection>? configureServices = null)
    {
        builder.UseContentRoot(repoRoot);
        builder.ConfigureWebHost(webHost =>
        {
            webHost.UseEnvironment(Environments.Development);
            webHost.UseUrls(requestedBaseUrl);
        });
        if (configureServices is not null)
        {
            builder.ConfigureServices(configureServices);
        }

        return builder.WithTestWebConfigurationDefaults();
    }

    /// <summary>
    /// Starts an already-built host and wraps the published AppSurface Docs listener address.
    /// </summary>
    /// <param name="host">The built host to start. Ownership transfers to the returned wrapper or to this method on failure.</param>
    /// <returns>A started host wrapper whose <see cref="BaseUrl"/> contains the resolved listener address.</returns>
    /// <remarks>
    /// This seam keeps startup-failure cleanup testable without forcing the public fixture path to create a broken
    /// Kestrel configuration. If startup or address resolution fails, the built host is disposed before the original
    /// exception is rethrown.
    /// </remarks>
    internal static async Task<AppSurfaceDocsInProcessHost> StartAsync(IHost host)
    {
        try
        {
            await host.StartAsync();
            var baseUrl = ResolveBoundBaseUrl(host);
            return new AppSurfaceDocsInProcessHost(host, baseUrl);
        }
        catch
        {
            host.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Stops and disposes the in-process host if it is still running.
    /// </summary>
    /// <remarks>
    /// Disposal is idempotent. <see cref="IsStarted"/> is cleared before shutdown so a second call becomes a no-op,
    /// and the underlying host is disposed even if graceful shutdown throws.
    /// </remarks>
    public async ValueTask DisposeAsync()
    {
        if (!IsStarted)
        {
            return;
        }

        IsStarted = false;
        try
        {
            await _host.StopAsync();
        }
        finally
        {
            Diagnostics = "AppSurface Docs application host has stopped.";
            _host.Dispose();
        }
    }

    private static string ResolveBoundBaseUrl(IHost host)
    {
        var addresses = host.Services
            .GetRequiredService<IServer>()
            .Features
            .Get<IServerAddressesFeature>()
            ?.Addresses;

        return ResolveBoundBaseUrl(addresses);
    }

    /// <summary>
    /// Resolves the single listener address published by Kestrel into a normalized base URL.
    /// </summary>
    /// <param name="addresses">The addresses published by <see cref="IServerAddressesFeature"/>.</param>
    /// <returns>The authority portion of the published URL, including IPv6 brackets when needed.</returns>
    /// <exception cref="InvalidOperationException">
    /// Thrown when no address is published, multiple addresses are published, or the published value is not an
    /// absolute URI. The fixture expects exactly one address because tests configure one requested endpoint.
    /// </exception>
    internal static string ResolveBoundBaseUrl(ICollection<string>? addresses)
    {
        if (addresses is null || addresses.Count == 0)
        {
            throw new InvalidOperationException("AppSurface Docs application host did not publish a listening URL. No addresses were published.");
        }

        if (addresses.Count != 1)
        {
            throw new InvalidOperationException($"AppSurface Docs application host published {addresses.Count} listening URLs; expected exactly one. Values: '{string.Join("', '", addresses)}'.");
        }

        var baseAddress = addresses.Single();
        if (!Uri.TryCreate(baseAddress, UriKind.Absolute, out var uri))
        {
            throw new InvalidOperationException($"AppSurface Docs application host did not publish a valid listening URL. Value: '{baseAddress}'.");
        }

        return uri.GetLeftPart(UriPartial.Authority);
    }

    /// <summary>Starts a standalone theme host with the real source pages used by the browser checks.</summary>
    /// <remarks>macOS also compares full-page screenshots, which depend on the complete sidebar and search index.</remarks>
    /// <param name="configureServices">Applies the theme under test to this host only.</param>
    /// <returns>A running Development host owned by the caller.</returns>
    internal static Task<AppSurfaceDocsInProcessHost> StartThemeHostAsync(Action<IServiceCollection> configureServices) =>
        StartAsync("http://127.0.0.1:0",
            OperatingSystem.IsMacOS() ? null : ["--AppSurfaceDocs:Harvest:Paths:IncludeGlobs:0", "examples/razorwire-mvc/README.md"],
            configureServices);

    /// <summary>
    /// Creates the default standalone-host arguments and appends test-specific arguments in configuration order.
    /// </summary>
    /// <param name="baseUrl">The listener URL.</param>
    /// <param name="repoRoot">The repository root used by the default source-backed host.</param>
    /// <param name="additionalArgs">Optional arguments that override or extend the defaults.</param>
    /// <returns>The complete command-line argument array passed to the standalone host.</returns>
    internal static string[] CreateHostArgs(
        string baseUrl,
        string repoRoot,
        IReadOnlyList<string>? additionalArgs = null)
    {
        var args = new List<string>
        {
            "--urls",
            baseUrl,
            "--environment",
            Environments.Development,
            "--AppSurfaceDocs:Mode",
            "Source",
            "--AppSurfaceDocs:Source:RepositoryRoot",
            repoRoot,
            "--AppSurfaceDocs:Contributor:Enabled",
            "true",
            "--AppSurfaceDocs:Contributor:DefaultBranch",
            "main",
            "--AppSurfaceDocs:Contributor:SourceUrlTemplate",
            "https://github.com/forge-trust/AppSurface/blob/{branch}/{path}",
            "--AppSurfaceDocs:Contributor:EditUrlTemplate",
            "https://github.com/forge-trust/AppSurface/edit/{branch}/{path}",
            "--AppSurfaceDocs:Contributor:LastUpdatedMode",
            "Git",
            "--AppSurfaceDocs:Metrics:Enabled",
            "true",
            "--AppSurfaceDocs:Metrics:HostedCollection:Enabled",
            "true"
        };

        if (additionalArgs is not null)
        {
            args.AddRange(additionalArgs);
        }

        return args.ToArray();
    }

    private static string[] CreateMultiInstanceConsumerHostArgs(string baseUrl, string repoRoot)
    {
        var publicSourceRoot = TestPathUtils.PathUnder(
            repoRoot,
            "Web",
            "ForgeTrust.AppSurface.Docs.ConsumerFixture",
            "Tests",
            "MultiInstance",
            "Public");
        var internalSourceRoot = TestPathUtils.PathUnder(
            repoRoot,
            "Web",
            "ForgeTrust.AppSurface.Docs.ConsumerFixture",
            "Tests",
            "MultiInstance",
            "Internal");

        return
        [
            "--urls",
            baseUrl,
            "--environment",
            Environments.Development,
            "--AppSurfaceDocs:Public:Source:RepositoryRoot",
            publicSourceRoot,
            "--AppSurfaceDocs:Public:Routing:RouteRootPath",
            "/docs",
            "--AppSurfaceDocs:Public:Routing:DocsRootPath",
            "/docs",
            "--AppSurfaceDocs:Public:Identity:DisplayName",
            "Public Docs",
            "--AppSurfaceDocs:Public:Theme:Preset",
            "AppSurfaceDark",
            "--AppSurfaceDocs:Internal:Source:RepositoryRoot",
            internalSourceRoot,
            "--AppSurfaceDocs:Internal:Routing:RouteRootPath",
            "/internal/docs",
            "--AppSurfaceDocs:Internal:Routing:DocsRootPath",
            "/internal/docs",
            "--AppSurfaceDocs:Internal:Identity:DisplayName",
            "Contributor Docs",
            "--AppSurfaceDocs:Internal:Theme:Preset",
            "GraphiteDark"
        ];
    }

    private sealed class DevelopmentEnvironmentProvider : IEnvironmentProvider
    {
        public IReadOnlyDictionary<string, string> CaptureEnvironmentVariables() => new Dictionary<string, string>(StringComparer.Ordinal);

        public static readonly DevelopmentEnvironmentProvider Instance = new();

        private DevelopmentEnvironmentProvider()
        {
        }

        public string Environment => Environments.Development;

        public bool IsDevelopment => true;

        public string? GetEnvironmentVariable(string name, string? defaultValue = null)
        {
            if (string.Equals(name, "ASPNETCORE_ENVIRONMENT", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "DOTNET_ENVIRONMENT", StringComparison.OrdinalIgnoreCase))
            {
                return Environments.Development;
            }

            var value = System.Environment.GetEnvironmentVariable(name);

            return value ?? defaultValue;
        }
    }
}
