using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FakeItEasy;
using ForgeTrust.AppSurface.Docs;
using ForgeTrust.AppSurface.Docs.Models;
using ForgeTrust.AppSurface.Docs.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace ForgeTrust.AppSurface.Docs.Tests;

public sealed class AppSurfaceDocsProjectHandoffTests : IDisposable
{
    private const string ModuleSource = "export default { name: 'handoff-fixture' };";
    private const string ModuleAssetId = "module-v1";
    private const string ModuleProviderId = "handofftest";
    private readonly string _root = Directory.CreateTempSubdirectory("appsurface-project-handoff-").FullName;

    [Fact]
    public void AddAppSurfaceDocsProjectExportHandoff_ShouldRegisterProducerAndDeduplicatingEndpointRegistry()
    {
        var services = new ServiceCollection();
        services.AddAppSurfaceDocsProjectExportHandoff();
        services.AddAppSurfaceDocsProjectExportHandoff();

        var producer = Assert.Single(services, descriptor =>
            descriptor.ServiceType == typeof(IHostedService)
            && descriptor.ImplementationType == typeof(AppSurfaceDocsProjectHandoffService));
        Assert.Equal(ServiceLifetime.Singleton, producer.Lifetime);

        using var serviceProvider = services.BuildServiceProvider();
        var registry = serviceProvider.GetRequiredService<AppSurfaceDocsProjectExportEndpointRegistry>();
        var endpoints = CreateExportEndpoints("default", allowAnonymous: true);
        var routeBuilder = CreateEndpointRouteBuilder(endpoints);

        registry.Register(routeBuilder);
        registry.Register(routeBuilder);

        Assert.Equal(4, registry.GetEndpoints().Count);
    }

    [Fact]
    public void HandoffService_ShouldValidateConstructorDependencies()
    {
        var configuration = new ConfigurationBuilder().Build();
        using var services = new ServiceCollection().BuildServiceProvider();
        using var applicationLifetime = new TestHostApplicationLifetime();
        var logger = NullLogger<AppSurfaceDocsProjectHandoffService>.Instance;

        Assert.Throws<ArgumentNullException>(() =>
            new AppSurfaceDocsProjectHandoffService(null!, services, applicationLifetime, logger));
        Assert.Throws<ArgumentNullException>(() =>
            new AppSurfaceDocsProjectHandoffService(configuration, null!, applicationLifetime, logger));
        Assert.Throws<ArgumentNullException>(() =>
            new AppSurfaceDocsProjectHandoffService(configuration, services, null!, logger));
        Assert.Throws<ArgumentNullException>(() =>
            new AppSurfaceDocsProjectHandoffService(configuration, services, applicationLifetime, null!));
    }

    [Fact]
    public async Task IsAnonymousEligibleAsync_ShouldFailClosedForMissingRolesUnsupportedRequirementsAndUnavailablePolicyServices()
    {
        using var services = new ServiceCollection().BuildServiceProvider();

        var missingRole = await AppSurfaceDocsProjectHandoffService.IsAnonymousEligibleAsync(
            services,
            "default",
            [],
            CancellationToken.None);
        Assert.False(missingRole.Eligible);
        Assert.Contains("role 'Index' could not be identified", missingRole.Reason, StringComparison.Ordinal);

        var unsupportedRequirement = await AppSurfaceDocsProjectHandoffService.IsAnonymousEligibleAsync(
            services,
            "default",
            CreateExportEndpoints("default", allowAnonymous: false, addUnsupportedRequirementOnIndex: true),
            CancellationToken.None);
        Assert.False(unsupportedRequirement.Eligible);
        Assert.Contains("authorization requirements", unsupportedRequirement.Reason, StringComparison.Ordinal);

        var unavailablePolicyServices = await AppSurfaceDocsProjectHandoffService.IsAnonymousEligibleAsync(
            services,
            "default",
            CreateExportEndpoints("default", allowAnonymous: false),
            CancellationToken.None);
        Assert.False(unavailablePolicyServices.Eligible);
        Assert.Contains("could not be evaluated", unavailablePolicyServices.Reason, StringComparison.Ordinal);

        var openServices = new ServiceCollection();
        openServices.AddAuthorization();
        using var openServiceProvider = openServices.BuildServiceProvider();
        var noHostPolicy = await AppSurfaceDocsProjectHandoffService.IsAnonymousEligibleAsync(
            openServiceProvider,
            "default",
            CreateExportEndpoints("default", allowAnonymous: false),
            CancellationToken.None);
        Assert.True(noHostPolicy.Eligible);
    }

    [Fact]
    public async Task StartedAsync_WithoutHandoffMode_ShouldLeaveReceiptDestinationUntouched()
    {
        Directory.CreateDirectory(HandoffDirectory);
        var destination = TestPathUtils.PathUnder(HandoffDirectory, "handoff.json");
        var configuration = CreateConfiguration(mode: null, destination);
        using var serviceProvider = new ServiceCollection().BuildServiceProvider();

        await RunAfterApplicationStartedAsync(configuration, serviceProvider);

        Assert.False(File.Exists(destination));
    }

    [Fact]
    public async Task StartedAsync_PreviewMode_ShouldPublishTheSelectedDocsRootWithoutExportMetadata()
    {
        Directory.CreateDirectory(HandoffDirectory);
        var destination = TestPathUtils.PathUnder(HandoffDirectory, "handoff.json");
        var configuration = CreateConfiguration("preview", destination, "preview-run");
        await using var serviceProvider = BuildDocsServices(configuration);

        await RunAfterApplicationStartedAsync(configuration, serviceProvider, startedBeforeHostedService: true);

        using var receipt = await ReadReceiptAsync(destination);
        var document = receipt.RootElement;
        Assert.Equal(1, document.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("preview", document.GetProperty("mode").GetString());
        Assert.Equal("preview-run", document.GetProperty("runId").GetString());
        Assert.Equal("default", document.GetProperty("instanceName").GetString());
        Assert.Equal("/manuals/next", document.GetProperty("docsRootPath").GetString());
        Assert.False(document.TryGetProperty("routeRootPath", out _));
        Assert.False(document.TryGetProperty("routes", out _));
        Assert.False(document.TryGetProperty("assets", out _));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite,
                File.GetUnixFileMode(destination));
        }
    }

    [Theory]
    [InlineData("broken", true, true)]
    [InlineData("broken", false, false)]
    [InlineData("healthy", true, false)]
    public async Task StartedAsync_NamedPreviewChecksOnlyTheSelectedInstanceWhenStrict(
        string selectedInstance,
        bool strict,
        bool expectedFailure)
    {
        Directory.CreateDirectory(HandoffDirectory);
        var destination = TestPathUtils.PathUnder(HandoffDirectory, "handoff.json");
        var configuration = CreateConfiguration("preview", destination, "named-preview", strict);
        configuration[AppSurfaceDocsProjectHandoffService.InstanceConfigurationKey] = selectedInstance;

        var healthyRoot = TestPathUtils.PathUnder(_root, "healthy");
        var brokenRoot = TestPathUtils.PathUnder(_root, "broken");
        Directory.CreateDirectory(healthyRoot);
        Directory.CreateDirectory(brokenRoot);
        var instances = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Healthy:Source:RepositoryRoot"] = healthyRoot,
            ["Healthy:Routing:RouteRootPath"] = "/healthy",
            ["Healthy:Routing:DocsRootPath"] = "/healthy/docs",
            ["Broken:Source:RepositoryRoot"] = brokenRoot,
            ["Broken:Routing:RouteRootPath"] = "/broken",
            ["Broken:Routing:DocsRootPath"] = "/broken/docs"
        }).Build();

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ContentRootPath = _root,
            EnvironmentName = Environments.Development
        });
        builder.Services.AddControllersWithViews();
        var healthy = builder.Services.AddAppSurfaceDocs(
            "healthy",
            instances.GetSection("Healthy"),
            new AppSurfaceDocsInstanceDeclaration.HarvestTestInputs([]));
        var broken = builder.Services.AddAppSurfaceDocs(
            "broken",
            instances.GetSection("Broken"),
            new AppSurfaceDocsInstanceDeclaration.HarvestTestInputs([new FailedHandoffHarvester()]));
        builder.Services.AddAppSurfaceDocsProjectExportHandoff();
        builder.Services.AddSingleton(CreateServer("http://127.0.0.1:5010"));

        await using var app = builder.Build();
        var endpoints = (IEndpointRouteBuilder)app;
        healthy.MapEndpoints(endpoints);
        broken.MapEndpoints(endpoints);
        endpoints.FinalizeAppSurfaceDocsInstances();

        await RunAfterApplicationStartedAsync(configuration, app.Services);

        using var receipt = await ReadReceiptAsync(destination);
        var document = receipt.RootElement;
        Assert.Equal(selectedInstance, document.GetProperty("instanceName").GetString());
        Assert.Equal($"/{selectedInstance}/docs", document.GetProperty("docsRootPath").GetString());
        Assert.Equal(expectedFailure, document.TryGetProperty("rejection", out var rejection));
        if (expectedFailure)
        {
            Assert.Contains("strict preview", rejection.GetString(), StringComparison.Ordinal);
            Assert.Contains("Failing diagnostic codes include", rejection.GetString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task StartedAsync_CanceledBeforeApplicationStarted_ShouldNotPublishReceipt()
    {
        Directory.CreateDirectory(HandoffDirectory);
        var destination = TestPathUtils.PathUnder(HandoffDirectory, "handoff.json");
        var configuration = CreateConfiguration("preview", destination, "canceled-run");
        using var serviceProvider = new ServiceCollection().BuildServiceProvider();
        using var applicationLifetime = new TestHostApplicationLifetime();
        using var handoff = new AppSurfaceDocsProjectHandoffService(
            configuration,
            serviceProvider,
            applicationLifetime,
            NullLogger<AppSurfaceDocsProjectHandoffService>.Instance);

        await handoff.StartAsync(CancellationToken.None);
        await applicationLifetime.ApplicationStartedTokenRead.WaitAsync(TimeSpan.FromSeconds(10));
        await handoff.StopAsync(CancellationToken.None);

        Assert.True(handoff.ExecuteTask!.IsCompletedSuccessfully);
        Assert.False(File.Exists(destination));
    }

    [Theory]
    [InlineData("preview", "http://127.0.0.1:5010", null, true)]
    [InlineData("export", "https://[::1]:5011", null, true)]
    [InlineData("preview", null, null, false)]
    [InlineData("export", "http://127.0.0.1:5010", "http://0.0.0.0:5011", false)]
    [InlineData("preview", "http://127.0.0.1:5010", "http://[::1]:5011", false)]
    [InlineData("preview", "http://0.0.0.0:5010", null, false)]
    [InlineData("export", "http://192.0.2.1:5010", null, false)]
    [InlineData("preview", "http://127.0.0.1:0", null, false)]
    [InlineData("export", "not-an-address", null, false)]
    public async Task StartedAsync_PrivateHandoffRequiresOneBoundLoopbackAddress(
        string mode,
        string? firstAddress,
        string? secondAddress,
        bool shouldPublish)
    {
        Directory.CreateDirectory(HandoffDirectory);
        var destination = TestPathUtils.PathUnder(HandoffDirectory, "handoff.json");
        var configuration = CreateConfiguration(mode, destination);
        var addresses = new[] { firstAddress, secondAddress }.OfType<string>().ToArray();
        await using var services = BuildDocsServices(configuration, serverAddresses: addresses);

        var error = await Record.ExceptionAsync(() => RunAfterApplicationStartedAsync(configuration, services));

        if (shouldPublish)
        {
            Assert.Null(error);
            Assert.True(File.Exists(destination));
        }
        else
        {
            var failure = Assert.IsType<InvalidOperationException>(error);
            Assert.Contains("bound", failure.Message, StringComparison.Ordinal);
            Assert.False(File.Exists(destination));
        }
    }

    [Fact]
    public async Task StartedAsync_WithoutServerAddressesFeature_ShouldFailClosed()
    {
        Directory.CreateDirectory(HandoffDirectory);
        var destination = TestPathUtils.PathUnder(HandoffDirectory, "handoff.json");
        var configuration = CreateConfiguration("preview", destination);
        var services = new ServiceCollection();
        var server = A.Fake<IServer>();
        A.CallTo(() => server.Features).Returns(new FeatureCollection());
        services.AddSingleton(server);
        using var provider = services.BuildServiceProvider();

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RunAfterApplicationStartedAsync(configuration, provider));

        Assert.Contains("exactly one bound server address", failure.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(destination));
    }

    [Theory]
    [InlineData("preview")]
    [InlineData("export")]
    public async Task StartedAsync_WithMultipleActualListeners_ShouldRejectThePrivateHandoff(string mode)
    {
        Directory.CreateDirectory(HandoffDirectory);
        var destination = TestPathUtils.PathUnder(HandoffDirectory, "handoff.json");
        var configuration = CreateConfiguration(mode, destination);
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            ContentRootPath = _root,
            EnvironmentName = Environments.Development
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0", "http://127.0.0.1:0");
        await using var app = builder.Build();
        await app.StartAsync();

        var addresses = app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses;
        Assert.Equal(2, addresses.Count);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RunAfterApplicationStartedAsync(configuration, app.Services));

        Assert.Contains("exactly one bound server address", failure.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(destination));
        await app.StopAsync();
    }

    [Fact]
    public async Task StartedAsync_ReceiptMoveFailure_ShouldRemoveTemporaryReceipt()
    {
        Directory.CreateDirectory(HandoffDirectory);
        var destination = TestPathUtils.PathUnder(HandoffDirectory, "handoff.json");
        Directory.CreateDirectory(destination);
        var configuration = CreateConfiguration("preview", destination, "move-failure-run");
        using var serviceProvider = BuildDocsServices(configuration);

        var error = await Record.ExceptionAsync(() => RunAfterApplicationStartedAsync(configuration, serviceProvider));

        Assert.NotNull(error);
        Assert.True(Directory.Exists(destination));
        Assert.Empty(Directory.EnumerateFiles(HandoffDirectory, "handoff-*.tmp"));
    }

    [Fact]
    public async Task StartedAsync_OversizedReceipt_ShouldFailBeforeCreatingTemporaryFile()
    {
        await WriteMarkdownAsync(
            "Guide.md",
            $"# Architecture\n\n:::{ModuleProviderId} model-a\nViewer caption.\n:::\n");
        Directory.CreateDirectory(HandoffDirectory);
        var destination = TestPathUtils.PathUnder(HandoffDirectory, "handoff.json");
        var configuration = CreateConfiguration("export", destination, "oversized-receipt-run");
        var diagnostic = new AppSurfaceDocsMarkdownFenceDiagnostic(
            "appsurfacedocs.markdown_fence.handofftest.large_warning",
            DocHarvestDiagnosticSeverity.Warning,
            "Large provider warning.",
            new string('x', AppSurfaceDocsProjectHandoffService.MaxHandoffBytes + 1),
            "Reduce the fixture payload.");
        await using var serviceProvider = BuildDocsServices(
            configuration,
            new HandoffTestFenceProvider(
                ModuleAssetId,
                Encoding.UTF8.GetBytes(ModuleSource),
                diagnostics: [diagnostic]),
            CreateExportEndpoints("default", allowAnonymous: true));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RunAfterApplicationStartedAsync(configuration, serviceProvider));

        Assert.Contains("handoff exceeds", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(destination));
        Assert.Empty(Directory.EnumerateFiles(HandoffDirectory, "handoff-*.tmp"));
    }

    [Fact]
    public async Task StartedAsync_EligibleExport_ShouldPublishPinnedRouteConceptAndAssetMetadata()
    {
        await WriteMarkdownAsync(
            "Guide.md",
            $"# Architecture\n\n:::{ModuleProviderId} model-a\nViewer caption.\n:::\n");
        Directory.CreateDirectory(HandoffDirectory);
        var destination = TestPathUtils.PathUnder(HandoffDirectory, "handoff.json");
        var configuration = CreateConfiguration("export", destination, "export-run");
        var otherInstanceEndpoints = CreateExportEndpoints("private", allowAnonymous: false);
        await using var serviceProvider = BuildDocsServices(
            configuration,
            new HandoffTestFenceProvider(ModuleAssetId, Encoding.UTF8.GetBytes(ModuleSource)),
            [.. CreateExportEndpoints("default", allowAnonymous: true, includeInstanceMetadata: false), .. otherInstanceEndpoints],
            restrictiveFallback: true,
            registerInHandoffRegistry: false);

        await RunAfterApplicationStartedAsync(configuration, serviceProvider);

        using var receipt = await ReadReceiptAsync(destination);
        var document = receipt.RootElement;
        Assert.True(document.GetProperty("exportEligible").GetBoolean());
        Assert.Equal("export-run", document.GetProperty("runId").GetString());
        Assert.Equal("default", document.GetProperty("instanceName").GetString());
        Assert.Equal("/manuals/next", document.GetProperty("docsRootPath").GetString());
        Assert.Equal("/manuals", document.GetProperty("routeRootPath").GetString());

        var route = Assert.Single(document.GetProperty("routes").EnumerateArray());
        Assert.Equal("Guide.md", route.GetProperty("sourcePath").GetString());
        Assert.True(route.GetProperty("sourcePathIsMarkdown").GetBoolean());
        var canonicalRoute = route.GetProperty("canonicalRoutePath").GetString();
        Assert.False(string.IsNullOrWhiteSpace(canonicalRoute));

        var concept = Assert.Single(document.GetProperty("concepts").EnumerateArray());
        Assert.Equal(canonicalRoute, concept.GetProperty("canonicalRoutePath").GetString());
        Assert.Equal("Architecture", concept.GetProperty("title").GetString());

        var asset = Assert.Single(document.GetProperty("assets").EnumerateArray());
        var expectedHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(ModuleSource)));
        Assert.Equal(ModuleProviderId, asset.GetProperty("providerId").GetString());
        Assert.Equal(ModuleAssetId, asset.GetProperty("assetId").GetString());
        Assert.Equal("/manuals/next/_fence-assets/handofftest/module-v1.js", asset.GetProperty("routePath").GetString());
        Assert.Equal(Encoding.UTF8.GetByteCount(ModuleSource), asset.GetProperty("length").GetInt64());
        Assert.Equal(expectedHash, asset.GetProperty("sha256").GetString());
        Assert.Equal("text/javascript", asset.GetProperty("contentType").GetString());

        var expectedGeneration = AppSurfaceDocsProjectHandoffV1Digest.ComputeGenerationId(
        [
            new AppSurfaceDocsProjectHandoffAsset(
                ModuleProviderId,
                ModuleAssetId,
                "/manuals/next/_fence-assets/handofftest/module-v1.js",
                Encoding.UTF8.GetByteCount(ModuleSource),
                expectedHash,
                "text/javascript")
        ]);
        Assert.Equal(expectedGeneration, document.GetProperty("assetGenerationId").GetString());
        Assert.Matches("^[a-f0-9]{64}$", document.GetProperty("snapshotId").GetString());
        Assert.True(document.GetProperty("maxRewrittenFileSizeBytes").GetInt32() > 0);
    }

    [Theory]
    [InlineData("text/javascript; charset=utf-8", true)]
    [InlineData("Application/ECMAScript", true)]
    [InlineData("application/javascript", true)]
    [InlineData("text/ecmascript", true)]
    [InlineData("text/html", false)]
    [InlineData("text/javascript; =", false)]
    [InlineData("invalid media type", false)]
    [InlineData(null, false)]
    public async Task StartedAsync_AssetMediaType_IsCheckedBeforeReadingAndStreamIsDisposed(
        string? contentType,
        bool accepted)
    {
        await WriteMarkdownAsync(
            "Guide.md",
            $"# Architecture\n\n:::{ModuleProviderId} model-a\nViewer caption.\n:::\n");
        Directory.CreateDirectory(HandoffDirectory);
        var destination = TestPathUtils.PathUnder(HandoffDirectory, "handoff.json");
        var configuration = CreateConfiguration("export", destination, "media-type-run");
        var provider = new HandoffTestFenceProvider(
            ModuleAssetId,
            Encoding.UTF8.GetBytes(ModuleSource),
            contentType: contentType);
        await using var serviceProvider = BuildDocsServices(
            configuration,
            provider,
            CreateExportEndpoints("default", allowAnonymous: true));

        if (accepted)
        {
            await RunAfterApplicationStartedAsync(configuration, serviceProvider);
            using var receipt = await ReadReceiptAsync(destination);
            var asset = Assert.Single(receipt.RootElement.GetProperty("assets").EnumerateArray());
            Assert.Equal(contentType, asset.GetProperty("contentType").GetString());
            var expectedAsset = new AppSurfaceDocsProjectHandoffAsset(
                ModuleProviderId,
                ModuleAssetId,
                "/manuals/next/_fence-assets/handofftest/module-v1.js",
                Encoding.UTF8.GetByteCount(ModuleSource),
                Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(ModuleSource))),
                contentType!);
            Assert.Equal(
                AppSurfaceDocsProjectHandoffV1Digest.ComputeGenerationId([expectedAsset]),
                receipt.RootElement.GetProperty("assetGenerationId").GetString());
            Assert.True(provider.LastStream!.WasRead);
        }
        else
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                RunAfterApplicationStartedAsync(configuration, serviceProvider));
            Assert.Contains("unsupported JavaScript media type", error.Message, StringComparison.Ordinal);
            Assert.False(File.Exists(destination));
            Assert.False(provider.LastStream!.WasRead);
        }

        Assert.False(provider.LastStream.CanRead);
    }

    [Fact]
    public async Task StartedAsync_RestrictiveFallbackDenial_ShouldOmitRouteAndAssetMetadata()
    {
        await WriteMarkdownAsync(
            "Guide.md",
            $"# Architecture\n\n:::{ModuleProviderId} model-a\nViewer caption.\n:::\n");
        Directory.CreateDirectory(HandoffDirectory);
        var destination = TestPathUtils.PathUnder(HandoffDirectory, "handoff.json");
        var configuration = CreateConfiguration("export", destination, "denied-run");
        await using var serviceProvider = BuildDocsServices(
            configuration,
            new HandoffTestFenceProvider(ModuleAssetId, Encoding.UTF8.GetBytes(ModuleSource)),
            CreateExportEndpoints("default", allowAnonymous: false),
            restrictiveFallback: true);

        await RunAfterApplicationStartedAsync(configuration, serviceProvider);

        using var receipt = await ReadReceiptAsync(destination);
        var document = receipt.RootElement;
        Assert.False(document.GetProperty("exportEligible").GetBoolean());
        Assert.Contains("protected by a host authorization policy", document.GetProperty("rejection").GetString(), StringComparison.OrdinalIgnoreCase);
        Assert.False(document.TryGetProperty("snapshotId", out _));
        Assert.False(document.TryGetProperty("assetGenerationId", out _));
        Assert.False(document.TryGetProperty("routes", out _));
        Assert.False(document.TryGetProperty("concepts", out _));
        Assert.False(document.TryGetProperty("diagnostics", out _));
        Assert.False(document.TryGetProperty("assets", out _));
    }

    [Fact]
    public async Task StartedAsync_StrictExport_ShouldProjectFenceDiagnosticsAndRejectTheSnapshot()
    {
        await WriteMarkdownAsync(
            "Guide.md",
            $"# Architecture\n\n:::{ModuleProviderId} model-a\nViewer caption.\n:::\n");
        Directory.CreateDirectory(HandoffDirectory);
        var destination = TestPathUtils.PathUnder(HandoffDirectory, "handoff.json");
        var configuration = CreateConfiguration("export", destination, "strict-run", strict: true);
        await using var serviceProvider = BuildDocsServices(
            configuration,
            new HandoffTestFenceProvider(
                "../module",
                Encoding.UTF8.GetBytes(ModuleSource),
                diagnostics:
                [
                    new AppSurfaceDocsMarkdownFenceDiagnostic(
                        "appsurfacedocs.markdown_fence.handofftest.bad diagnostic",
                        DocHarvestDiagnosticSeverity.Error,
                        "Provider diagnostic.",
                        "The fixture supplied an unusual diagnostic code.",
                        "Use a stable diagnostic code."),
                    .. Enumerable.Range(1, 8).Select(index => new AppSurfaceDocsMarkdownFenceDiagnostic(
                        $"appsurfacedocs.markdown_fence.handofftest.code_{index}",
                        DocHarvestDiagnosticSeverity.Error,
                        $"Provider diagnostic {index}.",
                        "The fixture supplied a diagnostic.",
                        "Use a stable diagnostic code.")),
                    new AppSurfaceDocsMarkdownFenceDiagnostic(
                        "appsurfacedocs.markdown_fence.handofftest.warning",
                        DocHarvestDiagnosticSeverity.Warning,
                        "Provider warning.",
                        "The fixture supplied a warning.",
                        "Review the warning.")
                ]),
            CreateExportEndpoints("default", allowAnonymous: true));

        await RunAfterApplicationStartedAsync(configuration, serviceProvider);

        using var receipt = await ReadReceiptAsync(destination);
        var document = receipt.RootElement;
        Assert.False(document.GetProperty("exportEligible").GetBoolean());
        Assert.Contains("strict export", document.GetProperty("rejection").GetString(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "appsurfacedocs.markdown_fence.handofftest.bad?diagnostic",
            document.GetProperty("rejection").GetString(),
            StringComparison.Ordinal);
        Assert.Contains("handofftest.code_7", document.GetProperty("rejection").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain("handofftest.code_8", document.GetProperty("rejection").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain("handofftest.warning", document.GetProperty("rejection").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain(
            "appsurfacedocs.markdown_fence.handofftest.invalid_mount_data",
            document.GetProperty("rejection").GetString(),
            StringComparison.Ordinal);
        Assert.Empty(document.GetProperty("assets").EnumerateArray());
        Assert.Contains(
            document.GetProperty("diagnostics").EnumerateArray(),
            diagnostic => diagnostic.GetProperty("code").GetString()
                == "appsurfacedocs.markdown_fence.handofftest.invalid_mount_data");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task StartedAsync_StrictExport_ShouldRejectFailedHarvestHealthWithHardDiagnosticCodes(
        bool strict,
        bool failOnFailure)
    {
        Directory.CreateDirectory(HandoffDirectory);
        var destination = TestPathUtils.PathUnder(HandoffDirectory, "handoff.json");
        var configuration = CreateConfiguration(
            "export",
            destination,
            $"failed-harvest-{strict}-{failOnFailure}",
            strict,
            failOnFailure);
        using var serviceProvider = BuildDocsServices(
            configuration,
            endpoints: CreateExportEndpoints("default", allowAnonymous: true),
            harvesters: [new FailedHandoffHarvester()]);

        await RunAfterApplicationStartedAsync(configuration, serviceProvider);

        using var receipt = await ReadReceiptAsync(destination);
        var document = receipt.RootElement;
        Assert.False(document.GetProperty("exportEligible").GetBoolean());
        Assert.Contains("Failing diagnostic codes include", document.GetProperty("rejection").GetString(), StringComparison.Ordinal);
        Assert.Contains(
            document.GetProperty("diagnostics").EnumerateArray(),
            diagnostic => diagnostic.GetProperty("severity").GetString() is "Error" or "Fatal");
    }

    [Fact]
    public async Task StartedAsync_OversizedReferencedAsset_ShouldFailWithoutPublishingPartialReceipt()
    {
        await WriteMarkdownAsync(
            "Guide.md",
            $"# Architecture\n\n:::{ModuleProviderId} model-a\nViewer caption.\n:::\n");
        Directory.CreateDirectory(HandoffDirectory);
        var destination = TestPathUtils.PathUnder(HandoffDirectory, "handoff.json");
        var configuration = CreateConfiguration("export", destination, "oversized-run");
        var provider = new HandoffTestFenceProvider(ModuleAssetId, new byte[32 * 1024 * 1024 + 1]);
        await using var serviceProvider = BuildDocsServices(
            configuration,
            provider,
            CreateExportEndpoints("default", allowAnonymous: true));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RunAfterApplicationStartedAsync(configuration, serviceProvider));

        Assert.Contains("module asset exceeds", error.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(destination));
    }

    [Fact]
    public async Task StartedAsync_MissingReferencedAsset_ShouldFailWithoutPublishingReceipt()
    {
        await WriteMarkdownAsync(
            "Guide.md",
            $"# Architecture\n\n:::{ModuleProviderId} model-a\nViewer caption.\n:::\n");
        Directory.CreateDirectory(HandoffDirectory);
        var destination = TestPathUtils.PathUnder(HandoffDirectory, "handoff.json");
        var configuration = CreateConfiguration("export", destination, "missing-asset-run");
        await using var serviceProvider = BuildDocsServices(
            configuration,
            new HandoffTestFenceProvider(
                ModuleAssetId,
                Encoding.UTF8.GetBytes(ModuleSource),
                returnAsset: false),
            CreateExportEndpoints("default", allowAnonymous: true));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RunAfterApplicationStartedAsync(configuration, serviceProvider));

        Assert.Contains("is missing from its selected Docs instance", error.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(destination));
    }

    [Fact]
    public async Task StartedAsync_TooManyReferencedAssets_ShouldFailBeforePublishingReceipt()
    {
        var markdown = new StringBuilder("# Large asset inventory\n");
        for (var index = 0; index <= 4096; index++)
        {
            markdown.AppendLine()
                .Append(":::").Append(ModuleProviderId).Append(" asset-").Append(index).AppendLine()
                .AppendLine("Caption.")
                .AppendLine(":::");
        }

        await WriteMarkdownAsync("Guide.md", markdown.ToString());
        Directory.CreateDirectory(HandoffDirectory);
        var destination = TestPathUtils.PathUnder(HandoffDirectory, "handoff.json");
        var configuration = CreateConfiguration("export", destination, "too-many-assets-run");
        await using var serviceProvider = BuildDocsServices(
            configuration,
            new HandoffTestFenceProvider(
                ModuleAssetId,
                Encoding.UTF8.GetBytes(ModuleSource),
                assetIdFromArguments: true),
            CreateExportEndpoints("default", allowAnonymous: true));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RunAfterApplicationStartedAsync(configuration, serviceProvider));

        Assert.Contains("more than 4096 module assets", error.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(destination));
    }

    [Theory]
    [InlineData(false, "2c62c46b436100977585a4c25a191c453162274d5c8d057576087dfa45d97332")]
    [InlineData(true, "995857f14a85bfc83ede3e8293eba5def42589926d74f36f6e7fad8b12be95ca")]
    public void ComputeSnapshotId_ShouldMatchV1VectorsWithOptionalFields(bool includeOptionalFields, string expected)
    {
        AppSurfaceDocsProjectHandoffRoute[] routes =
        [
            new("Guide.md", "/docs/guide", "/docs/guide",
                [new("/docs/Guide.md", "/docs/Guide.md", "MarkdownSource")], [], true)
        ];
        AppSurfaceDocsProjectHandoffConcept[] concepts =
        [
            new("/docs/guide", includeOptionalFields ? "en" : null, includeOptionalFields ? "guide" : null,
                "Guide", false, false)
        ];
        AppSurfaceDocsProjectHandoffDiagnostic[] diagnostics =
        [
            new("code", "Warning", includeOptionalFields ? "Markdown" : null, "Problem", "Cause", "Fix")
        ];
        AppSurfaceDocsProjectHandoffAsset[] assets =
        [
            new("likec4", "viewer", "/docs/_fence-assets/likec4/viewer.js", 23, "abc", "text/javascript")
        ];

        // SHA-256 of the independently reconstructed v1 JSON, with null properties omitted.
        Assert.Equal(expected, AppSurfaceDocsProjectHandoffV1Digest.ComputeSnapshotId(
            "/docs", "/docs", routes, concepts, diagnostics, assets));
    }

    [Fact]
    public void ComputeGenerationId_ShouldBeStableAcrossAssetOrdering()
    {
        var assets = new[]
        {
            new AppSurfaceDocsProjectHandoffAsset("second", "module-b", "/docs/b.js", 2, "b", "text/javascript"),
            new AppSurfaceDocsProjectHandoffAsset("first", "module-a", "/docs/a.js", 1, "a", "text/javascript")
        };

        // SHA-256 of the independently reconstructed, ordinally sorted v1 JSON.
        const string expected = "206b29a5576aeb2f537b97e55900aacbb264948e2ae03cc9a4eac394bc8e9718";
        const string empty = "4f53cda18c2baa0c0354bb5f9a3ecbe5ed12ab4d8e11ba873c2f11161202b945";
        Assert.Equal(expected, AppSurfaceDocsProjectHandoffV1Digest.ComputeGenerationId(assets));
        Assert.Equal(expected, AppSurfaceDocsProjectHandoffV1Digest.ComputeGenerationId(assets.Reverse().ToArray()));
        Assert.Equal(empty, AppSurfaceDocsProjectHandoffV1Digest.ComputeGenerationId([]));
    }

    [Theory]
    [InlineData("unsupported", "valid", "run-1", "The project handoff mode is unsupported.")]
    [InlineData("preview", "valid", "../unsafe", "destination or run identity is missing or invalid")]
    [InlineData("preview", "valid", " ", "destination or run identity is missing or invalid")]
    [InlineData("preview", "valid", "too-long", "destination or run identity is missing or invalid")]
    [InlineData("preview", "missing-path", "run-1", "destination or run identity is missing or invalid")]
    [InlineData("preview", "wrong-name", "run-1", "must be the private handoff.json file")]
    [InlineData("preview", "missing-directory", "run-1", "directory does not exist")]
    public async Task StartedAsync_MalformedConfiguration_ShouldFailBeforeWritingReceipt(
        string mode,
        string destinationKind,
        string? runId,
        string message)
    {
        Directory.CreateDirectory(HandoffDirectory);
        var destination = destinationKind switch
        {
            "valid" => TestPathUtils.PathUnder(HandoffDirectory, "handoff.json"),
            "missing-path" => null,
            "wrong-name" => TestPathUtils.PathUnder(HandoffDirectory, "receipt.json"),
            "missing-directory" => TestPathUtils.PathUnder(
                TestPathUtils.PathUnder(_root, "missing"),
                "handoff.json"),
            _ => TestPathUtils.PathUnder(HandoffDirectory, "handoff.json")
        };
        var configuredRunId = runId == "too-long" ? new string('a', 65) : runId;
        var configuration = CreateConfiguration(mode, destination, configuredRunId);
        using var serviceProvider = new ServiceCollection().BuildServiceProvider();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RunAfterApplicationStartedAsync(configuration, serviceProvider));

        Assert.Contains(message, error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(destination));
    }

    private string SourceRoot => TestPathUtils.PathUnder(_root, "source");

    private string HandoffDirectory => TestPathUtils.PathUnder(_root, "private");

    private IConfiguration CreateConfiguration(
        string? mode,
        string? destination,
        string? runId = "handoff-run",
        bool strict = false,
        bool failOnFailure = false)
    {
        var values = new Dictionary<string, string?>
        {
            ["AppSurfaceDocs:Source:RepositoryRoot"] = SourceRoot,
            ["AppSurfaceDocs:Routing:RouteRootPath"] = "/manuals",
            ["AppSurfaceDocs:Routing:DocsRootPath"] = "/manuals/next",
            [AppSurfaceDocsProjectHandoffService.RunIdConfigurationKey] = runId,
            [AppSurfaceDocsProjectHandoffService.InstanceConfigurationKey] = "default",
            [AppSurfaceDocsProjectHandoffService.StrictConfigurationKey] = strict.ToString(),
            ["AppSurfaceDocs:Harvest:FailOnFailure"] = failOnFailure.ToString()
        };
        if (mode is not null)
        {
            values[AppSurfaceDocsProjectHandoffService.ModeConfigurationKey] = mode;
        }

        if (destination is not null)
        {
            values[AppSurfaceDocsProjectHandoffService.PathConfigurationKey] = destination;
        }

        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private ServiceProvider BuildDocsServices(
        IConfiguration configuration,
        HandoffTestFenceProvider? fenceProvider = null,
        IReadOnlyList<Endpoint>? endpoints = null,
        bool restrictiveFallback = false,
        IReadOnlyList<IDocHarvester>? harvesters = null,
        bool registerInHandoffRegistry = true,
        IReadOnlyList<string>? serverAddresses = null)
    {
        Directory.CreateDirectory(SourceRoot);
        var services = new ServiceCollection();
        var environment = A.Fake<IWebHostEnvironment>();
        A.CallTo(() => environment.EnvironmentName).Returns(Environments.Development);
        A.CallTo(() => environment.ApplicationName).Returns(typeof(AppSurfaceDocsWebModule).Assembly.FullName!);
        A.CallTo(() => environment.ContentRootPath).Returns(_root);
        A.CallTo(() => environment.WebRootPath).Returns(_root);
        A.CallTo(() => environment.ContentRootFileProvider)
            .Returns(new Microsoft.Extensions.FileProviders.NullFileProvider());
        A.CallTo(() => environment.WebRootFileProvider)
            .Returns(new Microsoft.Extensions.FileProviders.NullFileProvider());

        services.AddSingleton(configuration);
        services.AddSingleton<IHostEnvironment>(environment);
        services.AddSingleton<IWebHostEnvironment>(environment);
        services.AddSingleton(CreateServer((serverAddresses ?? ["http://127.0.0.1:5010"]).ToArray()));
        services.AddLogging();
        if (fenceProvider is not null)
        {
            services.AddSingleton<ForgeTrust.AppSurface.Docs.IAppSurfaceDocsMarkdownFenceProvider>(fenceProvider);
        }

        if (restrictiveFallback)
        {
            services.AddAuthentication();
            services.AddAuthorization(options =>
                options.FallbackPolicy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());
        }

        services.AddAppSurfaceDocs();
        if (harvesters is not null)
        {
            foreach (var registration in services
                         .Where(descriptor => descriptor.ServiceType == typeof(IDocHarvester))
                         .ToArray())
            {
                services.Remove(registration);
            }

            foreach (var harvester in harvesters)
            {
                services.AddSingleton<IDocHarvester>(harvester);
            }
        }

        services.AddAppSurfaceDocsProjectExportHandoff();
        if (endpoints is not null && !registerInHandoffRegistry)
        {
            services.AddSingleton<EndpointDataSource>(new DefaultEndpointDataSource(endpoints));
        }

        var serviceProvider = services.BuildServiceProvider();
        if (endpoints is not null && registerInHandoffRegistry)
        {
            serviceProvider.GetRequiredService<AppSurfaceDocsProjectExportEndpointRegistry>()
                .Register(CreateEndpointRouteBuilder(endpoints));
        }

        return serviceProvider;
    }

    private static IServer CreateServer(params string[] addresses)
    {
        var addressFeature = A.Fake<IServerAddressesFeature>();
        A.CallTo(() => addressFeature.Addresses).Returns(addresses.ToList());
        var features = new FeatureCollection();
        features.Set(addressFeature);
        var server = A.Fake<IServer>();
        A.CallTo(() => server.Features).Returns(features);
        return server;
    }

    private static IEndpointRouteBuilder CreateEndpointRouteBuilder(IReadOnlyList<Endpoint> endpoints)
    {
        var routeBuilder = A.Fake<IEndpointRouteBuilder>();
        A.CallTo(() => routeBuilder.DataSources)
            .Returns(new List<EndpointDataSource> { new DefaultEndpointDataSource(endpoints) });
        return routeBuilder;
    }

    private static IReadOnlyList<Endpoint> CreateExportEndpoints(
        string instanceName,
        bool allowAnonymous,
        bool includeInstanceMetadata = true,
        bool addUnsupportedRequirementOnIndex = false)
    {
        return Enum.GetValues<AppSurfaceDocsProjectExportEndpointRole>()
            .Select(role =>
            {
                var builder = new RouteEndpointBuilder(
                    static _ => Task.CompletedTask,
                    RoutePatternFactory.Parse($"/__handoff/{instanceName}/{role}"),
                    order: 0);
                builder.Metadata.Add(new AppSurfaceDocsProjectExportEndpoint(role));
                if (includeInstanceMetadata)
                {
                    builder.Metadata.Add(new AppSurfaceDocsEndpointMetadata(instanceName));
                }

                if (addUnsupportedRequirementOnIndex && role == AppSurfaceDocsProjectExportEndpointRole.Index)
                {
                    builder.Metadata.Add(A.Fake<IAuthorizationRequirementData>());
                }

                if (allowAnonymous)
                {
                    builder.Metadata.Add(new AllowAnonymousAttribute());
                }

                return (Endpoint)builder.Build();
            })
            .ToArray();
    }

    private async Task WriteMarkdownAsync(string relativePath, string markdown)
    {
        var path = TestPathUtils.PathUnder(SourceRoot, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, markdown, Encoding.UTF8);
    }

    private static async Task<JsonDocument> ReadReceiptAsync(string path)
    {
        await using var receiptStream = File.OpenRead(path);
        return await JsonDocument.ParseAsync(receiptStream);
    }

    private static async Task RunAfterApplicationStartedAsync(
        IConfiguration configuration,
        IServiceProvider services,
        bool startedBeforeHostedService = false)
    {
        using var applicationLifetime = new TestHostApplicationLifetime();
        using var handoff = new AppSurfaceDocsProjectHandoffService(
            configuration,
            services,
            applicationLifetime,
            NullLogger<AppSurfaceDocsProjectHandoffService>.Instance);

        if (startedBeforeHostedService)
        {
            applicationLifetime.StartApplication();
        }

        await handoff.StartAsync(CancellationToken.None);
        if (!startedBeforeHostedService)
        {
            applicationLifetime.StartApplication();
        }

        await handoff.ExecuteTask!;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private sealed class HandoffTestFenceProvider(
        string assetId,
        byte[] assetBytes,
        bool returnAsset = true,
        bool assetIdFromArguments = false,
        IReadOnlyList<ForgeTrust.AppSurface.Docs.AppSurfaceDocsMarkdownFenceDiagnostic>? diagnostics = null,
        string? contentType = "text/javascript")
        : ForgeTrust.AppSurface.Docs.IAppSurfaceDocsMarkdownFenceProvider
    {
        private readonly bool _returnAsset = returnAsset;
        private readonly bool _assetIdFromArguments = assetIdFromArguments;
        private readonly IReadOnlyList<ForgeTrust.AppSurface.Docs.AppSurfaceDocsMarkdownFenceDiagnostic> _diagnostics = diagnostics ?? [];

        public RecordingAssetStream? LastStream { get; private set; }

        public string Id => ModuleProviderId;

        public IReadOnlyCollection<string> Directives => [ModuleProviderId];

        public ForgeTrust.AppSurface.Docs.AppSurfaceDocsMarkdownFenceRenderResult Render(
            ForgeTrust.AppSurface.Docs.AppSurfaceDocsMarkdownFenceContext context)
        {
            return new ForgeTrust.AppSurface.Docs.AppSurfaceDocsMarkdownFenceRenderResult(
                new ForgeTrust.AppSurface.Docs.AppSurfaceDocsMarkdownFenceViewer
                {
                    Payload = "{\"fixture\":true}",
                    AssetId = _assetIdFromArguments ? context.Arguments : assetId
                },
                _diagnostics);
        }

        public ValueTask<ForgeTrust.AppSurface.Docs.AppSurfaceDocsMarkdownFenceAssetContent?> GetAssetAsync(
            ForgeTrust.AppSurface.Docs.AppSurfaceDocsMarkdownFenceInstanceContext instance,
            string requestedAssetId,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_returnAsset
                || !_assetIdFromArguments
                && !string.Equals(requestedAssetId, ModuleAssetId, StringComparison.Ordinal))
            {
                return ValueTask.FromResult<ForgeTrust.AppSurface.Docs.AppSurfaceDocsMarkdownFenceAssetContent?>(null);
            }

            LastStream = new RecordingAssetStream(assetBytes);
            return ValueTask.FromResult<ForgeTrust.AppSurface.Docs.AppSurfaceDocsMarkdownFenceAssetContent?>(
                new ForgeTrust.AppSurface.Docs.AppSurfaceDocsMarkdownFenceAssetContent(LastStream, contentType!));
        }
    }

    private sealed class RecordingAssetStream(byte[] bytes) : MemoryStream(bytes, writable: false)
    {
        public bool WasRead { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            WasRead = true;
            return base.ReadAsync(buffer, cancellationToken);
        }
    }

    private sealed class TestHostApplicationLifetime : IHostApplicationLifetime, IDisposable
    {
        private readonly CancellationTokenSource _applicationStarted = new();
        private readonly CancellationTokenSource _applicationStopping = new();
        private readonly CancellationTokenSource _applicationStopped = new();

        private readonly TaskCompletionSource _applicationStartedTokenRead = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CancellationToken ApplicationStarted
        {
            get
            {
                _applicationStartedTokenRead.TrySetResult();
                return _applicationStarted.Token;
            }
        }

        internal Task ApplicationStartedTokenRead => _applicationStartedTokenRead.Task;

        public CancellationToken ApplicationStopping => _applicationStopping.Token;

        public CancellationToken ApplicationStopped => _applicationStopped.Token;

        internal bool StopRequested { get; private set; }

        internal void StartApplication() => _applicationStarted.Cancel();

        public void StopApplication()
        {
            StopRequested = true;
            _applicationStopping.Cancel();
        }

        public void Dispose()
        {
            _applicationStarted.Dispose();
            _applicationStopping.Dispose();
            _applicationStopped.Dispose();
        }
    }

    private sealed class FailedHandoffHarvester : IDocHarvester
    {
        public Task<IReadOnlyList<DocNode>> HarvestAsync(string rootPath, CancellationToken cancellationToken = default)
        {
            return Task.FromException<IReadOnlyList<DocNode>>(
                new InvalidOperationException("The isolated handoff harvester failed."));
        }
    }
}
