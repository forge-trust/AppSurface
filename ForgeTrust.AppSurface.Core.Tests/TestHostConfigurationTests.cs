using ForgeTrust.AppSurface.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.EnvironmentVariables;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace ForgeTrust.AppSurface.Core.Tests;

/// <summary>Exercises the test fallback through AppSurface's real deferred generic host.</summary>
[Collection("NoParallel")]
public sealed class TestHostConfigurationTests
{
    [Fact]
    public void DefaultJsonProvider_UsesInvocationChoiceAndPreservesInitialPrecedence()
    {
        using var files = new TestFiles();
        files.WriteSettings("initial");
        string[] args = ["--environment=Production", "--T3Fixture:Priority=argument"];
        var originalArgs = args.ToArray();

        using var managed = CreateBuilder(files.Root, args).Build();
        using var independent = Host.CreateDefaultBuilder(args).UseContentRoot(files.Root).Build();
        var invocation = new EnvironmentVariablesConfigurationProvider("DOTNET_");
        invocation.Load();
        var hasChoice = invocation.TryGet("hostBuilder:reloadConfigOnChange", out var choice);
        var enabled = hasChoice && bool.Parse(choice!);

        Assert.Equal(enabled, JsonProvider(managed, "appsettings.json").Source.ReloadOnChange);
        Assert.Equal(!hasChoice || enabled, JsonProvider(independent, "appsettings.json").Source.ReloadOnChange);
        var config = managed.Services.GetRequiredService<IConfiguration>();
        Assert.Equal("initial", config["T3Fixture:Value"]);
        Assert.Equal("json-only", config["T3Fixture:OnlyFile"]);
        Assert.Equal("argument", config["T3Fixture:Priority"]);
        Assert.Equal(originalArgs, args);
    }

    [Fact]
    public async Task OpposingHosts_OnlyTheOptedInHostObservesFileEdits()
    {
        using var files = new TestFiles();
        files.WriteSettings("initial");
        string[] onArgs = ["--environment=Production", "--hostBuilder:reloadConfigOnChange=true"];
        string[] offArgs = ["--environment=Production", "--hostBuilder:reloadConfigOnChange=false"];
        var originalOnArgs = onArgs.ToArray();
        var originalOffArgs = offArgs.ToArray();
        using var on = CreateBuilder(files.Root, onArgs).Build();
        using var off = CreateBuilder(files.Root, offArgs).Build();
        var onConfig = (IConfigurationRoot)on.Services.GetRequiredService<IConfiguration>();
        var offConfig = (IConfigurationRoot)off.Services.GetRequiredService<IConfiguration>();
        Assert.True(JsonProvider(on, "appsettings.json").Source.ReloadOnChange);
        Assert.False(JsonProvider(off, "appsettings.json").Source.ReloadOnChange);
        Assert.Equal("initial", onConfig["T3Fixture:Value"]);
        Assert.Equal("initial", offConfig["T3Fixture:Value"]);

        var onChanged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var offChanged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var onRegistration = onConfig.GetReloadToken().RegisterChangeCallback(_ => onChanged.TrySetResult(), null);
        using var offRegistration = offConfig.GetReloadToken().RegisterChangeCallback(_ => offChanged.TrySetResult(), null);
        files.WriteSettings("changed");

        await onChanged.Task.WaitAsync(TimeSpan.FromSeconds(30));
        // Allow the same file event to reach either provider, including polling watchers.
        await Task.WhenAny(offChanged.Task, Task.Delay(TimeSpan.FromSeconds(2)));
        Assert.False(offChanged.Task.IsCompleted);
        Assert.Equal("changed", onConfig["T3Fixture:Value"]);
        Assert.Equal("initial", offConfig["T3Fixture:Value"]);
        Assert.Equal(originalOnArgs, onArgs);
        Assert.Equal(originalOffArgs, offArgs);
    }

    private static IHostBuilder CreateBuilder(string root, string[] args) =>
        ((IAppSurfaceStartup)new ConfigurationStartup())
        .CreateHostBuilder(new StartupContext(args, new ConfigurationModule()))
        .UseContentRoot(root);

    private static JsonConfigurationProvider JsonProvider(IHost host, string path) =>
        Assert.Single(
            ((IConfigurationRoot)host.Services.GetRequiredService<IConfiguration>()).Providers
            .OfType<JsonConfigurationProvider>(),
            provider => provider.Source.Path == path);

    private sealed class ConfigurationStartup : AppSurfaceStartup<ConfigurationModule>
    {
        protected override void ConfigureServicesForAppType(StartupContext context, IServiceCollection services)
        {
        }
    }

    private sealed class ConfigurationModule : IAppSurfaceHostModule
    {
        public void ConfigureServices(StartupContext context, IServiceCollection services)
        {
        }

        public void RegisterDependentModules(ModuleDependencyBuilder builder)
        {
        }

        public void ConfigureHostBeforeServices(StartupContext context, IHostBuilder builder) =>
            builder.WithTestConfigurationDefaults();

        public void ConfigureHostAfterServices(StartupContext context, IHostBuilder builder)
        {
        }
    }

    private sealed class TestFiles : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("appsurface-t3-").FullName;

        public void WriteSettings(string value) => File.WriteAllText(
            TestPathUtils.PathUnder(Root, "appsettings.json"),
            $$$"""{"T3Fixture":{"Value":"{{{value}}}","Priority":"json","OnlyFile":"json-only"}}""");

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
