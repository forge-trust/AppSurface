using System.Diagnostics;
using System.Text.Json;
using Consumer.Alpha;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Consumer.Alpha.Tests;

/// <summary>The original Alpha cases, with a host reload check in the nonnegative case.</summary>
public sealed class AlphaDecisionTests
{
    /// <summary>Checks the decision and observes the installed CLI's test-host reload policy.</summary>
    [Fact]
    public async Task DescribesNonNegativeValue()
    {
        Assert.Equal("non-negative", AlphaDecision.Describe(2));
        await PackedReloadProbe.VerifyAsync();
    }

    /// <summary>Checks the negative decision.</summary>
    [Fact]
    public void DescribesNegativeValue() => Assert.Equal("negative", AlphaDecision.Describe(-2));
}

/// <summary>Observes the environment and a real default JSON provider inside the VSTest host.</summary>
internal static class PackedReloadProbe
{
    private const string ReloadKey = "DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE";
    private const string ValueKey = "Issue998ReloadProbe:Value";

    /// <summary>Checks the independent expectation, default source flags, and a real file edit.</summary>
    internal static async Task VerifyAsync()
    {
        var expectedText = Required("APPSURFACE_PACKED_RELOAD_EXPECTED");
        var expected = expectedText switch
        {
            "true" => true,
            "false" => false,
            _ => throw new InvalidOperationException("The probe requires an explicit Boolean expectation."),
        };
        var observed = Environment.GetEnvironmentVariable(ReloadKey);
        Assert.Equal(expectedText, observed);

        // Absolute paths come from the proof runner and live outside the locked consumer inputs.
        var settings = Required("APPSURFACE_PACKED_RELOAD_SETTINGS");
        await File.WriteAllTextAsync(settings, """{"Issue998ReloadProbe":{"Value":"before"}}""");
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            ContentRootPath = Path.GetDirectoryName(settings)!,
        });
        var sources = builder.Configuration.Sources.OfType<JsonConfigurationSource>().ToArray();
        var settingsSource = Assert.Single(sources, source => source.Path == "appsettings.json");
        Assert.All(sources, source => Assert.Equal(expected, source.ReloadOnChange));

        using var host = builder.Build();
        await host.StartAsync();
        try
        {
            var configuration = host.Services.GetRequiredService<IConfiguration>();
            var initial = configuration[ValueKey];
            Assert.Equal("before", initial);
            // A disabled host cannot tell us when the edit has arrived. Watch the same file
            // independently, without adding a provider to the host under test.
            using var control = expected ? null : new ConfigurationManager();
            control?.AddJsonFile(settingsSource.FileProvider, settingsSource.Path!, optional: false, reloadOnChange: true);
            IConfiguration observer = control ?? configuration;
            Assert.Equal("before", observer[ValueKey]);
            const string edited = """{"Issue998ReloadProbe":{"Value":"after"}}""";
            await File.WriteAllTextAsync(settings, edited);
            using var file = JsonDocument.Parse(await File.ReadAllTextAsync(settings));
            var fileValue = file.RootElement.GetProperty("Issue998ReloadProbe").GetProperty("Value").GetString();
            Assert.Equal("after", fileValue);
            var elapsed = Stopwatch.StartNew();
            while (observer[ValueKey] != "after" && elapsed.Elapsed < TimeSpan.FromSeconds(10))
                await Task.Delay(50);
            Assert.Equal("after", observer[ValueKey]);
            // Give a mistakenly subscribed host its own full reload delay after the control fires.
            if (!expected)
                await Task.Delay(settingsSource.ReloadDelay);

            var final = configuration[ValueKey];
            Assert.Equal(expected ? "after" : "before", final);
            var result = new
            {
                testIdentity = typeof(AlphaDecisionTests).FullName + "." + nameof(AlphaDecisionTests.DescribesNonNegativeValue),
                processId = Environment.ProcessId,
                dotNetReload = observed,
                sourceReloadOnChange = settingsSource.ReloadOnChange,
                observedEdit = observer[ValueKey],
                initialValue = initial,
                fileValue,
                finalValue = final,
            };
            await using var report = new FileStream(Required("APPSURFACE_PACKED_RELOAD_RESULT"), FileMode.CreateNew,
                FileAccess.Write, FileShare.Read, 4096, useAsync: true);
            await JsonSerializer.SerializeAsync(report, result);
        }
        finally
        {
            await host.StopAsync();
        }
    }

    private static string Required(string name) => Environment.GetEnvironmentVariable(name)
        ?? throw new InvalidOperationException($"Missing packed reload probe setting {name}.");

}
