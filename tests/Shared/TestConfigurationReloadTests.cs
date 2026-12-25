// Each test assembly exercises its own internal owner through an existing friend grant.
#if TESTING_RELOAD_CONTRACT
using Source = ForgeTrust.AppSurface.Testing.TestConfigurationReload.Source;

namespace ForgeTrust.AppSurface.Testing.Tests;
#elif ASPIRE_RELOAD_CONTRACT
using Source = ForgeTrust.AppSurface.Aspire.TestConfigurationReload.Source;

namespace ForgeTrust.AppSurface.Aspire.Tests;
#else
using ForgeTrust.AppSurface.Evidence.Coverage;
using Source = ForgeTrust.AppSurface.Evidence.Coverage.TestConfigurationReload.Source;

namespace ForgeTrust.AppSurface.Cli.Tests;
#endif

/// <summary>Checks the single precedence rule shared by managed hosts and test launchers.</summary>
public sealed class TestConfigurationReloadTests
{
    [Theory]
    [InlineData("dotnet_hostBuilder:reloadConfigOnChange", nameof(Source.DotNet))]
    [InlineData("DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE", nameof(Source.DotNet))]
    [InlineData("ASPNETCORE_HOSTBUILDER:RELOADCONFIGONCHANGE", nameof(Source.AspNetCore))]
    [InlineData("aspnetcore_hostbuilder__ReloadConfigOnChange", nameof(Source.AspNetCore))]
    [InlineData("DOTNET_HOSTBUILDER_RELOADCONFIGONCHANGE", null)]
    [InlineData("DOTNET_HOSTBUILDER___RELOADCONFIGONCHANGE", null)]
    [InlineData("hostBuilder:reloadConfigOnChange", null)]
    [InlineData("ASPNETCORE_HOSTBUILDER__RELOADCONFIGONCHANGE_EXTRA", null)]
    public void EnvironmentSource_RecognizesOnlyCompleteReloadKeys(string name, string? expected) =>
        Assert.Equal(expected, TestConfigurationReload.EnvironmentSource(name)?.ToString());

    [Theory]
    [InlineData(null, null, null, false, nameof(Source.Default))]
    [InlineData(null, "true", null, true, nameof(Source.DotNet))]
    [InlineData(null, "false", null, false, nameof(Source.DotNet))]
    [InlineData("true", null, null, true, nameof(Source.Host))]
    [InlineData("false", null, null, false, nameof(Source.Host))]
    [InlineData("true", "false", null, true, nameof(Source.Host))]
    [InlineData("false", "true", null, false, nameof(Source.Host))]
    [InlineData(null, null, "True", true, nameof(Source.AspNetCore))]
    [InlineData(null, null, "false", false, nameof(Source.AspNetCore))]
    [InlineData(null, " TRUE ", "false", true, nameof(Source.DotNet))]
    [InlineData(null, "false", "true", false, nameof(Source.DotNet))]
    [InlineData("false", null, "true", false, nameof(Source.Host))]
    [InlineData("true", "invalid", "false", true, nameof(Source.Host))]
    [InlineData("invalid", "true", null, null, nameof(Source.Host))]
    [InlineData("", "true", null, null, nameof(Source.Host))]
    [InlineData(null, "1", "true", null, nameof(Source.DotNet))]
    [InlineData(null, "", "false", null, nameof(Source.DotNet))]
    [InlineData(null, null, " ", null, nameof(Source.AspNetCore))]
    public void Resolve_FirstPresentValueWinsEvenWhenMalformed(
        string? host, string? dotNet, string? web, bool? enabled, string origin)
    {
        var choice = TestConfigurationReload.Resolve(host, dotNet, web);

        Assert.Equal(origin, choice.Origin.ToString());
        Assert.Equal(enabled, choice.Enabled);
    }

    [Fact]
    public async Task Resolve_OpposingInvocationsRemainIndependent()
    {
        var first = TestConfigurationReload.Resolve(null, "true");
        var second = await Task.Run(() => TestConfigurationReload.Resolve(null, "false"));

        Assert.False(second.Enabled);
        Assert.True(first.Enabled);
        Assert.Equal(Source.Default, TestConfigurationReload.Resolve(null, null).Origin);
    }

    [Fact]
    public void Resolve_ExplicitInvalidTextIsNeverEchoed()
    {
        var choice = TestConfigurationReload.Resolve(null, "private-value", "true");

        Assert.Null(choice.Enabled);
        Assert.DoesNotContain("private-value", choice.ToString(), StringComparison.Ordinal);
    }
}
