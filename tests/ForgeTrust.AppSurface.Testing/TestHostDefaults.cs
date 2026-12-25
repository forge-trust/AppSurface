using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.CommandLine;
using Microsoft.Extensions.Configuration.EnvironmentVariables;
using Microsoft.Extensions.Configuration.Memory;
using Microsoft.Extensions.Hosting;

namespace ForgeTrust.AppSurface.Testing;

/// <summary>Creates repository test hosts with automatic configuration reload off unless explicitly requested.</summary>
/// <remarks>
/// Use at construction time. Changing application configuration after the builder exists cannot prevent
/// the default JSON providers from subscribing. Explicit providers keep their own reload settings.
/// </remarks>
public static class TestHostDefaults
{
    private const string Key = TestConfigurationReload.HostKey;

    /// <summary>Creates reload overrides for a single child process without changing the current environment.</summary>
    /// <param name="dotNet">Raw generic host value, or null to remove the inherited value.</param>
    /// <param name="web">Raw web host value, or null to remove the inherited value.</param>
    /// <returns>A fresh map for a launcher such as CliWrap that treats a null value as removal.</returns>
    /// <remarks>Clear all inherited spellings before setting the canonical keys. Add other test inputs to this map
    /// after creation. Neither polling nor unrelated host settings are changed.</remarks>
    public static Dictionary<string, string?> ChildEnvironment(string? dotNet, string? web) =>
        ChildEnvironment(dotNet, web, Environment.GetEnvironmentVariables().Keys.Cast<string>());

    /// <summary>Builds child overrides from explicit inherited names so tests can exercise aliases without global changes.</summary>
    internal static Dictionary<string, string?> ChildEnvironment(string? dotNet, string? web, IEnumerable<string> inheritedNames)
    {
        var environment = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var name in inheritedNames.Where(name => TestConfigurationReload.EnvironmentSource(name) is not null))
        {
            environment[name] = null;
        }

        environment[TestConfigurationReload.DotNetKey] = dotNet;
        environment[TestConfigurationReload.AspNetCoreKey] = web;
        return environment;
    }

    /// <summary>Places the fallback below every other host source, including environment and command line.</summary>
    /// <param name="builder">A deferred builder whose default providers have not been built yet.</param>
    /// <returns>The original builder. Its arguments and later host configuration remain authoritative.</returns>
    public static IHostBuilder WithTestConfigurationDefaults(this IHostBuilder builder) =>
        builder.ConfigureHostConfiguration(TestHostConfiguration.InsertFallback);

    /// <summary>Applies fallback and web reload precedence after deferred web defaults have been registered.</summary>
    /// <param name="builder">A generic host configured with ConfigureWebHost or ConfigureWebHostDefaults.</param>
    /// <returns>The same builder, ready for any final per-host overrides and Build.</returns>
    /// <remarks>
    /// The deferred web host adds ASPNETCORE_ settings after the generic host's arguments and DOTNET_
    /// environment. When that prefix supplies the key, restore only the higher-priority reload choice.
    /// A caller's AddConfiguration chain retains its position among explicit host choices.
    /// Keep all other settings in framework order and leave command dispatch arguments untouched.
    /// </remarks>
    public static IHostBuilder WithTestWebConfigurationDefaults(this IHostBuilder builder) =>
        builder.ConfigureHostConfiguration(config =>
        {
            TestHostConfiguration.InsertFallback(config);
            // Only replay choices shadowed by web defaults. A later caller chain already wins naturally.
            var webDefault = false;
            foreach (var source in config.Sources.Reverse())
            {
                if (source is ChainedConfigurationSource { Configuration: { } chain })
                {
                    if (chain[Key] is not { } choice) continue;
                    if (IsWebEnvironment(chain))
                    {
                        webDefault = true;
                        continue;
                    }
                    if (webDefault) config.AddInMemoryCollection([new(Key, choice)]);
                    return;
                }

                // Do not build arbitrary sources here. They could start watchers or invoke application code.
                if (!webDefault || source is TestHostConfiguration.FallbackSource
                    || source is not (CommandLineConfigurationSource or MemoryConfigurationSource
                    or EnvironmentVariablesConfigurationSource { Prefix: "DOTNET_" }))
                {
                    continue;
                }

                var provider = source.Build(config);
                provider.Load();
                if (provider.TryGet(Key, out var value))
                {
                    config.AddInMemoryCollection([new(Key, value)]);
                    return;
                }
            }
        });

    // ConfigureWebHost chains an empty memory provider and the ASPNETCORE_ environment. UseSetting
    // writes through to memory as well, so that value is an explicit choice, even if it matches the environment.
    private static bool IsWebEnvironment(IConfiguration chain) =>
        chain is IConfigurationRoot root
        && root.Providers.ToArray() is [MemoryConfigurationProvider memory, EnvironmentVariablesConfigurationProvider environment]
        && !memory.TryGet(Key, out _)
        && environment.TryGet(Key, out _)
        // Compare the framework's own prefix descriptions. The provider exposes no public Prefix property.
        && environment.ToString() == new EnvironmentVariablesConfigurationProvider("ASPNETCORE_").ToString();

    /// <summary>Creates a full web test builder with the current invocation's reload choice.</summary>
    public static WebApplicationBuilder CreateWebBuilder() => CreateWebBuilder(new WebApplicationOptions());

    /// <summary>Creates a full web test builder without modifying the supplied options.</summary>
    /// <param name="options">Host arguments, environment, application identity and roots to retain.</param>
    public static WebApplicationBuilder CreateWebBuilder(WebApplicationOptions options) =>
        WebApplication.CreateBuilder(WebOptions(options));

    /// <summary>Creates a slim web test builder with the current invocation's reload choice.</summary>
    public static WebApplicationBuilder CreateSlimBuilder() => CreateSlimBuilder(new WebApplicationOptions());

    /// <summary>Creates a slim web test builder without modifying the supplied options.</summary>
    /// <param name="options">Host arguments, environment, application identity and roots to retain.</param>
    public static WebApplicationBuilder CreateSlimBuilder(WebApplicationOptions options) =>
        WebApplication.CreateSlimBuilder(WebOptions(options));

    /// <summary>Copies all web options for a test-owned wrapper that creates its own builder.</summary>
    /// <param name="options">Original options, which may be reused to start independent hosts.</param>
    /// <returns>A private options instance with the test fallback applied only when needed.</returns>
    public static WebApplicationOptions WebOptions(WebApplicationOptions options) => new()
    {
        Args = WebArguments(options.Args),
        EnvironmentName = options.EnvironmentName,
        ApplicationName = options.ApplicationName,
        ContentRootPath = options.ContentRootPath,
        WebRootPath = options.WebRootPath
    };

    /// <summary>Prepares arguments for a web test wrapper before it creates default JSON providers.</summary>
    /// <param name="args">Original host arguments, or null for a host without arguments.</param>
    /// <returns>A copy with the fallback prefixed only if no argument or environment prefix supplies a value.</returns>
    /// <remarks>Prepending keeps a trailing switch from consuming the fallback as its value.</remarks>
    public static string[] WebArguments(string[]? args) => TestHostConfiguration.Arguments(args, web: true);

    /// <summary>Prepares a private argument array for an eager generic host such as an Aspire graph.</summary>
    /// <param name="args">Original host arguments, if any.</param>
    /// <returns>A copy with reload disabled unless arguments or the DOTNET_ prefix supply a value.</returns>
    public static string[] GenericArguments(string[]? args = null) => TestHostConfiguration.Arguments(args, web: false);
}
