using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Eventing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace ForgeTrust.AppSurface.Auth.Aspire.Keycloak.Tests;

/// <summary>Builds an Aspire host for supervised tests without starting DCP.</summary>
internal static class SyntheticAspireHostFixture
{
    internal static IDistributedApplicationBuilder CreateBuilder(string physicalRoot)
    {
        var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions
        {
            Args = TestHostDefaults.GenericArguments(["--environment", "Testing"]),
            DisableDashboard = true
        });
        builder.Configuration["ASPIRE_ALLOW_UNSECURED_TRANSPORT"] = "true";
        builder.Configuration["DcpPublisher:CliPath"] = TestPathUtils.PathUnder(physicalRoot, "unused-dcp");
        builder.Configuration["DcpPublisher:DashboardPath"] = TestPathUtils.PathUnder(physicalRoot, "unused-dashboard");
        builder.Services.RemoveAll<IHostedService>();
        builder.Services.AddSingleton<IHostedService, PublishAfterResourcesCreatedHostedService>();
        return builder;
    }

    private sealed class PublishAfterResourcesCreatedHostedService(IServiceProvider services) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => services.GetRequiredService<IDistributedApplicationEventing>()
            .PublishAsync(new AfterResourcesCreatedEvent(services, services.GetRequiredService<DistributedApplicationModel>()), cancellationToken);

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
