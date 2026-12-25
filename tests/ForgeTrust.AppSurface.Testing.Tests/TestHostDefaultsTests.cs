using CliWrap;
using CliWrap.Buffered;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace ForgeTrust.AppSurface.Testing.Tests;

/// <summary>Exercises the default providers themselves, including the early eager-builder decision.</summary>
public sealed class TestHostDefaultsTests
{
    [Fact]
    public void ChildEnvironment_RemovesAliasesAndAppliesCanonicalChoicesLast()
    {
        const string dotNetAlias = "dotnet_hostBuilder:reloadConfigOnChange";
        const string webAlias = "ASPNETCORE_hostBuilder__reloadConfigOnChange";
        var environment = TestHostDefaults.ChildEnvironment("malformed", null,
            [dotNetAlias, webAlias, TestConfigurationReload.DotNetKey, "DOTNET_USE_POLLING_FILE_WATCHER", "OTHER"]);

        Assert.Null(environment[dotNetAlias]);
        Assert.Null(environment[webAlias]);
        Assert.Equal("malformed", environment[TestConfigurationReload.DotNetKey]);
        Assert.Null(environment[TestConfigurationReload.AspNetCoreKey]);
        Assert.Equal(4, environment.Count);
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    public async Task WebOptions_PreserveEveryOptionAndCommandLineSpelling(string value, bool enabled)
    {
        string[] args = ["--Other", "some value", "--HostBUILDER:reloadConfigOnChange", value, "--tail"];
        var original = new WebApplicationOptions
        {
            Args = args,
            EnvironmentName = Environments.Development,
            ApplicationName = "original",
            ContentRootPath = "root",
            WebRootPath = "web"
        };

        var copy = TestHostDefaults.WebOptions(original);

        Assert.NotSame(original, copy);
        Assert.NotSame(args, copy.Args);
        Assert.Equal(args, copy.Args);
        Assert.Equal(original.ApplicationName, copy.ApplicationName);
        Assert.Equal(original.EnvironmentName, copy.EnvironmentName);
        Assert.Equal(original.ContentRootPath, copy.ContentRootPath);
        Assert.Equal(original.WebRootPath, copy.WebRootPath);
        Assert.Same(args, original.Args);
        Assert.Equal(value, args[3]);

        foreach (var slim in new[] { false, true })
        {
            var options = new WebApplicationOptions { Args = args };
            var builder = slim ? TestHostDefaults.CreateSlimBuilder(options) : TestHostDefaults.CreateWebBuilder(options);
            await using var app = builder.Build();
            Assert.Equal("some value", builder.Configuration["Other"]);
            AssertJson(builder.Configuration, enabled);
        }
    }

    [Fact]
    public void DeferredFallback_CannotMaskAnEarlierHostSourceOrLeakThroughFailedStartup()
    {
        var failure = new InvalidOperationException("failed startup");
        var builder = Host.CreateDefaultBuilder()
            .ConfigureHostConfiguration(config =>
                config.AddInMemoryCollection(new Dictionary<string, string?> { [TestConfigurationReload.HostKey] = "true" }));
        Assert.Same(builder, builder.WithTestConfigurationDefaults());
        builder.ConfigureAppConfiguration((_, config) =>
        {
            var sources = config.Sources.OfType<JsonConfigurationSource>().ToArray();
            Assert.NotEmpty(sources);
            Assert.All(sources, source => Assert.True(source.ReloadOnChange));
            throw failure;
        });

        Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => builder.Build()));
        using var next = Host.CreateDefaultBuilder(["--hostBuilder:reloadConfigOnChange=false"])
            .WithTestConfigurationDefaults().Build();
        AssertJson(next.Services.GetRequiredService<IConfiguration>(), false);
    }

    [Fact]
    public void DeferredWebHost_RespectsCallerChainAfterWebAndCommandLine()
    {
        var settings = new ConfigurationBuilder()
            .AddInMemoryCollection([new(TestConfigurationReload.HostKey, "false")]).Build();
        using var host = Host.CreateDefaultBuilder(["--hostBuilder:reloadConfigOnChange=true"])
            .ConfigureWebHostDefaults(web => web.Configure(_ => { }))
            .ConfigureHostConfiguration(config => config.AddConfiguration(settings))
            .WithTestWebConfigurationDefaults().Build();

        AssertJson(host.Services.GetRequiredService<IConfiguration>(), false);
    }

    [Fact]
    public void WebFallback_PreservesMalformedValuesAndFrameworkDiagnostics()
    {
        string[] malformed = ["--hostBuilder:reloadConfigOnChange=invalid"];
        Assert.Equal(malformed, TestHostDefaults.WebArguments(malformed));
        var expected = Assert.Throws<InvalidOperationException>(() => WebApplication.CreateBuilder(malformed));
        var actual = Assert.Throws<InvalidOperationException>(() =>
            TestHostDefaults.CreateWebBuilder(new WebApplicationOptions { Args = malformed }));
        Assert.Equal(expected.Message, actual.Message);
    }

    [Fact]
    public async Task ExplicitProvider_StillReloadsAndManualRefreshRemainsAvailable()
    {
        using var files = new ReloadFiles();
        var builder = TestHostDefaults.CreateWebBuilder(new WebApplicationOptions
        {
            ContentRootPath = files.Root,
            Args = ["--hostBuilder:reloadConfigOnChange=false", "--Order=argument"]
        });
        var config = builder.Configuration;
        AssertJson(config, false);
        config.AddJsonFile("explicit.json", optional: false, reloadOnChange: true);
        await using var app = builder.Build();
        Assert.Equal("argument", config["Order"]);
        Assert.Equal("initial", config["Explicit"]);
        var changed = ((IConfiguration)config).GetReloadToken();
        var notified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = changed.RegisterChangeCallback(_ => notified.TrySetResult(), null);
        files.Edit();
        await notified.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal("changed", config["Explicit"]);
        Assert.Equal("initial", config["Default"]);
        ((IConfigurationRoot)config).Reload();
        Assert.Equal("changed", config["Default"]);
        Assert.Equal("argument", config["Order"]);
    }

    [Theory]
    [InlineData(null, null, false, false, false)]
    [InlineData(null, null, false, false, true)]
    [InlineData(null, "true", false, true, false)]
    [InlineData(null, "false", false, false, false)]
    [InlineData("false", "true", false, false, false)]
    [InlineData("true", "false", true, true, false)]
    [InlineData("true", null, true, true, false)]
    public async Task IsolatedInvocation_ChecksRealProviderPrecedenceAndIndependentStartup(
        string? dotNet, string? web, bool expectedGeneric, bool expectedWeb, bool polling)
    {
        var environment = TestHostDefaults.ChildEnvironment(dotNet, web);
        environment["DOTNET_USE_POLLING_FILE_WATCHER"] = polling ? "1" : "0";

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var child = await Cli.Wrap(TestDotnetHost.ResolveExisting())
            .WithArguments([typeof(ReloadTestProcess).Assembly.Location])
            .WithEnvironmentVariables(environment)
            .WithValidation(CommandResultValidation.None)
            .ExecuteBufferedAsync(deadline.Token);

        Assert.True(child.ExitCode == 0, $"Exit {child.ExitCode}\n{child.StandardOutput}\n{child.StandardError}");
        Assert.Contains($"reload generic={expectedGeneric} web={expectedWeb} slim={expectedWeb}", child.StandardOutput);
    }

    /// <summary>Checks that the built configuration has default JSON providers and every one has the expected flag.</summary>
    internal static void AssertJson(IConfiguration config, bool expected)
    {
        var providers = Assert.IsAssignableFrom<IConfigurationRoot>(config).Providers.OfType<JsonConfigurationProvider>().ToArray();
        Assert.Contains(providers, provider => provider.Source.Path == "appsettings.json");
        Assert.All(providers, provider => Assert.Equal(expected, provider.Source.ReloadOnChange));
    }
}
