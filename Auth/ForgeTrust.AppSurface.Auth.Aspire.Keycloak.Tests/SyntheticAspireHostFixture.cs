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
    /// <summary>Creates an unstarted development builder for local seed and resource tests.</summary>
    internal static IDistributedApplicationBuilder CreateLocalBuilder() => CreateForEnvironment("Development");

    /// <summary>Creates a fresh dashboard-free builder while preserving the selected test environment.</summary>
    /// <param name="environment">The exact environment name used by the registration under test.</param>
    internal static IDistributedApplicationBuilder CreateForEnvironment(string environment) =>
        DistributedApplication.CreateBuilder(new DistributedApplicationOptions
        {
            Args = TestHostDefaults.GenericArguments(["--environment", environment]),
            DisableDashboard = true
        });

    /// <summary>Sets placeholder DCP paths without changing the test's host lifetime or hosted services.</summary>
    /// <param name="physicalRoot">Private fixture directory for the unused executable paths.</param>
    internal static IDistributedApplicationBuilder CreateSupervisedBuilder(string physicalRoot)
    {
        var builder = CreateForEnvironment("Testing");
        builder.Configuration["ASPIRE_ALLOW_UNSECURED_TRANSPORT"] = "true";
        builder.Configuration["DcpPublisher:CliPath"] = TestPathUtils.PathUnder(physicalRoot, "unused-dcp");
        builder.Configuration["DcpPublisher:DashboardPath"] = TestPathUtils.PathUnder(physicalRoot, "unused-dashboard");
        return builder;
    }

    /// <summary>Replaces hosted services with the resource event used by synthetic startup tests.</summary>
    /// <param name="physicalRoot">Private fixture directory for the unused executable paths.</param>
    internal static IDistributedApplicationBuilder CreateBuilder(string physicalRoot)
    {
        var builder = CreateSupervisedBuilder(physicalRoot);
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
