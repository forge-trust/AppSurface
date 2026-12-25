// Each owner needs a distinct name when a friend assembly references more than one of them.
#if (APPSURFACE_TESTING && APPSURFACE_ASPIRE) || (EVIDENCE_COVERAGE_CORE && (APPSURFACE_TESTING || APPSURFACE_ASPIRE))
#error TestConfigurationReload has more than one owner.
#elif APPSURFACE_TESTING
namespace ForgeTrust.AppSurface.Testing;
#elif APPSURFACE_ASPIRE
namespace ForgeTrust.AppSurface.Aspire;
#elif EVIDENCE_COVERAGE_CORE
namespace ForgeTrust.AppSurface.Evidence.Coverage;
#else
#error TestConfigurationReload requires an explicit owner.
#endif

/// <summary>Resolves automatic configuration reload for one AppSurface-managed test host or launch.</summary>
/// <remarks>
/// Call before the default JSON providers are created. Only a default decision permits supplying a fallback.
/// The caller owns argument and environment parsing. This rule reads no process state and retains no raw value.
/// </remarks>
internal sealed record TestConfigurationReload
{
    /// <summary>The normalized host setting, including when supplied as a command-line argument.</summary>
    internal const string HostKey = "hostBuilder:reloadConfigOnChange";

    /// <summary>The invocation variable recognized by both generic and web hosts.</summary>
    internal const string DotNetKey = "DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE";

    /// <summary>The lower-priority invocation variable recognized by web hosts only.</summary>
    internal const string AspNetCoreKey = "ASPNETCORE_HOSTBUILDER__RELOADCONFIGONCHANGE";

    /// <summary>Identifies the winning layer even when its explicit value cannot be parsed.</summary>
    internal enum Source
    {
        /// <summary>No caller supplied a value. Managed hosts default to off.</summary>
        Default,
        /// <summary>The host supplied its own setting.</summary>
        Host,
        /// <summary>The invocation supplied the .NET setting.</summary>
        DotNet,
        /// <summary>Only the web setting was present.</summary>
        AspNetCore
    }

    /// <summary>Classifies an environment key using the host provider's case and separator rules.</summary>
    /// <param name="name">Original variable name, retained by the caller to detect conflicting aliases.</param>
    /// <returns>The generic or web source for either spelling of the reload key, or null for unrelated variables.</returns>
    internal static Source? EnvironmentSource(string name)
    {
        if (name.Equals(DotNetKey, StringComparison.OrdinalIgnoreCase)
            || name.Equals("DOTNET_" + HostKey, StringComparison.OrdinalIgnoreCase))
            return Source.DotNet;
        if (name.Equals(AspNetCoreKey, StringComparison.OrdinalIgnoreCase)
            || name.Equals("ASPNETCORE_" + HostKey, StringComparison.OrdinalIgnoreCase))
            return Source.AspNetCore;
        return null;
    }

    private TestConfigurationReload(Source origin, bool? enabled)
    {
        Origin = origin;
        Enabled = enabled;
    }

    /// <summary>Gets the layer whose choice must be preserved.</summary>
    internal Source Origin { get; }

    /// <summary>Gets the effective Boolean, or null for an explicit value left to framework diagnostics.</summary>
    internal bool? Enabled { get; }

    /// <summary>Resolves the first present choice in host, .NET, web order, falling back to false.</summary>
    /// <param name="host">Explicit normalized host value, or null for a process launch or an absent setting.</param>
    /// <param name="dotNet">Effective .NET value after resolving overrides for that key, or null if absent.</param>
    /// <param name="aspNetCore">Effective web value. Omit for a generic host, include for a web host or test launch.</param>
    /// <returns>A decision that distinguishes explicit false, absence and malformed input, including empty text.</returns>
    internal static TestConfigurationReload Resolve(string? host, string? dotNet, string? aspNetCore = null)
    {
        if (host is not null) return Explicit(Source.Host, host);
        if (dotNet is not null) return Explicit(Source.DotNet, dotNet);
        if (aspNetCore is not null) return Explicit(Source.AspNetCore, aspNetCore);
        return new(Source.Default, false);

        static TestConfigurationReload Explicit(Source origin, string value) =>
            new(origin, bool.TryParse(value, out var enabled) ? enabled : null);
    }
}
