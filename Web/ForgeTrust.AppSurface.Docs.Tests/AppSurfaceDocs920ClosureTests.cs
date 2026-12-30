using System.Diagnostics;
using System.Net;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using ForgeTrust.AppSurface.Config;
using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.Core.Defaults;
using ForgeTrust.AppSurface.Docs;
using ForgeTrust.AppSurface.Docs.Services;
using ForgeTrust.AppSurface.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Mvc.Razor.RuntimeCompilation;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;
using Xunit.Abstractions;

namespace ForgeTrust.AppSurface.Docs.Tests;

[Route("_appsurface920")]
public sealed class AppSurfaceDocs920RazorController : Controller
{
    [HttpGet("compiled-razor")]
    public IActionResult CompiledRazor()
    {
        return View("~/Web/ForgeTrust.AppSurface.Docs.Tests/TestData/AppSurfaceDocs920Closure/compiled-razor.cshtml");
    }
}

[Collection(AppSurfaceDocs920LifetimeCollection.Name)]
public sealed class AppSurfaceDocs920ClosureTests(ITestOutputHelper output)
{
    private const int GateHostCount = 385;
    private const int DiagnosticHostCount = 12;
    private const int MaximumCollectionPasses = 8;
    private const string DiagnosticSelectionVariable = "APPSURFACE_920_DIAGNOSTIC";
    private const string CpuModeVariable = "APPSURFACE_920_CPU_MODE";
    private const string SourceMarker = "APP_SURFACE_920_SOURCE_RENDERED";
    private const string RazorViewMarker = "APP_SURFACE_920_COMPILED_RAZOR_VIEW";
    private const string ConfigValue = "config-provider-live";
    private const string SourceFileName = "closure-proof.md";
    private const string DetailsPath = "/docs/closure-proof";
    private const string RazorFixturePath = "/_appsurface920/compiled-razor";
    private static readonly string HostContentRoot = TestPathUtils.PathUnder(
        AppContext.BaseDirectory, "TestData", "ClosureHost");
    private static readonly string SourceRoot = TestPathUtils.PathUnder(
        AppContext.BaseDirectory, "TestData", "AppSurfaceDocs920Closure");
    private static readonly string RelativeDetailsViewPath = TestPathUtils.RelativePath(
        "Web", "ForgeTrust.AppSurface.Docs", "Views", "Docs", "Details.cshtml");
    private static readonly string RelativeFixtureViewPath = TestPathUtils.RelativePath(
        "Web", "ForgeTrust.AppSurface.Docs.Tests", "TestData", "AppSurfaceDocs920Closure", "compiled-razor.cshtml");

    [Fact]
    public void DevelopmentLifecycle_UsesInvocationChoiceForDefaultJson()
    {
        using var invocation = new ConfigurationManager();
        invocation.AddEnvironmentVariables("ASPNETCORE_").AddEnvironmentVariables("DOTNET_");
        var expected = invocation.GetValue("hostBuilder:reloadConfigOnChange", false);
        using var host = CreateHostBuilder(HostVariant.Default).Build();
        var config = Assert.IsAssignableFrom<IConfigurationRoot>(host.Services.GetRequiredService<IConfiguration>());
        var providers = config.Providers.OfType<JsonConfigurationProvider>()
            .Where(provider => provider.Source.Path is "appsettings.json" or "appsettings.Development.json").ToArray();
        Assert.Contains(providers, provider => provider.Source.Path == "appsettings.json");
        Assert.All(providers, provider => Assert.Equal(expected, provider.Source.ReloadOnChange));
    }

    [Fact]
    public async Task Development_default_385_host_lifecycle_releases_all_service_providers()
    {
        var (providerReferences, peakWorkingSetBytes) = await Task.Run(RunGateCyclesOutsideTestStack);
        var survivingProviders = CollectSurvivingProviders(providerReferences);
        output.WriteLine(
            $"Gate completed {providerReferences.Count}/{GateHostCount} hosts; " +
            $"surviving service providers {survivingProviders.Length}/{GateHostCount}; " +
            $"surviving host cycles [{string.Join(", ", survivingProviders)}]; " +
            $"peak working set {peakWorkingSetBytes / 1024 / 1024} MiB; " +
            $"runtime {RuntimeInformation.FrameworkDescription}; " +
            $"TestHost {typeof(TestServer).Assembly.GetName().Version}.");

        Assert.Equal(GateHostCount, providerReferences.Count);
        Assert.Empty(survivingProviders);
    }

    // The caller can collect after this worker frame has returned. The last host's async disposal can complete
    // inline on a continuation that still has the provider on its stack.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private (List<WeakReference> References, long PeakWorkingSetBytes) RunGateCyclesOutsideTestStack() =>
        RunGateCyclesAsync().GetAwaiter().GetResult();

    private async Task<(List<WeakReference> References, long PeakWorkingSetBytes)> RunGateCyclesAsync()
    {
        var providerReferences = new List<WeakReference>(GateHostCount);
        var peakWorkingSetBytes = ReadCurrentWorkingSetBytes();
        var startup = TimeSpan.Zero;
        var razor = TimeSpan.Zero;
        var docs = TimeSpan.Zero;

        for (var completedCycles = 0; completedCycles < GateHostCount; completedCycles++)
        {
            // Include one ordinary cold start. Later hosts still own every service and watcher.
            var evidence = await RunHostCycleAsync(HostVariant.Default, discoverActionsFirst: completedCycles > 0);
            startup += evidence.Startup.Wall;
            razor += evidence.RazorRequest.Wall;
            docs += evidence.UsableDocs.Wall;
            providerReferences.Add(evidence.ProviderReference);
            var workingSetBytes = ReadCurrentWorkingSetBytes();
            peakWorkingSetBytes = Math.Max(peakWorkingSetBytes, workingSetBytes);

            if ((completedCycles + 1) % 50 == 0)
            {
                output.WriteLine(
                    $"Completed {completedCycles + 1}/{GateHostCount} Development TestServer host cycles; " +
                    $"working set {workingSetBytes / 1024 / 1024} MiB.");
            }
        }

        output.WriteLine($"Elapsed across {providerReferences.Count} hosts including MVC discovery in startup. " +
            $"Startup {startup.TotalSeconds:F2}s, Razor requests {razor.TotalSeconds:F2}s, Docs requests {docs.TotalSeconds:F2}s.");
        return (providerReferences, peakWorkingSetBytes);
    }

    [DiagnosticFact(DiagnosticSelectionVariable)]
    [Trait("Category", "AppSurface920Diagnostic")]
    public async Task Upstream_timer_retention_diagnostic_runs_only_when_selected()
    {
        var selection = Environment.GetEnvironmentVariable(DiagnosticSelectionVariable);
        var variant = selection switch
        {
            "rate-limiter" => HostVariant.RateLimiter,
            "http-client-factory" => HostVariant.HttpClientFactory,
            _ => throw new InvalidOperationException(
                $"Set {DiagnosticSelectionVariable} to 'rate-limiter' or 'http-client-factory'.")
        };

        var timerCountBefore = Timer.ActiveCount;
        var providerReferences = new List<WeakReference>(DiagnosticHostCount);
        TimeSpan? handlerLifetime = null;

        for (var index = 0; index < DiagnosticHostCount; index++)
        {
            var evidence = await RunHostCycleAsync(variant);
            providerReferences.Add(evidence.ProviderReference);
            handlerLifetime ??= evidence.HandlerLifetime;
        }

        var immediateTimerCount = Timer.ActiveCount;
        var immediateSurvivors = CollectSurvivingProviders(providerReferences);
        output.WriteLine(
            $"Diagnostic {selection}; hosts {providerReferences.Count}; " +
            $"provider survivors after bounded GC {immediateSurvivors.Length}; " +
            $"Timer.ActiveCount before {timerCountBefore}, immediate {immediateTimerCount}; " +
            $"runtime {RuntimeInformation.FrameworkDescription}; " +
            $"TestHost {typeof(TestServer).Assembly.GetName().Version}; " +
            $"HTTP assembly {typeof(HttpClientFactoryOptions).Assembly.GetName().Version}.");

        var observationDelay = handlerLifetime is { } lifetime
            ? lifetime + TimeSpan.FromSeconds(20)
            : TimeSpan.FromSeconds(5);
        await Task.Delay(observationDelay);

        var laterTimerCount = Timer.ActiveCount;
        var laterSurvivors = CollectSurvivingProviders(providerReferences);
        output.WriteLine(
            $"Diagnostic {selection} after {observationDelay}; " +
            $"provider survivors {laterSurvivors.Length}; Timer.ActiveCount {laterTimerCount}; " +
            $"default handler lifetime {handlerLifetime?.ToString() ?? "not applicable"}.");

        Assert.Equal(DiagnosticHostCount, providerReferences.Count);
    }

    [DiagnosticFact(CpuModeVariable)]
    [Trait("Category", "AppSurface920Diagnostic")]
    public async Task Warmup_cpu_sample_runs_one_explicit_mode_per_process()
    {
        var selection = Environment.GetEnvironmentVariable(CpuModeVariable);
        var variant = selection switch
        {
            "background" => HostVariant.Default,
            "disabled" => HostVariant.WarmupDisabled,
            _ => throw new InvalidOperationException(
                $"Set {CpuModeVariable} to 'background' or 'disabled'.")
        };

        var evidence = await RunHostCycleAsync(variant, measureStartupCpu: true);
        var survivors = CollectSurvivingProviders([evidence.ProviderReference]);
        output.WriteLine(
            $"CPU sample {selection}; build-and-start CPU {evidence.Startup.Cpu.TotalMilliseconds:F2} ms; " +
            $"build-and-start wall {evidence.Startup.Wall.TotalMilliseconds:F2} ms; " +
            $"independent Razor response CPU {evidence.RazorRequest.Cpu.TotalMilliseconds:F2} ms; " +
            $"independent Razor response wall {evidence.RazorRequest.Wall.TotalMilliseconds:F2} ms; " +
            $"first Docs response CPU {evidence.FirstDocsResponse.Cpu.TotalMilliseconds:F2} ms; " +
            $"first Docs response wall {evidence.FirstDocsResponse.Wall.TotalMilliseconds:F2} ms; " +
            $"first Docs status {(int)evidence.FirstDocsStatusCode}; " +
            $"first Docs contained usable content {evidence.FirstDocsContainedSource}; " +
            $"usable Docs content CPU {evidence.UsableDocs.Cpu.TotalMilliseconds:F2} ms; " +
            $"usable Docs content wall {evidence.UsableDocs.Wall.TotalMilliseconds:F2} ms; " +
            $"provider survivors after bounded GC {survivors.Length}; " +
            $"runtime {RuntimeInformation.FrameworkDescription}; " +
            $"TestHost {typeof(TestServer).Assembly.GetName().Version}.");
        output.WriteLine("Compiled-only Razor comparison is unmeasured because no production opt-out is approved.");

        Assert.Equal(HttpStatusCode.OK, evidence.RazorStatusCode);
        Assert.True(evidence.RazorContainedMarker);
        Assert.Equal(HttpStatusCode.OK, evidence.FirstDocsStatusCode);
        Assert.True(evidence.UsableDocsContainedSource);
    }

    [Theory]
    [InlineData(true, 1, 0)]
    [InlineData(false, 2, 1)]
    public async Task Docs_retry_delays_only_between_unsuccessful_retries(
        bool firstRetrySucceeds,
        int expectedRequestCount,
        int expectedDelayCount)
    {
        var requestCount = 0;
        var delayCount = 0;

        var response = await RetryDocsUntilSourceAsync(
            (Body: "not-ready", StatusCode: HttpStatusCode.OK),
            _ =>
            {
                requestCount++;
                var body = firstRetrySucceeds || requestCount > 1
                    ? SourceMarker
                    : "still-not-ready";
                return Task.FromResult((Body: body, StatusCode: HttpStatusCode.OK));
            },
            _ =>
            {
                delayCount++;
                return Task.CompletedTask;
            },
            CancellationToken.None);

        Assert.Equal(expectedRequestCount, requestCount);
        Assert.Equal(expectedDelayCount, delayCount);
        Assert.Equal(SourceMarker, response.Body);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<HostCycleEvidence> RunHostCycleAsync(
        HostVariant variant,
        bool measureStartupCpu = false,
        bool discoverActionsFirst = false)
    {
        using var process = measureStartupCpu ? Process.GetCurrentProcess() : null;
        var startupStart = StartTiming();
        var builder = CreateHostBuilder(variant);
        using var host = builder.Build();
        var providerReference = new WeakReference(host.Services, trackResurrection: false);
        var started = false;
        TimeSpan? handlerLifetime = null;
        HttpStatusCode razorStatusCode = default;
        HttpStatusCode firstDocsStatusCode = default;
        var razorResponseBody = string.Empty;
        var firstDocsResponseBody = string.Empty;
        string usableDocsResponseBody;
        HostPhaseTiming startupTiming;
        HostPhaseTiming razorTiming;
        HostPhaseTiming firstDocsTiming;
        HostPhaseTiming usableDocsTiming;

        try
        {
            if (discoverActionsFirst)
            {
                // MVC subscribes to Razor changes when it discovers the actions. Establish that
                // subscription before status-page validation probes missing views, so those lookups
                // can use this host's active watcher instead of repeatedly starting and stopping it.
                _ = host.Services.GetRequiredService<IActionDescriptorCollectionProvider>().ActionDescriptors;
            }

            await host.StartAsync();
            started = true;
            startupTiming = ReadTiming(startupStart);

            var services = host.Services;
            AssertDevelopmentEnvironment(services);
            AssertRuntimeCompilationSources(services);
            AssertConfigProviderResolution(services);
            AssertDefaultWarmupMode(services, variant);

            if (variant == HostVariant.HttpClientFactory)
            {
                var factoryOptions = services.GetRequiredService<IOptions<HttpClientFactoryOptions>>().Value;
                handlerLifetime = factoryOptions.HandlerLifetime;
                using var factoryClient = services.GetRequiredService<IHttpClientFactory>().CreateClient("closure-diagnostic");
            }

            using var client = host.GetTestServer().CreateClient();
            var razorStart = StartTiming();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using (var razorResponse = await client.GetAsync(RazorFixturePath, timeout.Token))
            {
                razorResponseBody = await razorResponse.Content.ReadAsStringAsync(timeout.Token);
                razorStatusCode = razorResponse.StatusCode;
            }

            razorTiming = ReadTiming(razorStart);
            Assert.Equal(HttpStatusCode.OK, razorStatusCode);
            Assert.Contains(RazorViewMarker, razorResponseBody, StringComparison.Ordinal);

            // The CPU comparison measures the first Docs request before waiting for warmup.
            if (!measureStartupCpu)
            {
                await AssertWarmedSourceAsync(services, timeout.Token);
            }

            var docsStart = StartTiming();
            using (var firstDocsResponse = await client.GetAsync(DetailsPath, timeout.Token))
            {
                firstDocsResponseBody = await firstDocsResponse.Content.ReadAsStringAsync(timeout.Token);
                firstDocsStatusCode = firstDocsResponse.StatusCode;
            }

            firstDocsTiming = ReadTiming(docsStart);

            var usableDocsResponse = await RetryDocsUntilSourceAsync(
                (Body: firstDocsResponseBody, StatusCode: firstDocsStatusCode),
                async cancellationToken =>
                {
                    using var docsResponse = await client.GetAsync(DetailsPath, cancellationToken);
                    return (
                        Body: await docsResponse.Content.ReadAsStringAsync(cancellationToken),
                        StatusCode: docsResponse.StatusCode);
                },
                cancellationToken => Task.Delay(TimeSpan.FromMilliseconds(25), cancellationToken),
                timeout.Token);

            usableDocsTiming = ReadTiming(docsStart);
            usableDocsResponseBody = usableDocsResponse.Body;

            Assert.Equal(HttpStatusCode.OK, firstDocsStatusCode);
            Assert.Equal(HttpStatusCode.OK, usableDocsResponse.StatusCode);
        }
        finally
        {
            if (started)
            {
                await host.StopAsync();
            }
        }

        return new HostCycleEvidence(
            providerReference,
            startupTiming,
            razorTiming,
            razorStatusCode,
            razorResponseBody.Contains(RazorViewMarker, StringComparison.Ordinal),
            firstDocsTiming,
            firstDocsStatusCode,
            firstDocsResponseBody.Contains(SourceMarker, StringComparison.Ordinal),
            usableDocsTiming,
            usableDocsResponseBody.Contains(SourceMarker, StringComparison.Ordinal),
            handlerLifetime);

        (TimeSpan Cpu, long Timestamp) StartTiming() =>
            (process?.TotalProcessorTime ?? TimeSpan.Zero, Stopwatch.GetTimestamp());

        HostPhaseTiming ReadTiming((TimeSpan Cpu, long Timestamp) start) =>
            new((process?.TotalProcessorTime ?? TimeSpan.Zero) - start.Cpu, Stopwatch.GetElapsedTime(start.Timestamp));
    }

    private static async Task<(string Body, HttpStatusCode StatusCode)> RetryDocsUntilSourceAsync(
        (string Body, HttpStatusCode StatusCode) firstResponse,
        Func<CancellationToken, Task<(string Body, HttpStatusCode StatusCode)>> request,
        Func<CancellationToken, Task> delay,
        CancellationToken cancellationToken)
    {
        if (firstResponse.Body.Contains(SourceMarker, StringComparison.Ordinal))
        {
            return firstResponse;
        }

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var response = await request(cancellationToken);
            if (response.Body.Contains(SourceMarker, StringComparison.Ordinal))
            {
                return response;
            }

            await delay(cancellationToken);
        }
    }

    private static IHostBuilder CreateHostBuilder(HostVariant variant)
    {
        var args = CreateHostArguments(variant);
        var context = new StartupContext(
            args,
            new AppSurfaceDocs920RootModule(variant),
            EnvironmentProvider: new DefaultEnvironmentProvider(args));
        var builder = ((IAppSurfaceStartup)new AppSurfaceDocs920Startup()).CreateHostBuilder(context);
        builder.UseContentRoot(HostContentRoot);
        builder.ConfigureWebHost(webBuilder =>
        {
            webBuilder.UseEnvironment(Environments.Development);
            webBuilder.UseTestServer();
        });

        return builder.WithTestWebConfigurationDefaults();
    }

    private static string[] CreateHostArguments(HostVariant variant)
    {
        var arguments = new List<string>
        {
            "--environment=Development",
            // Keep warnings and the per-cycle assertions without repeating request logs for all 385 hosts.
            "--Logging:LogLevel:Default=Warning",
            $"--AppSurfaceDocs:Source:RepositoryRoot={SourceRoot}",
            // This fixture contains one Markdown page and has no Python source boundary.
            "--AppSurfaceDocs:Harvest:Python:Enabled=false",
            $"--AppSurfaceDocs:Harvest:Paths:IncludeGlobs:0={SourceFileName}"
        };

        if (variant == HostVariant.WarmupDisabled)
        {
            arguments.Add("--AppSurfaceDocs:Harvest:StartupMode=Disabled");
        }

        return [.. arguments];
    }

    private static void AssertDevelopmentEnvironment(IServiceProvider services)
    {
        var hostEnvironment = services.GetRequiredService<IHostEnvironment>();
        var webHostEnvironment = services.GetRequiredService<IWebHostEnvironment>();
        var appSurfaceEnvironment = services.GetRequiredService<IEnvironmentProvider>();
        var startupContext = services.GetRequiredService<StartupContext>();

        Assert.Equal(Environments.Development, hostEnvironment.EnvironmentName);
        Assert.Equal(Environments.Development, webHostEnvironment.EnvironmentName);
        Assert.Equal(Environments.Development, appSurfaceEnvironment.Environment);
        Assert.True(appSurfaceEnvironment.IsDevelopment);
        Assert.Equal(Environments.Development, startupContext.EnvironmentProvider.Environment);
        Assert.True(startupContext.IsDevelopment);
    }

#pragma warning disable ASPDEPR003 // Verify the public runtime-compilation file providers enabled by Development.
    private static void AssertRuntimeCompilationSources(IServiceProvider services)
    {
        var options = services.GetRequiredService<IOptions<MvcRazorRuntimeCompilationOptions>>().Value;
        Assert.Contains(options.FileProviders, provider => provider.GetFileInfo(RelativeDetailsViewPath).Exists);
        Assert.Contains(options.FileProviders, provider => provider.GetFileInfo(RelativeFixtureViewPath).Exists);
    }
#pragma warning restore ASPDEPR003

    private static void AssertConfigProviderResolution(IServiceProvider services)
    {
        var value = services.GetRequiredService<IConfigManager>().GetValue<string>(
            Environments.Development,
            AppSurfaceConfigKey.Parse("AppSurface920:ResolvedValue"));

        Assert.Equal(ConfigValue, value);
    }

    private static void AssertDefaultWarmupMode(IServiceProvider services, HostVariant variant)
    {
        var options = services.GetRequiredService<IOptions<AppSurfaceDocsOptions>>().Value;
        var expectedMode = variant == HostVariant.WarmupDisabled
            ? AppSurfaceDocsHarvestStartupMode.Disabled
            : AppSurfaceDocsHarvestStartupMode.Background;

        Assert.Equal(expectedMode, options.Harvest.StartupMode);
    }

    private static async Task AssertWarmedSourceAsync(
        IServiceProvider services,
        CancellationToken cancellationToken)
    {
        var docs = await services.GetRequiredService<DocAggregator>().GetDocsAsync(cancellationToken);
        var source = Assert.Single(docs);

        Assert.Equal(SourceFileName, source.Path);
        Assert.Equal("AppSurface 920 closure fixture", source.Title);
    }

    private static long ReadCurrentWorkingSetBytes()
    {
        using var process = Process.GetCurrentProcess();
        return process.WorkingSet64;
    }

    private static int[] CollectSurvivingProviders(IReadOnlyCollection<WeakReference> providerReferences)
    {
        var survivingProviders = GetSurvivingCycles();
        for (var pass = 0; pass < MaximumCollectionPasses && survivingProviders.Length > 0; pass++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            survivingProviders = GetSurvivingCycles();
        }

        return survivingProviders;

        int[] GetSurvivingCycles() => providerReferences
            .Select((reference, index) => reference.IsAlive ? index + 1 : 0)
            .Where(cycle => cycle != 0)
            .ToArray();
    }

    private enum HostVariant
    {
        Default,
        WarmupDisabled,
        RateLimiter,
        HttpClientFactory
    }

    private sealed class AppSurfaceDocs920RootModule(HostVariant variant) : IAppSurfaceWebModule
    {
        public AppSurfaceDocs920RootModule()
            : this(HostVariant.Default)
        {
        }

        public bool IncludeAsApplicationPart => true;

        public void ConfigureServices(StartupContext context, IServiceCollection services)
        {
            if (variant == HostVariant.RateLimiter)
            {
                services.AddRateLimiter(_ => { });
            }

            if (variant == HostVariant.HttpClientFactory)
            {
                services.AddHttpClient();
            }
        }

        public void RegisterDependentModules(ModuleDependencyBuilder builder)
        {
            builder.AddModule<AppSurfaceDocsWebModule>();
            builder.AddModule<AppSurfaceConfigModule>();
        }

        public void ConfigureHostBeforeServices(StartupContext context, IHostBuilder builder)
        {
        }

        public void ConfigureHostAfterServices(StartupContext context, IHostBuilder builder)
        {
        }

        public void ConfigureEndpointAwareMiddleware(StartupContext context, IApplicationBuilder app)
        {
            if (variant == HostVariant.RateLimiter)
            {
                app.UseRateLimiter();
            }
        }
    }

    private sealed class AppSurfaceDocs920Startup : WebStartup<AppSurfaceDocs920RootModule>
    {
    }

    /// <summary>Reports an unselected manual diagnostic as skipped during test discovery.</summary>
    private sealed class DiagnosticFactAttribute : FactAttribute
    {
        public DiagnosticFactAttribute(string selector)
        {
            if (Environment.GetEnvironmentVariable(selector) is null)
            {
                Skip = $"Set {selector} to run this diagnostic.";
            }
        }
    }

    private readonly record struct HostPhaseTiming(TimeSpan Cpu, TimeSpan Wall);

    private sealed record HostCycleEvidence(
        WeakReference ProviderReference,
        HostPhaseTiming Startup,
        HostPhaseTiming RazorRequest,
        HttpStatusCode RazorStatusCode,
        bool RazorContainedMarker,
        HostPhaseTiming FirstDocsResponse,
        HttpStatusCode FirstDocsStatusCode,
        bool FirstDocsContainedSource,
        HostPhaseTiming UsableDocs,
        bool UsableDocsContainedSource,
        TimeSpan? HandlerLifetime);
}

[CollectionDefinition(AppSurfaceDocs920LifetimeCollection.Name, DisableParallelization = true)]
public sealed class AppSurfaceDocs920LifetimeCollection
{
    internal const string Name = "AppSurface #920 host lifetime";
}
