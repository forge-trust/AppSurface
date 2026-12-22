using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FakeItEasy;
using ForgeTrust.AppSurface.Caching;
using ForgeTrust.AppSurface.Docs;
using ForgeTrust.AppSurface.Docs.LikeC4;
using ForgeTrust.AppSurface.Docs.Models;
using ForgeTrust.AppSurface.Docs.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace ForgeTrust.AppSurface.Docs.Tests;

public sealed class AppSurfaceDocsMarkdownFenceTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("appsurface-docs-fences-").FullName;

    [Fact]
    public async Task AddAppSurfaceDocsMarkdownFenceProvider_ShouldRegisterMultipleProvidersForDefaultRuntime()
    {
        await WriteMarkdownAsync(
            "Guide.md",
            "# Guide\n\n:::testviz model-a\nViewer caption.\n:::\n");
        var services = new ServiceCollection();
        var options = new AppSurfaceDocsOptions
        {
            Source = new AppSurfaceDocsSourceOptions { RepositoryRoot = _root },
            Routing = new AppSurfaceDocsRoutingOptions { DocsRootPath = "/docs" }
        };
        var environment = A.Fake<IWebHostEnvironment>();
        A.CallTo(() => environment.EnvironmentName).Returns(Environments.Development);
        A.CallTo(() => environment.ApplicationName).Returns("DocsFenceTests");
        A.CallTo(() => environment.ContentRootPath).Returns(_root);
        A.CallTo(() => environment.WebRootPath).Returns(_root);
        A.CallTo(() => environment.ContentRootFileProvider)
            .Returns(new Microsoft.Extensions.FileProviders.NullFileProvider());
        A.CallTo(() => environment.WebRootFileProvider)
            .Returns(new Microsoft.Extensions.FileProviders.NullFileProvider());

        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<AppSurfaceDocsOptions>(options);
        services.AddSingleton(new DocsUrlBuilder(options));
        services.AddSingleton<IHostEnvironment>(environment);
        services.AddSingleton<IWebHostEnvironment>(environment);
        services.AddLogging();
        services.AddAppSurfaceDocsMarkdownFenceProvider<AppSurfaceDocsTestMarkdownFenceProvider>();
        services.AddAppSurfaceDocsMarkdownFenceProvider<AppSurfaceDocsTestSecondMarkdownFenceProvider>();
        services.AddAppSurfaceDocs();

        using var serviceProvider = services.BuildServiceProvider();
        var runtime = serviceProvider
            .GetRequiredService<AppSurfaceDocsInstanceRegistry>()
            .GetRequiredRuntime(name: null);

        Assert.Contains("testviz", runtime.MarkdownFenceProviders.ProvidersById.Keys);
        Assert.Contains("testchart", runtime.MarkdownFenceProviders.ProvidersById.Keys);

        var response = new DefaultHttpContext { RequestServices = serviceProvider };
        response.Response.Body = new MemoryStream();
        response.Request.RouteValues["providerId"] = "testviz";
        response.Request.RouteValues["assetId"] = "module-v1";
        await AppSurfaceDocsMarkdownFenceAssetEndpoint.HandleAsync(response, runtime);

        Assert.Equal(StatusCodes.Status200OK, response.Response.StatusCode);
        Assert.Equal("private, no-store", response.Response.Headers.CacheControl.ToString());
        Assert.Equal("nosniff", response.Response.Headers.XContentTypeOptions.ToString());
        Assert.Equal("text/javascript", response.Response.ContentType);
        response.Response.Body.Position = 0;
        using var reader = new StreamReader(response.Response.Body, leaveOpen: true);
        Assert.Equal("export default {};", await reader.ReadToEndAsync());

        var missingAssetResponse = new DefaultHttpContext { RequestServices = serviceProvider };
        missingAssetResponse.Request.RouteValues["providerId"] = "missing";
        missingAssetResponse.Request.RouteValues["assetId"] = "module-v1";
        await AppSurfaceDocsMarkdownFenceAssetEndpoint.HandleAsync(missingAssetResponse, runtime);

        Assert.Equal(StatusCodes.Status404NotFound, missingAssetResponse.Response.StatusCode);
        Assert.Equal("private, no-store", missingAssetResponse.Response.Headers.CacheControl.ToString());
        Assert.Equal("nosniff", missingAssetResponse.Response.Headers.XContentTypeOptions.ToString());
    }

    [Fact]
    public async Task GetDocsAsync_ShouldSanitizeCaptionThenMaterializeTrustedMountAndJsAssetReference()
    {
        var provider = new AppSurfaceDocsTestMarkdownFenceProvider();
        var payload = "{\"label\":\"<caption> & \\\"quoted\\\"\"}";
        provider.Payload = payload;
        await WriteMarkdownAsync(
            "Guide.md",
            """
            # Guide

            :::testviz model-a
            **Readable caption.** <img src=x onerror=alert(1)>
            :::
            """);

        var doc = Assert.Single(await HarvestPublishedAsync(provider));
        var asset = Assert.Single(doc.MarkdownFenceAssets!);
        var mountAttributes = $"{AppSurfaceDocsMarkdownFenceProtocol.ProviderAttribute}=\"testviz\" {AppSurfaceDocsMarkdownFenceProtocol.AssetAttribute}=\"module-v1\"";
        var scriptAttributes = $"{AppSurfaceDocsMarkdownFenceProtocol.ProviderAttribute}=\"testviz\" {AppSurfaceDocsMarkdownFenceProtocol.AssetAttribute}=\"module-v1\"";

        Assert.Contains("Readable caption.", doc.Content, StringComparison.Ordinal);
        Assert.Contains("<img src=\"x\">", doc.Content, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("onerror", doc.Content, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("<div " + mountAttributes, doc.Content, StringComparison.Ordinal);
        Assert.Contains(
            $"{AppSurfaceDocsMarkdownFenceProtocol.PayloadAttribute}=\"{System.Text.Encodings.Web.HtmlEncoder.Default.Encode(payload)}\"",
            doc.Content,
            StringComparison.Ordinal);
        Assert.Contains(
            $"<script type=\"module\" src=\"/docs/_fence-assets/testviz/module-v1.js\" {scriptAttributes}></script>",
            doc.Content,
            StringComparison.Ordinal);
        Assert.Equal("/docs/_fence-assets/testviz/module-v1.js", asset.RoutePath);
        Assert.Equal("Guide.md", provider.LastContext!.SourcePath);
        Assert.Equal(3, provider.LastContext.SourceLine);
        Assert.Equal("default", provider.LastContext.Instance.Name);
        Assert.Equal("/docs", provider.LastContext.Instance.DocsRootPath);
        Assert.Equal("/docs", provider.LastContext.Instance.RouteRootPath);
        Assert.DoesNotContain("import.meta.url", doc.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetDocsAsync_ShouldUseMultipleProvidersAndEmitOneAssetReferencePerProviderAsset()
    {
        var viewProvider = new AppSurfaceDocsTestMarkdownFenceProvider();
        var chartProvider = new AppSurfaceDocsTestSecondMarkdownFenceProvider();
        await WriteMarkdownAsync(
            "Multiple.md",
            """
            # Multiple providers

            :::testviz model-a
            View caption.
            :::

            :::testchart chart-a
            Chart caption.
            :::
            """);

        var doc = Assert.Single(await HarvestPublishedAsync(viewProvider, chartProvider));

        Assert.Equal(2, doc.MarkdownFenceAssets?.Count);
        Assert.Contains("data-appsurfacedocs-fence-provider=\"testviz\"", doc.Content, StringComparison.Ordinal);
        Assert.Contains("data-appsurfacedocs-fence-provider=\"testchart\"", doc.Content, StringComparison.Ordinal);
        Assert.Contains("/docs/_fence-assets/testviz/module-v1.js", doc.Content, StringComparison.Ordinal);
        Assert.Contains("/docs/_fence-assets/testchart/chart-v1.js", doc.Content, StringComparison.Ordinal);
        Assert.Equal(1, viewProvider.RenderCount);
        Assert.Equal(1, chartProvider.RenderCount);
    }

    [Fact]
    public async Task GetDocsAsync_ShouldPreservePhysicalSourceLineNumbersAfterFrontMatter()
    {
        var provider = new AppSurfaceDocsTestMarkdownFenceProvider();
        await WriteMarkdownAsync(
            "FrontMatter.md",
            """
            ---
            title: Front matter guide
            ---
            # Front matter guide

            :::testviz model-a
            Caption.
            :::
            """);

        _ = await HarvestPublishedAsync(provider);

        Assert.Equal(6, provider.LastContext!.SourceLine);
    }

    [Fact]
    public async Task GetHarvestHealthAsync_ShouldRejectMalformedProviderAssetIdentifier()
    {
        var provider = new AppSurfaceDocsTestMarkdownFenceProvider { AssetId = "../module" };
        await WriteMarkdownAsync(
            "InvalidAsset.md",
            "# Invalid asset\n\n:::testviz model-a\nReadable caption.\n:::\n");

        var (aggregator, cache) = CreateAggregator(provider);
        using (cache)
        {
            var doc = Assert.Single(await aggregator.GetDocsAsync());
            var health = await aggregator.GetHarvestHealthAsync();

            Assert.Contains("Readable caption.", doc.Content, StringComparison.Ordinal);
            Assert.Empty(doc.MarkdownFenceAssets ?? []);
            Assert.DoesNotContain("data-appsurfacedocs-fence-payload", doc.Content, StringComparison.Ordinal);
            Assert.Contains(
                health.Diagnostics,
                diagnostic => diagnostic.Code == "appsurfacedocs.markdown_fence.testviz.invalid_mount_data"
                              && diagnostic.Severity == DocHarvestDiagnosticSeverity.Error);
            Assert.NotEqual(DocHarvestHealthStatus.Healthy, health.Status);
        }
    }

    [Fact]
    public async Task GetDocsAsync_ShouldRenderProviderFencesInsideRichTabsAndIgnoreCodeExamples()
    {
        var provider = new AppSurfaceDocsTestMarkdownFenceProvider();
        await WriteMarkdownAsync(
            "Tabs.md",
            """
            # Tabs

            :::tabs "Choose a path"
            :::tab "Local"
            Caption before the embedded view.

            :::testviz local-model
            **Local caption.**
            :::
            :::
            :::tab "Remote"
            Remote caption.
            :::
            :::

            ```md
            :::testviz code-example
            This is only a code example.
            :::
            ```
            """);

        var doc = Assert.Single(await HarvestPublishedAsync(provider));

        Assert.Contains("data-appsurfacedocs-rich=\"tabs\"", doc.Content, StringComparison.Ordinal);
        Assert.Contains("Local caption.", doc.Content, StringComparison.Ordinal);
        Assert.Contains("Remote caption.", doc.Content, StringComparison.Ordinal);
        Assert.Contains("This is only a code example.", doc.Content, StringComparison.Ordinal);
        Assert.Equal(1, doc.MarkdownFenceAssets?.Count);
        Assert.Equal(1, provider.RenderCount);
        Assert.Equal(2, CountOccurrences(doc.Content, "data-appsurfacedocs-fence-provider=\"testviz\""));
        Assert.DoesNotContain("data-appsurfacedocs-fence-placeholder", doc.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetDocsAsync_ShouldRenderLikeC4AfterAnIndentedBacktickExample()
    {
        var viewer = Encoding.UTF8.GetBytes("export {};");
        var manifestPath = TestPathUtils.PathUnder(_root, "manifest.json");
        await File.WriteAllBytesAsync(TestPathUtils.PathUnder(_root, "viewer.js"), viewer);
        var manifest = new
        {
            schemaVersion = 1,
            packageVersion = LikeC4MarkdownFenceProvider.PackageVersion,
            files = new[]
            {
                new { path = "viewer.js", assetId = "viewer", sha256 = Convert.ToHexStringLower(SHA256.HashData(viewer)) }
            },
            projects = new[]
            {
                new
                {
                    name = "model",
                    assetId = "viewer",
                    views = new[] { new { id = "walkthrough", type = "dynamic" } }
                }
            }
        };
        await File.WriteAllTextAsync(manifestPath, JsonSerializer.Serialize(manifest));

        var services = new ServiceCollection();
        services.AddAppSurfaceDocsLikeC4(options => options.ManifestPath = manifestPath);
        using var serviceProvider = services.BuildServiceProvider();
        var provider = serviceProvider.GetRequiredService<IAppSurfaceDocsMarkdownFenceProvider>();
        await WriteMarkdownAsync(
            "LikeC4.md",
            """
            # Guide

                ```markdown
                :::likec4 example literal
                This is an indented code example.
                :::

            :::likec4 model walkthrough
            Real caption.
            :::
            """);

        var (aggregator, cache) = CreateAggregator(provider);
        using (cache)
        {
            var doc = Assert.Single(await aggregator.GetDocsAsync());
            var asset = Assert.Single(doc.MarkdownFenceAssets!);
            var health = await aggregator.GetHarvestHealthAsync();

            Assert.Equal("likec4", asset.ProviderId);
            Assert.Equal("viewer", asset.AssetId);
            Assert.Contains(":::likec4 example literal", doc.Content, StringComparison.Ordinal);
            Assert.Contains("Real caption.", doc.Content, StringComparison.Ordinal);
            Assert.Contains("data-appsurfacedocs-fence-provider=\"likec4\"", doc.Content, StringComparison.Ordinal);
            Assert.DoesNotContain(
                health.Diagnostics,
                diagnostic => diagnostic.Code.StartsWith("appsurfacedocs.markdown_fence.", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task GetDocsAsync_ShouldKeepIndentedRichExamplesLiteralInsideAndBeforeTabs()
    {
        await WriteMarkdownAsync(
            "Rich.md",
            """
            # Guide

                ```markdown
                :::callout danger
                Example only.
                :::

            :::tabs "Choose a path"
            :::tab "First"
                ```markdown
                :::callout danger
                Example inside a panel.
                :::

            First body.
            :::
            :::tab "Second"
            Second body.
            :::
            :::

            :::callout note
            Real callout.
            :::
            """);

        var doc = Assert.Single(await HarvestPublishedAsync());

        Assert.Contains("data-appsurfacedocs-rich=\"tabs\"", doc.Content, StringComparison.Ordinal);
        Assert.Contains(":::callout danger", doc.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("docs-rich-callout--danger", doc.Content, StringComparison.Ordinal);
        Assert.Contains("First body.", doc.Content, StringComparison.Ordinal);
        Assert.Contains("Second body.", doc.Content, StringComparison.Ordinal);
        Assert.Contains("docs-rich-callout--note", doc.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetDocsAsync_ShouldKeepListNestedCodeLiteralInsideRichTabs()
    {
        var provider = new AppSurfaceDocsTestMarkdownFenceProvider();
        await WriteMarkdownAsync(
            "ListCode.md",
            """
            # Guide

            :::tabs "Choose a path"
            :::tab "First"
            - item

                ```md
              :::testviz example
              :::
              :::tab "Example"
              :::callout danger
              :::
                ```
            :::
            :::tab "Second"
            Second body.
            :::
            :::

            :::testviz actual
            Caption.
            :::
            """);

        var doc = Assert.Single(await HarvestPublishedAsync(provider));

        Assert.Equal(1, provider.RenderCount);
        Assert.Equal("actual", provider.LastContext!.Arguments);
        Assert.Single(doc.MarkdownFenceAssets!);
        Assert.Contains("data-appsurfacedocs-rich=\"tabs\"", doc.Content, StringComparison.Ordinal);
        Assert.Contains("Second body.", doc.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("docs-rich-callout--danger", doc.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetHarvestHealthAsync_ShouldSurfaceMalformedFenceAsStrictMarkdownDiagnostic()
    {
        var provider = new AppSurfaceDocsTestMarkdownFenceProvider();
        await WriteMarkdownAsync(
            "Malformed.md",
            "# Malformed\n\n:::testviz missing-close\nReadable fallback caption.\n");

        var (aggregator, cache) = CreateAggregator(provider);
        using (cache)
        {
            var doc = Assert.Single(await aggregator.GetDocsAsync());
            var health = await aggregator.GetHarvestHealthAsync();

            Assert.Contains("Readable fallback caption.", doc.Content, StringComparison.Ordinal);
            Assert.Empty(doc.MarkdownFenceAssets ?? []);
            Assert.Equal(0, provider.RenderCount);
            Assert.Contains(
                health.Diagnostics,
                diagnostic => diagnostic.Code == "appsurfacedocs.markdown_fence.testviz.unclosed_fence"
                              && diagnostic.Severity == DocHarvestDiagnosticSeverity.Error
                              && diagnostic.HarvesterType == nameof(MarkdownHarvester));
            Assert.NotEqual(DocHarvestHealthStatus.Healthy, health.Status);
        }
    }

    [Fact]
    public async Task GetDocsAsync_WithoutProvider_ShouldKeepOrdinaryAndCounterfeitMarkupInactive()
    {
        await WriteMarkdownAsync(
            "Ordinary.md",
            """
            # Ordinary Markdown

            <div data-appsurfacedocs-fence-provider="testviz" data-appsurfacedocs-fence-asset="module-v1" data-appsurfacedocs-fence-payload="forged"></div>
            <script type="module" src="/docs/_fence-assets/testviz/module-v1.js" data-appsurfacedocs-fence-provider="testviz" data-appsurfacedocs-fence-asset="module-v1"></script>
            <span data-appsurfacedocs-fence-placeholder="forged-token"></span>

            Regular caption text.
            """);

        var (aggregator, cache) = CreateAggregator();
        using (cache)
        {
            var doc = Assert.Single(await aggregator.GetDocsAsync());

            Assert.Contains("Regular caption text.", doc.Content, StringComparison.Ordinal);
            Assert.Empty(doc.MarkdownFenceAssets ?? []);
            Assert.DoesNotContain("<script", doc.Content, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("data-appsurfacedocs-fence-provider", doc.Content, StringComparison.Ordinal);
            Assert.DoesNotContain("data-appsurfacedocs-fence-asset", doc.Content, StringComparison.Ordinal);
            Assert.DoesNotContain("data-appsurfacedocs-fence-payload", doc.Content, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task GetDocsAsync_ShouldKeepUnknownProviderDirectiveAsReadableMarkdownWithoutModuleAsset()
    {
        var provider = new AppSurfaceDocsTestMarkdownFenceProvider();
        await WriteMarkdownAsync(
            "Unknown.md",
            "# Unknown\n\n:::unknownviz model\nReadable unknown caption.\n:::\n");

        var doc = Assert.Single(await HarvestPublishedAsync(provider));

        Assert.Contains("Readable unknown caption.", doc.Content, StringComparison.Ordinal);
        Assert.Empty(doc.MarkdownFenceAssets ?? []);
        Assert.Equal(0, provider.RenderCount);
        Assert.DoesNotContain("<script", doc.Content, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void MarkdownFenceProviderSet_ShouldUseTheLiveRootForVersionedInstanceModules()
    {
        var urls = new DocsUrlBuilder(new AppSurfaceDocsOptions
        {
            Routing = new AppSurfaceDocsRoutingOptions { RouteRootPath = "/manual" },
            Versioning = new AppSurfaceDocsVersioningOptions { Enabled = true, CatalogPath = "catalog.json" }
        });
        var provider = new AppSurfaceDocsTestMarkdownFenceProvider();
        var providers = new AppSurfaceDocsMarkdownFenceProviderSet([provider], "architecture", urls);

        var plan = providers.Render(":::testviz example\nCaption\n:::\n", "Guide.md");

        Assert.Equal(new AppSurfaceDocsMarkdownFenceInstanceContext("architecture", "/manual/next", "/manual"),
            provider.LastContext!.Instance);
        var mount = Assert.Single(plan.Mounts);
        Assert.Equal("/manual/next/_fence-assets/testviz/module-v1.js", mount.RoutePath);
        Assert.Equal($"\nCaption\n<span data-appsurfacedocs-fence-placeholder=\"{mount.PlaceholderToken}\"></span>\n", plan.Markdown);
    }

    [Fact]
    public void MarkdownFenceProviderSet_ShouldRejectInvalidProviderIdsAndDirectiveClaims()
    {
        var urls = new DocsUrlBuilder(new AppSurfaceDocsOptions());

        Assert.Throws<ArgumentNullException>(() =>
            new AppSurfaceDocsMarkdownFenceProviderSet(null!, "default", urls));
        Assert.Throws<ArgumentNullException>(() =>
            new AppSurfaceDocsMarkdownFenceProviderSet([], null!, urls));
        Assert.Throws<ArgumentNullException>(() =>
            new AppSurfaceDocsMarkdownFenceProviderSet([], "default", null!));
        Assert.Throws<InvalidOperationException>(() => CreateProviderSet([null!]));
        Assert.Throws<InvalidOperationException>(() => CreateProviderSet(
            [new ConfigurableMarkdownFenceProvider("../unsafe", ["safe"], _ => null)]));
        Assert.Throws<InvalidOperationException>(() => CreateProviderSet(
            [
                new ConfigurableMarkdownFenceProvider("viewer", ["viewer"], _ => null),
                new ConfigurableMarkdownFenceProvider("VIEWER", ["other"], _ => null)
            ]));
        Assert.Throws<InvalidOperationException>(() => CreateProviderSet(
            [new ConfigurableMarkdownFenceProvider("viewer", ["9invalid"], _ => null)]));
        Assert.Throws<InvalidOperationException>(() => CreateProviderSet(
            [new ConfigurableMarkdownFenceProvider("viewer", ["bad.name"], _ => null)]));
        Assert.Throws<InvalidOperationException>(() => CreateProviderSet(
            [
                new ConfigurableMarkdownFenceProvider("first", ["shared"], _ => null),
                new ConfigurableMarkdownFenceProvider("second", ["SHARED"], _ => null)
            ]));

        var providerWithoutDirectives = new ConfigurableMarkdownFenceProvider("empty", null!, _ => null);
        var emptySet = CreateProviderSet([providerWithoutDirectives]);
        Assert.Same(providerWithoutDirectives, Assert.Single(emptySet.ProvidersById).Value);
        var unclaimedDirective = emptySet.Render(":::testviz args\ncaption\n:::", "Guide.md");
        Assert.Equal(":::testviz args\ncaption\n:::", unclaimedDirective.Markdown);
        Assert.Empty(unclaimedDirective.Mounts);
        Assert.Empty(unclaimedDirective.Diagnostics);
    }

    [Theory]
    [InlineData("callout")]
    [InlineData("tabs")]
    [InlineData("tab")]
    [InlineData("CaLlOuT")]
    [InlineData("TaBs")]
    [InlineData("TaB")]
    public void MarkdownFenceProviderSet_ShouldRejectBuiltInRichAuthoringDirectives(string directive)
    {
        var exception = Assert.Throws<InvalidOperationException>(() => CreateProviderSet(
            [new ConfigurableMarkdownFenceProvider("fixture", [directive], _ => null)]));

        Assert.Equal(
            $"Markdown fence provider 'fixture' cannot claim reserved AppSurface Docs rich-authoring directive '{directive}'.",
            exception.Message);
    }

    [Fact]
    public void MarkdownFenceProviderSet_ShouldDiagnoseProviderFailures()
    {
        var failed = RenderFixtureFence(_ => throw new InvalidOperationException("bad provider"));
        Assert.Equal("appsurfacedocs.markdown_fence.fixture.provider_failed", Assert.Single(failed.Diagnostics).Code);

        var missing = RenderFixtureFence(_ => null);
        Assert.Equal("appsurfacedocs.markdown_fence.fixture.provider_returned_null", Assert.Single(missing.Diagnostics).Code);
    }

    [Fact]
    public void MarkdownFenceProviderSet_ShouldRejectInvalidMountData()
    {
        var nullPayload = RenderFixtureFence(_ => new AppSurfaceDocsMarkdownFenceRenderResult(
            new AppSurfaceDocsMarkdownFenceViewer { Payload = null!, AssetId = "module" },
            []));
        var nullPayloadDiagnostic = Assert.Single(nullPayload.Diagnostics);
        Assert.Equal("appsurfacedocs.markdown_fence.fixture.invalid_mount_data", nullPayloadDiagnostic.Code);
        Assert.Contains("Guide.md', line 1", nullPayloadDiagnostic.Problem, StringComparison.Ordinal);
        Assert.Empty(nullPayload.Mounts);

        var invalidAsset = RenderFixtureFence(_ => new AppSurfaceDocsMarkdownFenceRenderResult(
            new AppSurfaceDocsMarkdownFenceViewer { Payload = "payload", AssetId = "../module" },
            []));
        Assert.Equal("appsurfacedocs.markdown_fence.fixture.invalid_mount_data", Assert.Single(invalidAsset.Diagnostics).Code);
        Assert.Empty(invalidAsset.Mounts);

        var oversizedPayload = RenderFixtureFence(_ => new AppSurfaceDocsMarkdownFenceRenderResult(
            new AppSurfaceDocsMarkdownFenceViewer { Payload = new string('x', 1_048_577), AssetId = "module" },
            []));
        Assert.Equal("appsurfacedocs.markdown_fence.fixture.invalid_mount_data", Assert.Single(oversizedPayload.Diagnostics).Code);
    }

    [Fact]
    public void MarkdownFenceProviderSet_ShouldKeepCaptionWhenProviderReturnsNoViewer()
    {
        var captionOnly = RenderFixtureFence(_ => new AppSurfaceDocsMarkdownFenceRenderResult(null, []));
        Assert.Empty(captionOnly.Diagnostics);
        Assert.Empty(captionOnly.Mounts);
        Assert.Equal("\ncaption\n", captionOnly.Markdown);
    }

    [Fact]
    public void MarkdownFenceProviderSet_ShouldHandleMissingDiagnosticsAndNullEntries()
    {
        var noDiagnostics = RenderFixtureFence(_ => new AppSurfaceDocsMarkdownFenceRenderResult(
            new AppSurfaceDocsMarkdownFenceViewer { Payload = "payload", AssetId = "module" },
            null!));
        Assert.Empty(noDiagnostics.Diagnostics);
        Assert.Single(noDiagnostics.Mounts);

        var nullDiagnostic = RenderFixtureFence(_ => new AppSurfaceDocsMarkdownFenceRenderResult(
            new AppSurfaceDocsMarkdownFenceViewer { Payload = "payload", AssetId = "module" },
            [null!]));
        Assert.Equal("appsurfacedocs.markdown_fence.fixture.null_diagnostic", Assert.Single(nullDiagnostic.Diagnostics).Code);
    }

    [Fact]
    public void MarkdownFenceProviderSet_ShouldNormalizeProviderDiagnosticCodes()
    {
        var normalizedDiagnostic = RenderFixtureFence(_ => new AppSurfaceDocsMarkdownFenceRenderResult(
            new AppSurfaceDocsMarkdownFenceViewer { Payload = "payload", AssetId = "module" },
            [
                new AppSurfaceDocsMarkdownFenceDiagnostic(
                    "Legacy Code!",
                    DocHarvestDiagnosticSeverity.Warning,
                    "Legacy diagnostic.",
                    "Legacy cause.",
                    "Legacy fix."),
                new AppSurfaceDocsMarkdownFenceDiagnostic(
                    "appsurfacedocs.markdown_fence.fixture.known",
                    DocHarvestDiagnosticSeverity.Information,
                    "Known diagnostic.",
                    "Known cause.",
                    "Known fix."),
                new AppSurfaceDocsMarkdownFenceDiagnostic(
                    " ",
                    DocHarvestDiagnosticSeverity.Warning,
                    "Uncoded diagnostic.",
                    "Uncoded cause.",
                    "Uncoded fix.")
            ]));
        Assert.Equal(
            [
                "appsurfacedocs.markdown_fence.fixture.legacy_code_",
                "appsurfacedocs.markdown_fence.fixture.known",
                "appsurfacedocs.markdown_fence.fixture.provider_diagnostic"
            ],
            normalizedDiagnostic.Diagnostics.Select(diagnostic => diagnostic.Code));
    }

    [Fact]
    public void MarkdownFenceProviderSet_ShouldBoundNestedDirectives()
    {
        var provider = new ConfigurableMarkdownFenceProvider(
            "fixture",
            ["fixture"],
            _ => new AppSurfaceDocsMarkdownFenceRenderResult(
                new AppSurfaceDocsMarkdownFenceViewer { Payload = "payload", AssetId = "module" },
                []));
        var providerSet = CreateProviderSet([provider]);
        var deeplyNested = string.Join(
            "\n",
            Enumerable.Repeat(":::fixture args", 65)
                .Concat(Enumerable.Repeat(":::", 65)));

        var nestedPlan = providerSet.Render(deeplyNested, "Nested.md");
        Assert.Equal(64, nestedPlan.Mounts.Count);
        var firstNestedPlaceholder =
            $"<span {AppSurfaceDocsMarkdownFenceProtocol.PlaceholderAttribute}=\"{nestedPlan.Mounts[0].PlaceholderToken}\"></span>";
        Assert.Equal(
            [":::fixture args", ":::", firstNestedPlaceholder],
            nestedPlan.Markdown.Split('\n').Skip(64).Take(3));

        var oneUnclosedOverflow = string.Join(
            "\n",
            Enumerable.Repeat(":::fixture args", 65)
                .Concat(Enumerable.Repeat(":::", 64)));
        var overflowPlan = providerSet.Render(oneUnclosedOverflow, "Overflow.md");
        Assert.Equal(63, overflowPlan.Mounts.Count);
        Assert.Equal(2, overflowPlan.Markdown.Split('\n').Count(line => line == ":::fixture args"));
        Assert.Equal(1, overflowPlan.Markdown.Split('\n').Count(line => line == ":::"));
        var firstOverflowPlaceholder =
            $"<span {AppSurfaceDocsMarkdownFenceProtocol.PlaceholderAttribute}=\"{overflowPlan.Mounts[0].PlaceholderToken}\"></span>";
        var overflowLines = overflowPlan.Markdown.Split('\n');
        Assert.Equal(":::fixture args", overflowLines[0]);
        Assert.Equal(
            [":::fixture args", ":::", firstOverflowPlaceholder],
            overflowLines.Skip(64).Take(3));
        var unclosedOuterDirective = Assert.Single(overflowPlan.Diagnostics);
        Assert.Equal("appsurfacedocs.markdown_fence.fixture.unclosed_fence", unclosedOuterDirective.Code);
        Assert.Equal(
            "Markdown fence 'fixture' was not closed. Source: 'Overflow.md', line 1.",
            unclosedOuterDirective.Problem);
    }

    [Fact]
    public void MarkdownFenceHtmlMaterializer_ShouldEmitOneModulePerSurvivingAsset()
    {
        var firstMount = new AppSurfaceDocsMarkdownFenceMount("first", "fixture", "module", "/docs/module.js", "payload");
        var secondMount = new AppSurfaceDocsMarkdownFenceMount("second", "fixture", "module", "/docs/module.js", "payload");
        var placeholders = string.Join(
            Environment.NewLine,
            "<span data-appsurfacedocs-fence-placeholder=\"first\"></span>",
            "<span data-appsurfacedocs-fence-placeholder=\"second\"></span>");

        var materialized = AppSurfaceDocsMarkdownFenceHtmlMaterializer.MaterializeAfterSanitization(
            placeholders,
            [firstMount, secondMount]);
        Assert.Single(materialized.Assets);
        Assert.Equal(1, CountOccurrences(materialized.Content, "<script type=\"module\""));

        var removedPlaceholder = AppSurfaceDocsMarkdownFenceHtmlMaterializer.MaterializeAfterSanitization(
            "sanitizer removed the server-issued placeholder",
            [firstMount]);
        Assert.Empty(removedPlaceholder.Assets);
        Assert.DoesNotContain("<script", removedPlaceholder.Content, StringComparison.Ordinal);
        Assert.Empty(AppSurfaceDocsMarkdownFenceHtmlMaterializer.MaterializeAfterSanitization("", null).Assets);
        Assert.Throws<ArgumentNullException>(() =>
            AppSurfaceDocsMarkdownFenceHtmlMaterializer.MaterializeAfterSanitization(null!, [firstMount]));
    }

    [Fact]
    public void MarkdownFenceProviderSet_Render_ShouldValidateArgumentsAndLeaveMalformedOpeningsUntouched()
    {
        var providerSet = CreateProviderSet(
            [new ConfigurableMarkdownFenceProvider("fixture", ["fixture"], _ => null)]);

        Assert.Throws<ArgumentNullException>(() => providerSet.Render(null!, "Guide.md"));
        Assert.Throws<ArgumentException>(() => providerSet.Render("content", " "));
        Assert.Throws<ArgumentOutOfRangeException>(() => providerSet.Render("content", "Guide.md", -1));

        const string malformed = "    :::fixture arg\n:::fixture! arg\n::: fixture arg\n\t\t\t\t:::fixture args\n";
        var plan = providerSet.Render(malformed, "Guide.md");
        Assert.Equal(malformed, plan.Markdown);
        Assert.Empty(plan.Mounts);
        Assert.Empty(plan.Diagnostics);
    }

    [Fact]
    public void MarkdownFenceProviderSet_Render_ShouldIgnoreTildeCodeExamplesAndAcceptBoundedIndentation()
    {
        var renderCount = 0;
        var sourceLine = 0;
        var provider = new ConfigurableMarkdownFenceProvider(
            "fixture",
            ["fixture"],
            context =>
            {
                renderCount++;
                sourceLine = context.SourceLine;
                return new AppSurfaceDocsMarkdownFenceRenderResult(
                    new AppSurfaceDocsMarkdownFenceViewer { Payload = "payload", AssetId = "module" },
                    []);
            });
        var providerSet = CreateProviderSet([provider]);
        const string markdown = "~~~~md\r\n:::fixture example\r\n:::\r\n```\r\n:::fixture still-example\r\n:::\r\n~~~\r\n~~~~~\r\n   :::fixture actual\r\ncaption\r\n   :::\r\n";

        var plan = providerSet.Render(markdown, "Guide.md");

        Assert.Equal(1, renderCount);
        Assert.Equal(9, sourceLine);
        Assert.Single(plan.Mounts);
        Assert.Contains(":::fixture example", plan.Markdown, StringComparison.Ordinal);
        Assert.Contains(":::fixture still-example", plan.Markdown, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData('`')]
    [InlineData('~')]
    public void MarkdownFenceProviderSet_Render_ShouldRespectFenceIndentationAndClosingLength(char fenceCharacter)
    {
        var provider = new AppSurfaceDocsTestMarkdownFenceProvider();
        var providerSet = CreateProviderSet([provider]);
        var fence = new string(fenceCharacter, 3);
        var longerFence = new string(fenceCharacter, 4);
        var markdown = $"   {fence}markdown\n:::testviz example\n    {fence}\n:::testviz still-code\n   {longerFence}\n:::testviz actual\nCaption.\n:::";

        var plan = providerSet.Render(markdown, "Guide.md");

        Assert.Equal(1, provider.RenderCount);
        Assert.Equal(6, provider.LastContext!.SourceLine);
        Assert.Single(plan.Mounts);
        Assert.Contains(":::testviz example", plan.Markdown, StringComparison.Ordinal);
        Assert.Contains(":::testviz still-code", plan.Markdown, StringComparison.Ordinal);
        Assert.Empty(plan.Diagnostics);
    }

    [Fact]
    public void MarkdownFenceProviderSet_Render_ShouldParseRouteSafeDirectiveCharactersCaseInsensitively()
    {
        AppSurfaceDocsMarkdownFenceContext? renderedContext = null;
        var provider = new ConfigurableMarkdownFenceProvider(
            "fixture",
            ["view-2_v3"],
            context =>
            {
                renderedContext = context;
                return new AppSurfaceDocsMarkdownFenceRenderResult(
                    new AppSurfaceDocsMarkdownFenceViewer { Payload = "payload", AssetId = "module" },
                    []);
            });
        var providerSet = CreateProviderSet([provider]);

        var plan = providerSet.Render(":::VIEW-2_v3 model-a\ncaption\n:::", "Guide.md");

        Assert.Single(plan.Mounts);
        Assert.Equal("view-2_v3", renderedContext!.Directive);
        Assert.Equal("model-a", renderedContext.Arguments);

        renderedContext = null;
        var emptyArguments = providerSet.Render(":::VIEW-2_v3\ncaption\n:::", "Guide.md");

        Assert.Single(emptyArguments.Mounts);
        Assert.Equal(string.Empty, renderedContext!.Arguments);
    }

    [Theory]
    [InlineData("", "", true)]
    [InlineData(" \t ", " \t\r", true)]
    [InlineData("    ", "", false)]
    [InlineData("", ":", false)]
    [InlineData("", " comment", false)]
    public void MarkdownDirectiveSyntax_ShouldKeepIndentationAndClosingRules(
        string indent,
        string trailing,
        bool expectedClosing)
    {
        Assert.Equal(expectedClosing, AppSurfaceDocsMarkdownDirectiveSyntax.TryParseClosing(
            indent + ":::" + trailing,
            out var indentLength));
        Assert.Equal(expectedClosing ? indent.Length : 0, indentLength);
    }

    private async Task<IReadOnlyList<DocNode>> HarvestPublishedAsync(params IAppSurfaceDocsMarkdownFenceProvider[] providers)
    {
        var (aggregator, cache) = CreateAggregator(providers);
        using (cache)
        {
            return await aggregator.GetDocsAsync();
        }
    }

    private (DocAggregator Aggregator, MemoryCache Cache) CreateAggregator(
        params IAppSurfaceDocsMarkdownFenceProvider[] providers)
    {
        var options = new AppSurfaceDocsOptions
        {
            Source = new AppSurfaceDocsSourceOptions { RepositoryRoot = _root },
            Routing = new AppSurfaceDocsRoutingOptions { DocsRootPath = "/docs" }
        };
        var urls = new DocsUrlBuilder(options);
        var providerSet = new AppSurfaceDocsMarkdownFenceProviderSet(providers, "default", urls);
        var harvester = new MarkdownHarvester(
            NullLogger<MarkdownHarvester>.Instance,
            NullLoggerFactory.Instance,
            options,
            new AppSurfaceDocsHarvestPathPolicy(options, NullLogger<AppSurfaceDocsHarvestPathPolicy>.Instance),
            providerSet);
        var environment = A.Fake<IWebHostEnvironment>();
        A.CallTo(() => environment.ContentRootPath).Returns(_root);
        var cache = new MemoryCache(new MemoryCacheOptions());
        var aggregator = new DocAggregator(
            [harvester],
            options,
            environment,
            new Memo(cache),
            new AppSurfaceDocsHtmlSanitizer(),
            urls,
            NullLogger<DocAggregator>.Instance);
        return (aggregator, cache);
    }

    private static AppSurfaceDocsMarkdownFenceRenderPlan RenderFixtureFence(
        Func<AppSurfaceDocsMarkdownFenceContext, AppSurfaceDocsMarkdownFenceRenderResult?> render)
    {
        var provider = new ConfigurableMarkdownFenceProvider("fixture", ["fixture"], render);
        return CreateProviderSet([provider]).Render(":::fixture args\ncaption\n:::", "Guide.md");
    }

    private static AppSurfaceDocsMarkdownFenceProviderSet CreateProviderSet(
        IEnumerable<IAppSurfaceDocsMarkdownFenceProvider> providers)
    {
        var options = new AppSurfaceDocsOptions
        {
            Routing = new AppSurfaceDocsRoutingOptions { DocsRootPath = "/docs" }
        };
        var urls = new DocsUrlBuilder(options);
        return new AppSurfaceDocsMarkdownFenceProviderSet(providers, "default", urls);
    }

    private async Task WriteMarkdownAsync(string relativePath, string markdown)
    {
        var path = TestPathUtils.PathUnder(_root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, markdown, Encoding.UTF8);
    }

    private static int CountOccurrences(string content, string value)
    {
        return content.Split(value, StringSplitOptions.None).Length - 1;
    }

    private sealed class ConfigurableMarkdownFenceProvider(
        string id,
        IReadOnlyCollection<string> directives,
        Func<AppSurfaceDocsMarkdownFenceContext, AppSurfaceDocsMarkdownFenceRenderResult?> render)
        : IAppSurfaceDocsMarkdownFenceProvider
    {
        public string Id => id;

        public IReadOnlyCollection<string> Directives => directives;

        public AppSurfaceDocsMarkdownFenceRenderResult Render(AppSurfaceDocsMarkdownFenceContext context)
        {
            return render(context)!;
        }

        public ValueTask<AppSurfaceDocsMarkdownFenceAssetContent?> GetAssetAsync(
            AppSurfaceDocsMarkdownFenceInstanceContext instance,
            string assetId,
            CancellationToken cancellationToken)
        {
            return ValueTask.FromResult<AppSurfaceDocsMarkdownFenceAssetContent?>(null);
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}

internal sealed class AppSurfaceDocsTestMarkdownFenceProvider : IAppSurfaceDocsMarkdownFenceProvider
{
    internal string Payload { get; set; } = "{\"test\":true}";

    internal string AssetId { get; set; } = "module-v1";

    internal int RenderCount { get; private set; }

    internal AppSurfaceDocsMarkdownFenceContext? LastContext { get; private set; }

    public string Id => "testviz";

    public IReadOnlyCollection<string> Directives => ["testviz"];

    public AppSurfaceDocsMarkdownFenceRenderResult Render(AppSurfaceDocsMarkdownFenceContext context)
    {
        RenderCount++;
        LastContext = context;
        return new AppSurfaceDocsMarkdownFenceRenderResult(
            new AppSurfaceDocsMarkdownFenceViewer { Payload = Payload, AssetId = AssetId },
            []);
    }

    public ValueTask<AppSurfaceDocsMarkdownFenceAssetContent?> GetAssetAsync(
        AppSurfaceDocsMarkdownFenceInstanceContext instance,
        string assetId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!string.Equals(assetId, "module-v1", StringComparison.Ordinal))
        {
            return ValueTask.FromResult<AppSurfaceDocsMarkdownFenceAssetContent?>(null);
        }

        return ValueTask.FromResult<AppSurfaceDocsMarkdownFenceAssetContent?>(
            new AppSurfaceDocsMarkdownFenceAssetContent(
                new MemoryStream(Encoding.UTF8.GetBytes("export default {};")),
                "text/javascript"));
    }
}

internal sealed class AppSurfaceDocsTestSecondMarkdownFenceProvider : IAppSurfaceDocsMarkdownFenceProvider
{
    internal int RenderCount { get; private set; }

    public string Id => "testchart";

    public IReadOnlyCollection<string> Directives => ["testchart"];

    public AppSurfaceDocsMarkdownFenceRenderResult Render(AppSurfaceDocsMarkdownFenceContext context)
    {
        RenderCount++;
        return new AppSurfaceDocsMarkdownFenceRenderResult(
            new AppSurfaceDocsMarkdownFenceViewer { Payload = "{\"chart\":true}", AssetId = "chart-v1" },
            []);
    }

    public ValueTask<AppSurfaceDocsMarkdownFenceAssetContent?> GetAssetAsync(
        AppSurfaceDocsMarkdownFenceInstanceContext instance,
        string assetId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!string.Equals(assetId, "chart-v1", StringComparison.Ordinal))
        {
            return ValueTask.FromResult<AppSurfaceDocsMarkdownFenceAssetContent?>(null);
        }

        return ValueTask.FromResult<AppSurfaceDocsMarkdownFenceAssetContent?>(
            new AppSurfaceDocsMarkdownFenceAssetContent(
                new MemoryStream(Encoding.UTF8.GetBytes("export default {};")),
                "text/javascript"));
    }
}
