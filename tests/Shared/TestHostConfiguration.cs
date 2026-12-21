using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.CommandLine;
using Microsoft.Extensions.Configuration.EnvironmentVariables;
using Microsoft.Extensions.Configuration.Memory;

#if APPSURFACE_ASPIRE
namespace ForgeTrust.AppSurface.Aspire;
#elif APPSURFACE_TESTING
namespace ForgeTrust.AppSurface.Testing;
#else
#error TestHostConfiguration requires a test host owner.
#endif

/// <summary>Applies the managed reload default before a host creates its default JSON providers.</summary>
/// <remarks>
/// Shared by Aspire's typed test entry points and repository fixtures. Keep configuration provider
/// dependencies here so the decision used by process launchers remains independent of hosting.
/// </remarks>
internal static class TestHostConfiguration
{
    private const string Key = TestConfigurationReload.HostKey;
    private const string Fallback = "false";

    /// <summary>Identifies the managed default so a later web host can distinguish it from an explicit in-memory choice.</summary>
    internal sealed class FallbackSource : MemoryConfigurationSource;

    /// <summary>Places the fallback below all host sources on a deferred generic builder.</summary>
    /// <param name="configuration">Host configuration, before application configuration is built.</param>
    internal static void InsertFallback(IConfigurationBuilder configuration) =>
        configuration.Sources.Insert(0, new FallbackSource { InitialData = [new(Key, Fallback)] });

    /// <summary>Prepares private arguments before constructing an eager test host.</summary>
    /// <param name="args">Host arguments in their original order, or null for no arguments.</param>
    /// <param name="web">True only for web hosts that consume the additional ASPNETCORE_ prefix.</param>
    /// <returns>A copy with a fallback only if neither the host nor its invocation makes a choice.</returns>
    /// <remarks>
    /// Use the framework's normalized keys and retain malformed input for its own diagnostics.
    /// Prepending a complete argument prevents a trailing switch from consuming the fallback.
    /// </remarks>
    internal static string[] Arguments(string[]? args, bool web)
    {
        args ??= [];
        var command = new CommandLineConfigurationProvider(args);
        command.Load();
        command.TryGet(Key, out var host);

        var environment = new EnvironmentVariablesConfigurationProvider();
        environment.Load();
        environment.TryGet("DOTNET_" + Key, out var dotNet);
        environment.TryGet("ASPNETCORE_" + Key, out var aspNetCore);
        var choice = TestConfigurationReload.Resolve(host, dotNet, web ? aspNetCore : null);
        return choice.Origin == TestConfigurationReload.Source.Default
            ? [$"--{Key}={Fallback}", .. args]
            : [.. args];
    }
}
