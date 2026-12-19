using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ForgeTrust.AppSurface.Docs;
using ForgeTrust.AppSurface.Testing;
using ForgeTrust.RazorWire.Cli;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace ForgeTrust.AppSurface.Cli.Tests;

public sealed class DocsProjectRunnerTests : IDisposable
{
    private const string RunId = "export-run";
    private const string Instance = "architecture";
    private const string DocsRoot = "/product/docs";
    private const string ViewerRoute = DocsRoot + "/_fence-assets/likec4/viewer.js";
    private const string Viewer = "export {};";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("appsurface-project-export-runner-");

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ExportsTheFrozenConsumingProject(bool explicitSeeds, bool strictHarvest)
    {
        await WriteHandoffAsync(EligibleHandoff());
        var launcher = new ProjectLauncher(HandoffPath);
        var exporter = new Exporter(writeArchive: true);
        var runner = CreateRunner(exporter, launcher);
        var args = Args(["--other"], explicitSeeds, strictHarvest: strictHarvest);
        await runner.ExportAsync(args, CancellationToken.None);

        Assert.Equal("Production", launcher.EnvironmentName);
        Assert.Equal("export", launcher.Mode);
        Assert.Equal(Instance, launcher.InstanceName);
        Assert.Equal(strictHarvest, launcher.StrictHarvest);
        Assert.True(launcher.Process.Disposed);

        var context = Assert.IsType<ExportContext>(exporter.Context);
        Assert.Equal(launcher.Process.BaseUrl, context.BaseUrl);
        Assert.Equal(args.SeedRoutesPath, context.SeedRoutesPath);
        Assert.Equal(explicitSeeds ? new[] { "/requested" } : new[] { DocsRoot }, context.InitialSeedRoutes);
        Assert.Equal(DocsRoot + "/guide", Assert.Single(context.AdditionalSeedRoutes));
        Assert.True(context.ReleaseArchiveManifestEnabled);
        Assert.NotNull(context.ReleaseArchiveManifest);

        using var routeManifest = JsonDocument.Parse(await File.ReadAllTextAsync(
            TestPathUtils.PathUnder(OutputPath, ".appsurface-docs-route-manifest.json")));
        Assert.Equal("Guide.md", routeManifest.RootElement.GetProperty("entries")[0].GetProperty("sourcePath").GetString());
        Assert.Contains(context.RedirectArtifacts, redirect => redirect.AliasRoute == DocsRoot + "/Guide.md");
        Assert.Contains(context.RedirectArtifacts, redirect => redirect.AliasRoute == DocsRoot + "/old");
    }

    [Fact]
    public async Task StrictExportRejectsFenceErrorsBeforeStartingTheCrawler()
    {
        await WriteHandoffAsync(EligibleHandoff(
        [
            new("appsurfacedocs.markdown_fence.likec4.unknown_view", "Error", "Markdown",
                "View is missing.", "The model lacks the view.", "Select a declared view.")
        ]));
        var launcher = new ProjectLauncher(HandoffPath);
        var exporter = new Exporter(writeArchive: true);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CreateRunner(exporter, launcher).ExportAsync(Args([], strictHarvest: true), CancellationToken.None));

        Assert.Contains("strict Markdown fence diagnostics", error.Message, StringComparison.Ordinal);
        Assert.Null(exporter.Context);
        Assert.True(launcher.Process.Disposed);
    }

    [Fact]
    public async Task DenialStopsBeforeTheCrawlerAndDisposesTheConsumingProcess()
    {
        await WriteHandoffAsync(AppSurfaceDocsProjectHandoffDocument.CreateExportFailure(
            RunId, Instance, DocsRoot, "/product", "The instance requires authentication."));
        var launcher = new ProjectLauncher(HandoffPath);
        var exporter = new Exporter(writeArchive: true);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CreateRunner(exporter, launcher).ExportAsync(Args([]), CancellationToken.None));

        Assert.Contains("requires authentication", error.Message, StringComparison.Ordinal);
        Assert.Null(exporter.Context);
        Assert.True(launcher.Process.Disposed);
        Assert.False(Directory.Exists(OutputPath));
    }

    [Fact]
    public async Task ReceiptFromAnotherLaunchDisposesTheConsumingProcessBeforeExport()
    {
        await WriteHandoffAsync(EligibleHandoff() with { RunId = "unrelated-run" });
        var launcher = new ProjectLauncher(HandoffPath);
        var exporter = new Exporter(writeArchive: true);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CreateRunner(exporter, launcher).ExportAsync(Args([]), CancellationToken.None));

        Assert.Contains("run identity", failure.Message, StringComparison.Ordinal);
        Assert.Null(exporter.Context);
        Assert.True(launcher.Process.Disposed);
    }

    [Fact]
    public async Task CancellationWhileReadingTheReceiptDisposesTheConsumingProcess()
    {
        using var cancellation = new CancellationTokenSource();
        await WriteHandoffAsync(EligibleHandoff());
        var launcher = new ProjectLauncher(HandoffPath, cancellation.Cancel);
        var exporter = new Exporter(writeArchive: true);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CreateRunner(exporter, launcher).ExportAsync(Args([]), cancellation.Token));

        Assert.Null(exporter.Context);
        Assert.True(launcher.Process.Disposed);
    }

    [Fact]
    public async Task StartupDeadlineIncludesTheConsumingProjectLaunch()
    {
        await WriteHandoffAsync(EligibleHandoff());
        var launcher = new ProjectLauncher(HandoffPath, () => Thread.Sleep(TimeSpan.FromMilliseconds(25)));
        var exporter = new Exporter(writeArchive: true);

        await Assert.ThrowsAsync<TimeoutException>(() =>
            CreateRunner(exporter, launcher).ExportAsync(
                Args([], startupTimeout: TimeSpan.FromMilliseconds(1)),
                CancellationToken.None));

        Assert.Null(exporter.Context);
        Assert.True(launcher.Process.Disposed);
    }

    [Fact]
    public async Task ExportThatOmitsTheReleaseManifestFailsAndDisposesTheConsumingProcess()
    {
        await WriteHandoffAsync(EligibleHandoff());
        var launcher = new ProjectLauncher(HandoffPath);
        var exporter = new Exporter(writeArchive: false);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CreateRunner(exporter, launcher).ExportAsync(Args([], environment: "Staging"), CancellationToken.None));

        Assert.Contains("required release archive manifest", error.Message, StringComparison.Ordinal);
        Assert.True(launcher.Process.Disposed);
        Assert.Equal("Staging", launcher.EnvironmentName);
    }

    [Fact]
    public async Task ReportsMissingProjectLauncher()
    {
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CreateRunner(new Exporter(writeArchive: false), null).ExportAsync(Args([]), CancellationToken.None));

        Assert.Contains("publishing is not configured", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PreviewReportsChildExitAfterTryingToOpenTheConfiguredDocsRoot()
    {
        await WriteHandoffAsync(AppSurfaceDocsProjectHandoffDocument.CreatePreview(RunId, Instance, DocsRoot));
        var launcher = new ProjectLauncher(HandoffPath);
        var browser = new BrowserThatCannotOpen();
        var runner = new AppSurfaceDocsStandaloneHostRunner(
            NullLogger<AppSurfaceDocsStandaloneHostRunner>.Instance,
            browser,
            new AppSurfaceDocsStandalonePreviewHostStarter(),
            new AppSurfaceDocsHarvestSummaryReader(),
            launcher);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            runner.RunProjectAsync(Args([]).HostArgs, CancellationToken.None));

        Assert.Contains("preview is no longer available", error.Message, StringComparison.Ordinal);
        Assert.Equal(new Uri(launcher.Process.BaseUrl + DocsRoot), browser.LastAttempt);
        Assert.Equal("Development", launcher.EnvironmentName);
        Assert.Equal("preview", launcher.Mode);
        Assert.True(launcher.Process.Disposed);
    }

    [Fact]
    public async Task PreviewRequiresAProjectLaunchAndAProjectCapableRunner()
    {
        var browser = new BrowserThatCannotOpen();
        var runner = new AppSurfaceDocsStandaloneHostRunner(
            NullLogger<AppSurfaceDocsStandaloneHostRunner>.Instance, browser);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            runner.RunProjectAsync(Args([]).HostArgs with { ProjectLaunch = null }, CancellationToken.None));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            runner.RunProjectAsync(Args([]).HostArgs, CancellationToken.None));

        Assert.Contains("publishing is not configured", error.Message, StringComparison.Ordinal);
        Assert.Null(browser.LastAttempt);
    }

    [Fact]
    public async Task StandaloneOnlyRunnerRejectsAConsumingProjectInsteadOfLaunchingAnotherHost()
    {
        IAppSurfaceDocsHostRunner runner = new StandaloneOnlyRunner();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            runner.RunProjectAsync(Args([]).HostArgs, CancellationToken.None));

        Assert.Contains("does not support consuming-project preview", error.Message, StringComparison.Ordinal);
    }

    private static AppSurfaceDocsInProcessExportRunner CreateRunner(Exporter exporter, ProjectLauncher? launcher) =>
        new(
            NullLogger<AppSurfaceDocsInProcessExportRunner>.Instance,
            exporter,
            new StandaloneHostMustNotRun(),
            NoOpAppSurfaceDocsExportContextConfigurator.Instance,
            launcher);

    private AppSurfaceDocsExportArgs Args(
        string[] arguments,
        bool explicitSeeds = false,
        string? environment = null,
        TimeSpan? startupTimeout = null,
        bool strictHarvest = false)
    {
        var host = new AppSurfaceDocsHostArgs(
            _root.FullName,
            arguments,
            startupTimeout ?? TimeSpan.FromSeconds(10),
            environment)
        {
            StrictHarvest = strictHarvest,
            ProjectLaunch = new AppSurfaceDocsProjectLaunch(
                TestPathUtils.PathUnder(_root.FullName, "consumer.csproj"), "net10.0", Instance)
        };
        return new AppSurfaceDocsExportArgs(
            host, OutputPath,
            explicitSeeds ? TestPathUtils.PathUnder(_root.FullName, "seeds.txt") : null,
            ["/requested"], ExportMode.Cdn, ExportRedirectStrategy.Html, "http://127.0.0.1:0");
    }

    private static AppSurfaceDocsProjectHandoffDocument EligibleHandoff(
        IReadOnlyList<AppSurfaceDocsProjectHandoffDiagnostic>? diagnostics = null)
    {
        diagnostics ??= [];
        AppSurfaceDocsProjectHandoffRoute[] routes =
        [
            new("Guide.md", "guide", DocsRoot + "/guide",
                [new("Guide.md", DocsRoot + "/Guide.md", "MarkdownSource")],
                [new("old", DocsRoot + "/old", "DeclaredRedirect")], true)
        ];
        AppSurfaceDocsProjectHandoffConcept[] concepts = [new("guide", "en", "architecture", "Architecture", false, false)];
        AppSurfaceDocsProjectHandoffAsset[] assets =
        [
            new("likec4", "viewer", ViewerRoute, Encoding.UTF8.GetByteCount(Viewer),
                Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Viewer))), "text/javascript")
        ];
        var digest = AppSurfaceDocsProjectHandoffV1Digest.ComputeSnapshotId(DocsRoot, "/product", routes, concepts, diagnostics, assets);
        var generation = AppSurfaceDocsProjectHandoffV1Digest.ComputeGenerationId(assets);
        return new AppSurfaceDocsProjectHandoffDocument(
            SchemaVersion: AppSurfaceDocsProjectHandoffService.SchemaVersion,
            Mode: AppSurfaceDocsProjectHandoffService.ExportMode,
            RunId: RunId,
            InstanceName: Instance,
            DocsRootPath: DocsRoot,
            RouteRootPath: "/product",
            SnapshotId: digest,
            AssetGenerationId: generation,
            ExportEligible: true,
            Rejection: null,
            Routes: routes,
            Concepts: concepts,
            Diagnostics: diagnostics,
            Assets: assets,
            MaxRewrittenFileSizeBytes: 4096);
    }

    private string HandoffPath => TestPathUtils.PathUnder(_root.FullName, "handoff.json");

    private string OutputPath => TestPathUtils.PathUnder(_root.FullName, "output");

    private Task WriteHandoffAsync(AppSurfaceDocsProjectHandoffDocument receipt) =>
        File.WriteAllTextAsync(HandoffPath, JsonSerializer.Serialize(receipt, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

    public void Dispose() => _root.Delete(recursive: true);

    private sealed class BrowserThatCannotOpen : IAppSurfaceDocsBrowserLauncher
    {
        internal Uri? LastAttempt { get; private set; }

        public Task<AppSurfaceDocsBrowserLaunchResult> TryOpenAsync(Uri url, CancellationToken cancellationToken)
        {
            LastAttempt = url;
            return Task.FromResult(AppSurfaceDocsBrowserLaunchResult.Failure("No browser is available."));
        }
    }

    private sealed class StandaloneOnlyRunner : IAppSurfaceDocsHostRunner
    {
        public Task RunAsync(string[] args, TimeSpan? startupTimeout, CancellationToken cancellationToken) =>
            throw new NotSupportedException("The caller selected a consuming project.");
    }

    private sealed class StandaloneHostMustNotRun : IAppSurfaceDocsExportHostStarter
    {
        public Task<IHost> BuildAndStartAsync(
            AppSurfaceDocsExportArgs args, string environmentName, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The project exporter unexpectedly selected a standalone host.");
    }

    private sealed class ProjectLauncher(string handoffPath, Action? onStart = null) : IAppSurfaceDocsProjectHostLauncher
    {
        internal ProjectProcess Process { get; } = new(handoffPath);
        internal string? EnvironmentName { get; private set; }
        internal string? Mode { get; private set; }
        internal string? InstanceName { get; private set; }
        internal bool StrictHarvest { get; private set; }

        public Task<IAppSurfaceDocsProjectHostProcess> StartAsync(
            AppSurfaceDocsProjectHandoffRequest request,
            CancellationToken cancellationToken)
        {
            EnvironmentName = request.EnvironmentName;
            Mode = request.HandoffMode;
            InstanceName = request.HostArgs.ProjectLaunch?.InstanceName;
            StrictHarvest = request.HostArgs.StrictHarvest;
            onStart?.Invoke();
            return Task.FromResult<IAppSurfaceDocsProjectHostProcess>(Process);
        }
    }

    private sealed class ProjectProcess(string handoffPath) : IAppSurfaceDocsProjectHostProcess
    {
        public string HandoffPath { get; } = handoffPath;
        public string BaseUrl => "http://127.0.0.1:5017";
        public string RunId => DocsProjectRunnerTests.RunId;
        public bool HasExited => Disposed;
        internal bool Disposed { get; private set; }

        public Task WaitForExitAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Exporter(bool writeArchive) : IRazorWireStaticExporter
    {
        internal ExportContext? Context { get; private set; }

        public async Task ExportAsync(ExportContext context, CancellationToken cancellationToken)
        {
            Context = context;
            if (!writeArchive)
            {
                return;
            }

            var viewerPath = TestPathUtils.PathUnder(context.OutputPath, "product", "docs", "_fence-assets", "likec4", "viewer.js");
            Directory.CreateDirectory(Path.GetDirectoryName(viewerPath)!);
            await File.WriteAllTextAsync(viewerPath, Viewer, cancellationToken);
            Assert.Equal(2, context.ReleaseArchiveArtifactFinalizers.Count);
            await context.ReleaseArchiveArtifactFinalizers[1](context, cancellationToken);

            context.ReleaseArchiveManifest = await ReleaseArchiveManifestWriter.WriteAsync(context.OutputPath, cancellationToken);
        }
    }
}
