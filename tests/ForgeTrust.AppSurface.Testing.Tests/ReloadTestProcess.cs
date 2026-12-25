using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace ForgeTrust.AppSurface.Testing.Tests;

/// <summary>Exercises the actual host environment in a child so parallel tests keep their own invocation settings.</summary>
internal static class ReloadTestProcess
{
    /// <summary>Reports the default source flags. Without overrides, also exercises real file notifications.</summary>
    public static async Task Main()
    {
        using var host = Host.CreateDefaultBuilder().WithTestConfigurationDefaults().Build();
        await using var web = TestHostDefaults.CreateWebBuilder().Build();
        await using var slim = TestHostDefaults.CreateSlimBuilder().Build();
        var genericFlag = ReloadEnabled(host.Services.GetRequiredService<IConfiguration>());
        var webFlag = ReloadEnabled(web.Configuration);
        var slimFlag = ReloadEnabled(slim.Configuration);
        Console.WriteLine($"reload generic={genericFlag} web={webFlag} slim={slimFlag}");

        var args = new[] { "--hostBuilder:reloadConfigOnChange=" + !webFlag };
        await using var opposite = TestHostDefaults.CreateWebBuilder(new WebApplicationOptions { Args = args }).Build();
        await using var oppositeSlim = TestHostDefaults.CreateSlimBuilder(new WebApplicationOptions { Args = args }).Build();
        TestHostDefaultsTests.AssertJson(opposite.Configuration, !webFlag);
        TestHostDefaultsTests.AssertJson(oppositeSlim.Configuration, !webFlag);
        using var oppositeGeneric = Host.CreateDefaultBuilder(["--hostBuilder:reloadConfigOnChange=" + !genericFlag])
            .WithTestConfigurationDefaults().Build();
        TestHostDefaultsTests.AssertJson(oppositeGeneric.Services.GetRequiredService<IConfiguration>(), !genericFlag);

        // A fixture can add another web callback after startup, for example to redirect a listener.
        using var deferred = BuildDeferredWebHost([]);
        TestHostDefaultsTests.AssertJson(deferred.Services.GetRequiredService<IConfiguration>(), webFlag);
        using var composed = BuildDeferredWebHost([], applyGenericDefaults: true);
        TestHostDefaultsTests.AssertJson(composed.Services.GetRequiredService<IConfiguration>(), webFlag);
        using var explicitHost = BuildDeferredWebHost(args);
        TestHostDefaultsTests.AssertJson(explicitHost.Services.GetRequiredService<IConfiguration>(), !webFlag);

        if (Environment.GetEnvironmentVariable(TestConfigurationReload.DotNetKey) is { } dotNet)
        {
            // The caller can use the same provider types as ConfigureWebHost with a different prefix.
            var custom = new ConfigurationBuilder().AddInMemoryCollection().AddEnvironmentVariables("DOTNET_").Build();
            using var customHost = Host.CreateDefaultBuilder(["--hostBuilder:reloadConfigOnChange=" + !bool.Parse(dotNet)])
                .ConfigureWebHostDefaults(web => web.Configure(_ => { }))
                .ConfigureHostConfiguration(c => c.AddConfiguration(custom))
                .WithTestWebConfigurationDefaults().Build();
            TestHostDefaultsTests.AssertJson(customHost.Services.GetRequiredService<IConfiguration>(), bool.Parse(dotNet));
        }

        // A caller's chain overrides the command line, even across repeated web callbacks.
        foreach (var afterWeb in new[] { false, true })
        {
            var settings = new ConfigurationBuilder()
                .AddInMemoryCollection([new(TestConfigurationReload.HostKey, webFlag.ToString())]).Build();
            var builder = Host.CreateDefaultBuilder(args);
            if (!afterWeb) builder.ConfigureHostConfiguration(c => c.AddConfiguration(settings));
            builder.ConfigureWebHostDefaults(web => web.Configure(_ => { }));
            if (afterWeb) builder.ConfigureHostConfiguration(c => c.AddConfiguration(settings));
            using var chained = builder.WithTestWebConfigurationDefaults().Build();
            TestHostDefaultsTests.AssertJson(chained.Services.GetRequiredService<IConfiguration>(), webFlag);
        }

        if (Environment.GetEnvironmentVariable(TestConfigurationReload.DotNetKey) is null
            && Environment.GetEnvironmentVariable(TestConfigurationReload.AspNetCoreKey) is null)
        {
            await CompareRealEditsAsync();
        }
    }

    private static IHost BuildDeferredWebHost(string[] args, bool applyGenericDefaults = false)
    {
        var builder = Host.CreateDefaultBuilder(args);
        if (applyGenericDefaults)
            builder.WithTestConfigurationDefaults();

        return builder
            .ConfigureWebHostDefaults(web => web.Configure(_ => { }))
            .ConfigureWebHost(web => web.UseUrls("http://127.0.0.1:0"))
            .WithTestWebConfigurationDefaults()
            .Build();
    }

    private static bool ReloadEnabled(IConfiguration configuration)
    {
        var providers = ((IConfigurationRoot)configuration).Providers.OfType<JsonConfigurationProvider>();
        var enabled = Assert.Single(providers.Select(p => p.Source.ReloadOnChange).Distinct());
        TestHostDefaultsTests.AssertJson(configuration, enabled);
        return enabled;
    }

    private static async Task CompareRealEditsAsync()
    {
        using var files = new ReloadFiles();
        var options = new WebApplicationOptions { ContentRootPath = files.Root };
        await using var managed = TestHostDefaults.CreateWebBuilder(options).Build();
        await using var optedIn = TestHostDefaults.CreateWebBuilder(new WebApplicationOptions
        {
            ContentRootPath = files.Root,
            Args = ["--hostBuilder:reloadConfigOnChange=true"]
        }).Build();
        await using var independent = WebApplication.CreateBuilder(options).Build();
        using var plain = Host.CreateDefaultBuilder().UseContentRoot(files.Root).Build();
        var generic = plain.Services.GetRequiredService<IConfiguration>();

        var off = (IConfigurationRoot)managed.Configuration;
        Assert.Null(options.Args);
        TestHostDefaultsTests.AssertJson(off, false);
        Assert.Equal("initial", off["Default"]);
        var subscribers = new[] { optedIn.Configuration, independent.Configuration, generic };
        Assert.All(subscribers, config =>
        {
            TestHostDefaultsTests.AssertJson(config, true);
            Assert.Equal("initial", config["Default"]);
        });

        var token = off.GetReloadToken();
        files.Edit();
        await Task.WhenAll(subscribers.Select(config => files.WaitForValueAsync(config, "Default")));
        // Keep the negative control live through another debounce interval after all positives arrive.
        await Task.Delay(TimeSpan.FromMilliseconds(500));
        Assert.False(token.HasChanged);
        Assert.Equal("initial", off["Default"]);
        off.Reload();
        Assert.True(token.HasChanged);
        Assert.Equal("changed", off["Default"]);

        var memoryToken = off.GetReloadToken();
        ((IConfigurationBuilder)off).AddInMemoryCollection(
            new Dictionary<string, string?> { ["Default"] = "memory" });
        Assert.True(memoryToken.HasChanged);
        Assert.Equal("memory", off["Default"]);
    }
}

/// <summary>Supplies distinct automatic and explicit files in a private test content root.</summary>
internal sealed class ReloadFiles : IDisposable
{
    /// <summary>Gets the content root shared by the hosts participating in one edit.</summary>
    internal string Root { get; } = Directory.CreateTempSubdirectory("appsurface-reload-").FullName;

    /// <summary>Creates both initial inputs before any provider subscribes.</summary>
    internal ReloadFiles()
    {
        Write("initial");
    }

    /// <summary>Replaces each file atomically to avoid exposing partial JSON to a watcher.</summary>
    internal void Edit() => Write("changed");

    private void Write(string value)
    {
        var staging = TestPathUtils.PathUnder(Root, "staging.json");
        File.WriteAllText(staging, $$"""{"Default":"{{value}}","Order":"file"}""");
        File.Move(staging, TestPathUtils.PathUnder(Root, "appsettings.json"), overwrite: true);
        File.WriteAllText(staging, $$"""{"Explicit":"{{value}}"}""");
        File.Move(staging, TestPathUtils.PathUnder(Root, "explicit.json"), overwrite: true);
    }

    /// <summary>Waits for a live edit, allowing for the platform's polling interval.</summary>
    internal async Task WaitForValueAsync(IConfiguration config, string key)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (config[key] != "changed")
            await Task.Delay(50, deadline.Token);
    }

    /// <summary>Removes the content root after all hosts have been disposed.</summary>
    public void Dispose() => Directory.Delete(Root, recursive: true);
}
