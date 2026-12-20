using System.Net;
using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.Docs.ConsumerFixture;
using ForgeTrust.AppSurface.Docs.Standalone;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace ForgeTrust.RazorWire.IntegrationTests;

[Trait("Category", "Integration")]
public sealed class AppSurfaceDocsInProcessHostTests
{
    [Fact]
    public async Task StartAsync_UsesStandaloneHostInProcess()
    {
        var host = await AppSurfaceDocsInProcessHost.StartAsync("http://127.0.0.1:0");

        try
        {
            Assert.True(host.IsStarted);
            Assert.StartsWith("http://127.0.0.1:", host.BaseUrl, StringComparison.Ordinal);

            using var client = new HttpClient
            {
                BaseAddress = new Uri(host.BaseUrl)
            };

            using var response = await client.GetAsync("/docs");

            var body = await response.Content.ReadAsStringAsync();

            Assert.True(
                response.StatusCode == HttpStatusCode.OK,
                $"Expected OK but received {response.StatusCode}.{Environment.NewLine}{body}");
        }
        finally
        {
            await host.DisposeAsync();
        }

        Assert.False(host.IsStarted);
        Assert.Equal("AppSurface Docs application host has stopped.", host.Diagnostics);

        await host.DisposeAsync();
    }

    [Fact]
    public async Task StartAsync_DisposesBuiltHost_WhenStartupFails()
    {
        var expected = new InvalidOperationException("startup failed");
        var host = new ThrowingHost(expected);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => AppSurfaceDocsInProcessHost.StartAsync(host));

        Assert.Same(expected, exception);
        Assert.True(host.IsDisposed);
    }

    [Fact]
    public void AppSurfaceDocsStandaloneHost_PreservesTwoParameterCreateBuilderOverload()
    {
        var environmentProvider = new TestEnvironmentProvider(Environments.Development);

        var builder = AppSurfaceDocsStandaloneHost.CreateBuilder(
            ["--urls", "http://127.0.0.1:0"],
            environmentProvider);

        using var host = builder.WithTestWebConfigurationDefaults().Build();

        Assert.Same(
            environmentProvider,
            host.Services.GetRequiredService<IEnvironmentProvider>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ConfigureHostBuilder_PreservesIndependentJsonReloadChoices(bool useConsumerFixture)
    {
        var repoRoot = PathUtils.FindRepositoryRoot(AppContext.BaseDirectory);
        var environmentProvider = new TestEnvironmentProvider(Environments.Development);

        IHost BuildHost(bool? reload)
        {
            string[]? additionalArgs = reload is bool value
                ? [$"--hostBuilder:reloadConfigOnChange={value.ToString().ToLowerInvariant()}"]
                : null;
            var args = AppSurfaceDocsInProcessHost.CreateHostArgs(
                "http://127.0.0.1:0",
                repoRoot,
                additionalArgs);
            var builder = useConsumerFixture
                ? AppSurfaceDocsConsumerFixtureHost.CreateBuilder(args, environmentProvider)
                : AppSurfaceDocsStandaloneHost.CreateBuilder(args, environmentProvider);

            return AppSurfaceDocsInProcessHost.ConfigureHostBuilder(builder, repoRoot, "http://127.0.0.1:0").Build();
        }

        using var disabled = BuildHost(false);
        using var enabled = BuildHost(true);
        using var defaulted = BuildHost(null);
        using var invocation = new ConfigurationManager();
        invocation.AddEnvironmentVariables("ASPNETCORE_").AddEnvironmentVariables("DOTNET_");

        AssertDefaultJsonReload(disabled, expected: false);
        AssertDefaultJsonReload(enabled, expected: true);
        AssertDefaultJsonReload(defaulted, expected: invocation.GetValue<bool>("hostBuilder:reloadConfigOnChange"));
    }

    private static void AssertDefaultJsonReload(IHost host, bool expected)
    {
        var configuration = Assert.IsAssignableFrom<IConfigurationRoot>(
            host.Services.GetRequiredService<IConfiguration>());
        var providers = configuration.Providers.OfType<JsonConfigurationProvider>()
            .Where(provider => provider.Source.Path is "appsettings.json" or "appsettings.Development.json")
            .ToArray();

        Assert.Equal(2, providers.Length);
        Assert.Contains(providers, provider => provider.Source.Path == "appsettings.json");
        Assert.Contains(providers, provider => provider.Source.Path == "appsettings.Development.json");
        Assert.All(providers, provider => Assert.Equal(expected, provider.Source.ReloadOnChange));
    }

    [Fact]
    public void CreateHostArgs_ForwardsAdditionalArgumentsAfterDefaults()
    {
        var args = AppSurfaceDocsInProcessHost.CreateHostArgs(
            "http://127.0.0.1:0",
            "/repo",
            ["--AppSurfaceDocs:Versioning:Enabled", "true"]);

        var enabledIndex = Array.IndexOf(args, "--AppSurfaceDocs:Versioning:Enabled");

        Assert.True(enabledIndex > 0);
        Assert.Equal("--urls", args[0]);
        Assert.Equal("http://127.0.0.1:0", args[1]);
        Assert.Equal("--AppSurfaceDocs:Metrics:HostedCollection:Enabled", args[args.Length - 4]);
        Assert.Equal("true", args[args.Length - 3]);
        Assert.Equal("true", args[enabledIndex + 1]);
    }

    [Fact]
    public void ResolveBoundBaseUrl_ReturnsOnlyPublishedAddress()
    {
        var baseUrl = AppSurfaceDocsInProcessHost.ResolveBoundBaseUrl(["http://127.0.0.1:5000"]);

        Assert.Equal("http://127.0.0.1:5000", baseUrl);
    }

    [Fact]
    public void ResolveBoundBaseUrl_PreservesIpv6Authority()
    {
        var baseUrl = AppSurfaceDocsInProcessHost.ResolveBoundBaseUrl(["http://[::1]:5000"]);

        Assert.Equal("http://[::1]:5000", baseUrl);
    }

    [Fact]
    public void ResolveBoundBaseUrl_RequiresPublishedAddress()
    {
        var exception = Assert.Throws<InvalidOperationException>(
            () => AppSurfaceDocsInProcessHost.ResolveBoundBaseUrl([]));

        Assert.Equal(
            "AppSurface Docs application host did not publish a listening URL. No addresses were published.",
            exception.Message);
    }

    [Fact]
    public void ResolveBoundBaseUrl_RequiresPublishedAddress_WhenAddressesAreNull()
    {
        var exception = Assert.Throws<InvalidOperationException>(
            () => AppSurfaceDocsInProcessHost.ResolveBoundBaseUrl(null));

        Assert.Equal(
            "AppSurface Docs application host did not publish a listening URL. No addresses were published.",
            exception.Message);
    }

    [Fact]
    public void ResolveBoundBaseUrl_RequiresSinglePublishedAddress()
    {
        var exception = Assert.Throws<InvalidOperationException>(
            () => AppSurfaceDocsInProcessHost.ResolveBoundBaseUrl(["http://127.0.0.1:5000", "http://127.0.0.1:5001"]));

        Assert.Equal(
            "AppSurface Docs application host published 2 listening URLs; expected exactly one. Values: 'http://127.0.0.1:5000', 'http://127.0.0.1:5001'.",
            exception.Message);
    }

    [Fact]
    public void ResolveBoundBaseUrl_RequiresValidAbsoluteAddress()
    {
        var exception = Assert.Throws<InvalidOperationException>(
            () => AppSurfaceDocsInProcessHost.ResolveBoundBaseUrl(["not-a-url"]));

        Assert.Equal(
            "AppSurface Docs application host did not publish a valid listening URL. Value: 'not-a-url'.",
            exception.Message);
    }

    private sealed class TestEnvironmentProvider(string environmentName) : IEnvironmentProvider
    {
        public IReadOnlyDictionary<string, string> CaptureEnvironmentVariables() => new Dictionary<string, string>(StringComparer.Ordinal);

        public string Environment { get; } = environmentName;

        public bool IsDevelopment { get; } = string.Equals(
            environmentName,
            Environments.Development,
            StringComparison.OrdinalIgnoreCase);

        public string? GetEnvironmentVariable(string name, string? defaultValue = null) => defaultValue;
    }

    private sealed class ThrowingHost : IHost
    {
        private readonly Exception _exception;

        public ThrowingHost(Exception exception)
        {
            _exception = exception;
        }

        public IServiceProvider Services => throw new InvalidOperationException("Services should not be accessed after startup fails.");

        public bool IsDisposed { get; private set; }

        public Task StartAsync(CancellationToken cancellationToken = default)
        {
            throw _exception;
        }

        public Task StopAsync(CancellationToken cancellationToken = default)
        {
            throw new InvalidOperationException("StopAsync should not be called when startup fails.");
        }

        public void Dispose()
        {
            IsDisposed = true;
        }
    }
}
