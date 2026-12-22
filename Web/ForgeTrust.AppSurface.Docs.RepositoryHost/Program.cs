using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.Docs;
using ForgeTrust.AppSurface.Docs.LikeC4;
using ForgeTrust.AppSurface.Web;

await new RepositoryDocsStartup()
    .WithOptions(options =>
    {
        options.StartupTimeout = TimeSpan.FromSeconds(30);
        options.Errors.UseConventionalBrowserStatusPages();
    })
    .RunAsync(args);

internal sealed class RepositoryDocsStartup : WebStartup<RepositoryDocsModule>;

internal sealed class RepositoryDocsModule : IAppSurfaceWebModule
{
    public bool IncludeAsApplicationPart => true;

    public void RegisterDependentModules(ModuleDependencyBuilder builder) =>
        builder.AddModule<AppSurfaceDocsWebModule>();

    public void ConfigureServices(StartupContext context, IServiceCollection services)
    {
        services.AddAppSurfaceDocsLikeC4();
        services.AddAppSurfaceDocsProjectExportHandoff();
    }

    public void ConfigureHostBeforeServices(StartupContext context, IHostBuilder builder) { }

    public void ConfigureHostAfterServices(StartupContext context, IHostBuilder builder) { }

    public void ConfigureWebOptions(StartupContext context, WebOptions options) { }
}
