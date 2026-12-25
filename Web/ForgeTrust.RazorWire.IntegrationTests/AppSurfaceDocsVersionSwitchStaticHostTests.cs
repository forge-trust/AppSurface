using Microsoft.Extensions.Configuration;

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
            AppSurfaceDocsHostAssertions.AssertDefaultJsonReload(host.Configuration, "appsettings.Production.json", expectedReload);
            Assert.Equal("production", host.Configuration["StaticHostFixture:Value"]);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
