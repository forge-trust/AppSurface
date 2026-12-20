using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;

namespace ForgeTrust.RazorWire.IntegrationTests;

[Trait("Category", "Integration")]
public sealed class AppSurfaceDocsVersionSwitchStaticHostTests
{
    [Fact]
    public async Task StartAsync_UsesInvocationChoiceForDefaultJsonProviders()
    {
        var root = TestPathUtils.PathUnder(Path.GetTempPath(), $"appsurface-static-host-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(TestPathUtils.PathUnder(root, "appsettings.json"), """{"StaticHostFixture":{"Value":"base"}}""");
            File.WriteAllText(
                TestPathUtils.PathUnder(root, "appsettings.Production.json"),
                """{"StaticHostFixture":{"Value":"production"}}""");

            await using var host = await AppSurfaceDocsVersionSwitchStaticHost.StartAsync(root);
            using var invocation = new ConfigurationManager();
            invocation.AddEnvironmentVariables(prefix: "ASPNETCORE_");
            invocation.AddEnvironmentVariables(prefix: "DOTNET_");
            var expectedReload = invocation.GetValue<bool>("hostBuilder:reloadConfigOnChange");
            var configuration = Assert.IsAssignableFrom<IConfigurationRoot>(host.Configuration);
            var providers = configuration.Providers.OfType<JsonConfigurationProvider>()
                .Where(provider => provider.Source.Path is "appsettings.json" or "appsettings.Production.json")
                .ToArray();

            Assert.Equal(2, providers.Length);
            Assert.Contains(providers, provider => provider.Source.Path == "appsettings.json");
            Assert.Contains(providers, provider => provider.Source.Path == "appsettings.Production.json");
            Assert.All(providers, provider => Assert.Equal(expectedReload, provider.Source.ReloadOnChange));
            Assert.Equal("production", configuration["StaticHostFixture:Value"]);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
